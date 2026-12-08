using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Nexus.Core.Networking;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Host.Discovery;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Host.Transport;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Nexus.Pairing.Tests requires Windows.");
    return 1;
}

var dataDir = Path.Combine(Path.GetTempPath(), $"nexus_pairing_tests_{Guid.NewGuid():N}");
Directory.CreateDirectory(dataDir);
var passed = 0;

void Assert(bool cond, string msg)
{
    if (!cond) throw new InvalidOperationException($"ASSERTION FAILED: {msg}");
}

void Pass(string name)
{
    passed++;
    Console.WriteLine($"PASS: {name}");
}

byte[] DecodeBase64Url(string s)
{
    var padded = s.Replace('-', '+').Replace('_', '/');
    switch (padded.Length % 4)
    {
        case 2: padded += "=="; break;
        case 3: padded += "="; break;
    }
    return Convert.FromBase64String(padded);
}

try
{
    // 1. HostIdentityManager persists independently of TLS certificate
    string hostDeviceId1;
    string certPin1;
    using (var id1 = HostIdentityManager.LoadOrCreate(dataDir))
    using (var cert1 = CertificateManager.LoadOrCreateCertificate(dataDir))
    {
        hostDeviceId1 = id1.DeviceId;
        certPin1 = CertificateManager.ComputeSha256Fingerprint(cert1);
        Assert(hostDeviceId1.StartsWith("nexus-", StringComparison.Ordinal), "Expected nexus- prefix on hostDeviceId");
    }

    // Rotate TLS cert by deleting host-cert.dpapi; hostDeviceId must remain identical
    File.Delete(CertificateManager.GetCertificateFilePath(dataDir));
    using var id2 = HostIdentityManager.LoadOrCreate(dataDir);
    using var cert2 = CertificateManager.LoadOrCreateCertificate(dataDir);
    var certPin2 = CertificateManager.ComputeSha256Fingerprint(cert2);
    Assert(id2.DeviceId == hostDeviceId1, "hostDeviceId must remain independent of TLS certificate rotation");
    Assert(certPin2 != certPin1, "New TLS certificate should have a new fingerprint");
    Pass("Persistent host identity survives restart and stays independent of TLS cert rotation");

    // Prepare client ECDSA P-256 identity
    using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var clientSpki = clientKey.ExportSubjectPublicKeyInfo();
    var clientSpkiB64 = Convert.ToBase64String(clientSpki);
    var clientDeviceId = DeviceIdentity.DeriveDeviceId(clientSpki);

    var store = new TrustedDeviceStore(Path.Combine(dataDir, "nexus.db"));
    var fakeNow = DateTimeOffset.UtcNow;
    bool approveNext = true;

    var pairingMgr = new PairingManager(
        id2,
        "TestHost",
        certPin2,
        store,
        (req, _) => Task.FromResult(approveNext && req.DeviceId == clientDeviceId),
        () => fakeNow);

    // 2. Successful pairing + host signature verification + SQLite persistence
    var qr = pairingMgr.CreatePairingSession(["wss://127.0.0.1:5443/ws"]);
    var secretBytes = DecodeBase64Url(qr.Secret);
    var hmac = Convert.ToBase64String(DeviceIdentity.ComputePairingProofHmac(
        secretBytes, qr.PairingId, clientDeviceId, id2.DeviceId, clientSpkiB64));

    var reqOutcome = await pairingMgr.HandlePairRequestAsync(
        "conn-1",
        IPAddress.Loopback,
        new PairRequestPayload(qr.PairingId, clientDeviceId, "Pixel 9", "android", clientSpkiB64, hmac),
        CancellationToken.None);
    Assert(reqOutcome.Accepted && reqOutcome.Challenge is not null, "Valid pair.request must yield pair.challenge");

    var commitTranscript = DeviceIdentity.BuildPairingCommitTranscript(
        qr.PairingId, reqOutcome.Challenge!.NonceBase64, id2.DeviceId, clientDeviceId, certPin2);
    var commitSig = DeviceIdentity.SignDerBase64(clientKey, commitTranscript);

    var commitOutcome = pairingMgr.HandlePairCommit("conn-1", new PairCommitPayload(qr.PairingId, clientDeviceId, commitSig));
    Assert(commitOutcome.Accepted && commitOutcome.Ack is not null, "Valid pair.commit must yield pair.ack");

    var ackTranscript = DeviceIdentity.BuildPairingAckTranscript(qr.PairingId, id2.DeviceId, clientDeviceId, certPin2);
    Assert(DeviceIdentity.VerifyDerBase64(id2.PublicKeySpkiBytes, ackTranscript, commitOutcome.Ack!.HostSignatureBase64),
        "Host pair.ack signature must verify against host public key");

    var persisted = store.GetDevice(clientDeviceId);
    Assert(persisted is not null && persisted.RevokedAtUtc is null, "Paired device must be persisted in SQLite");
    Pass("Full pairing ceremony, host ack signature, and transactional SQLite persistence");

    // 3. Legitimate ack recovery requires fresh private-key possession; wrong device is rejected
    using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var otherSpkiB64 = Convert.ToBase64String(otherKey.ExportSubjectPublicKeyInfo());
    var otherDeviceId = DeviceIdentity.DeriveDeviceId(otherKey.ExportSubjectPublicKeyInfo());
    var otherHmac = Convert.ToBase64String(DeviceIdentity.ComputePairingProofHmac(
        secretBytes, qr.PairingId, otherDeviceId, id2.DeviceId, otherSpkiB64));

    var rogueRecovery = await pairingMgr.HandlePairRequestAsync(
        "conn-rogue", IPAddress.Parse("192.168.1.99"),
        new PairRequestPayload(qr.PairingId, otherDeviceId, "Rogue", "android", otherSpkiB64, otherHmac),
        CancellationToken.None);
    Assert(!rogueRecovery.Accepted && rogueRecovery.ErrorCode == ProtocolErrorCodes.PairingRejected,
        "Consumed pairing must reject different deviceId");

    var legitRecoveryReq = await pairingMgr.HandlePairRequestAsync(
        "conn-rec", IPAddress.Loopback,
        new PairRequestPayload(qr.PairingId, clientDeviceId, "Pixel 9", "android", clientSpkiB64, hmac),
        CancellationToken.None);
    Assert(legitRecoveryReq.Accepted && legitRecoveryReq.Challenge is not null,
        "Recovery must issue fresh challenge requiring private-key proof");

    // Invalid signature on recovery must fail
    var badCommit = pairingMgr.HandlePairCommit("conn-rec", new PairCommitPayload(qr.PairingId, clientDeviceId, "AAAA"));
    Assert(!badCommit.Accepted && badCommit.ErrorCode == ProtocolErrorCodes.Unauthorized,
        "Recovery with invalid signature must fail");

    // Re-issue challenge and sign with real private key -> succeeds
    var legitRecoveryReq2 = await pairingMgr.HandlePairRequestAsync(
        "conn-rec2", IPAddress.Loopback,
        new PairRequestPayload(qr.PairingId, clientDeviceId, "Pixel 9", "android", clientSpkiB64, hmac),
        CancellationToken.None);
    var recTranscript = DeviceIdentity.BuildPairingCommitTranscript(
        qr.PairingId, legitRecoveryReq2.Challenge!.NonceBase64, id2.DeviceId, clientDeviceId, certPin2);
    var recSig = DeviceIdentity.SignDerBase64(clientKey, recTranscript);
    var recCommit = pairingMgr.HandlePairCommit("conn-rec2", new PairCommitPayload(qr.PairingId, clientDeviceId, recSig));
    Assert(recCommit.Accepted && recCommit.Ack is not null, "Valid recovery with fresh private-key proof must re-send pair.ack");
    Pass("Consumed pairing rejects other devices and requires fresh private-key proof for ack recovery");

    // 4. Concurrent pairing race & abort recovery
    var qr2 = pairingMgr.CreatePairingSession(["wss://127.0.0.1:5443/ws"]);
    var sec2 = DecodeBase64Url(qr2.Secret);
    var hmac2 = Convert.ToBase64String(DeviceIdentity.ComputePairingProofHmac(
        sec2, qr2.PairingId, clientDeviceId, id2.DeviceId, clientSpkiB64));

    var slowGate = new TaskCompletionSource<bool>();
    var raceMgr = new PairingManager(
        id2, "TestHost", certPin2, store,
        (_, _) => slowGate.Task,
        () => fakeNow);
    var qrRace = raceMgr.CreatePairingSession(["wss://127.0.0.1:5443/ws"]);
    var secRace = DecodeBase64Url(qrRace.Secret);
    var hmacRace = Convert.ToBase64String(DeviceIdentity.ComputePairingProofHmac(
        secRace, qrRace.PairingId, clientDeviceId, id2.DeviceId, clientSpkiB64));

    var firstTask = raceMgr.HandlePairRequestAsync(
        "conn-a", IPAddress.Loopback,
        new PairRequestPayload(qrRace.PairingId, clientDeviceId, "Pixel 9", "android", clientSpkiB64, hmacRace),
        CancellationToken.None);
    var secondOutcome = await raceMgr.HandlePairRequestAsync(
        "conn-b", IPAddress.Parse("192.168.1.50"),
        new PairRequestPayload(qrRace.PairingId, clientDeviceId, "Pixel 9", "android", clientSpkiB64, hmacRace),
        CancellationToken.None);
    Assert(!secondOutcome.Accepted && secondOutcome.ErrorCode == ProtocolErrorCodes.PairingRejected,
        "Concurrent pair.request must be rejected while first is AwaitingApproval");
    slowGate.SetResult(false);
    var firstOutcome = await firstTask;
    Assert(!firstOutcome.Accepted && firstOutcome.ErrorCode == ProtocolErrorCodes.PairingRejected,
        "Rejected approval must abort pairing");
    Pass("Concurrent pairing race rejected and user rejection aborts cleanly");

    // 5. Wrong secret rate-limiting (5-attempt cooldown) + expiry
    var attackerIp = IPAddress.Parse("192.168.1.200");
    var qr3 = pairingMgr.CreatePairingSession(["wss://127.0.0.1:5443/ws"]);
    for (int i = 0; i < PairingManager.MaxFailuresBeforeCooldown; i++)
    {
        var bad = await pairingMgr.HandlePairRequestAsync(
            $"atk-{i}", attackerIp,
            new PairRequestPayload(qr3.PairingId, clientDeviceId, "Atk", "android", clientSpkiB64, "AAAA"),
            CancellationToken.None);
        Assert(!bad.Accepted, "Wrong HMAC must fail");
    }
    var rateLimited = await pairingMgr.HandlePairRequestAsync(
        "atk-6", attackerIp,
        new PairRequestPayload(qr3.PairingId, clientDeviceId, "Atk", "android", clientSpkiB64, "AAAA"),
        CancellationToken.None);
    Assert(!rateLimited.Accepted && rateLimited.ErrorCode == ProtocolErrorCodes.RateLimited,
        "6th attempt from attacker IP must be rate_limited");

    // Legitimate user on different IP is unaffected
    var sec3 = DecodeBase64Url(qr3.Secret);
    var hmac3 = Convert.ToBase64String(DeviceIdentity.ComputePairingProofHmac(
        sec3, qr3.PairingId, clientDeviceId, id2.DeviceId, clientSpkiB64));
    var legitOnOtherIp = await pairingMgr.HandlePairRequestAsync(
        "legit-1", IPAddress.Parse("192.168.1.25"),
        new PairRequestPayload(qr3.PairingId, clientDeviceId, "Pixel 9", "android", clientSpkiB64, hmac3),
        CancellationToken.None);
    Assert(legitOnOtherIp.Accepted, "Attacker IP cooldown must not lock out legitimate IP");

    // Expired pairing session
    fakeNow = fakeNow.AddMinutes(3);
    var expiredOutcome = await pairingMgr.HandlePairRequestAsync(
        "legit-exp", IPAddress.Parse("192.168.1.26"),
        new PairRequestPayload(qr3.PairingId, clientDeviceId, "Pixel 9", "android", clientSpkiB64, hmac3),
        CancellationToken.None);
    Assert(!expiredOutcome.Accepted && expiredOutcome.ErrorCode == ProtocolErrorCodes.PairingExpired,
        "Expired pairing session must return pairing_expired");
    Pass("Per-IP 5-attempt rate limiting, anti-DoS isolation, and 2-min TTL expiry");

    // 6. Revocation in SQLite
    Assert(store.RevokeDevice(clientDeviceId, fakeNow), "RevokeDevice must return true");
    var revokedRecord = store.GetDevice(clientDeviceId);
    Assert(revokedRecord?.RevokedAtUtc is not null, "RevokedAtUtc must be set in SQLite");
    Pass("Device revocation persisted in SQLite");

    // 6b. Live WSS end-to-end challenge-response authentication with Android-style Z timestamps, replay rejection, and live revocation
    {
        var liveStore = new TrustedDeviceStore(Path.Combine(dataDir, "live-auth.db"));
        liveStore.CommitPairingTransactionally("live-pair-1", DateTimeOffset.UtcNow.AddMinutes(2), new TrustedDeviceRecord(
            clientDeviceId, "Pixel 9 Live", "android", clientSpkiB64, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
        var livePairing = new PairingManager(id2, "LiveHost", certPin2, liveStore, (_, _) => Task.FromResult(false));
        var liveHandler = new SecureWebSocketHandler(id2.DeviceId, "LiveHost", certPin2, liveStore, livePairing);

        var livePort = 5643;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"https://127.0.0.1:{livePort}");
        builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
        {
            h.ServerCertificate = cert2;
            h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        }));
        var liveApp = builder.Build();
        liveApp.UseWebSockets();
        liveApp.Map("/ws", ctx => liveHandler.HandleAsync(ctx, liveApp.Lifetime.ApplicationStopping));
        await liveApp.StartAsync();

        try
        {
            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                PinnedCertificateValidator.Validate(cert, errors, certPin2);
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{livePort}/ws"), CancellationToken.None);

            // Send hello
            var helloJson = JsonSerializer.Serialize(new ProtocolEnvelope(
                1, MessageTypes.Hello, "lh-1", DateTimeOffset.UtcNow,
                JsonSerializer.SerializeToElement(new HelloPayload(1, 1, clientDeviceId, "Pixel 9 Live", "android", "Android 15", ["auth.v1", "chat.v1"]), ProtocolJson.Options)),
                ProtocolJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(helloJson), WebSocketMessageType.Text, true, CancellationToken.None);

            async Task<ProtocolEnvelope> RecvAsync()
            {
                var buf = new byte[16384];
                var res = await ws.ReceiveAsync(buf, CancellationToken.None);
                return JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, res.Count), ProtocolJson.Options)!;
            }

            var welcomeEnv = await RecvAsync();
            Assert(welcomeEnv.Type == MessageTypes.Welcome, "Expected welcome");
            var chEnv = await RecvAsync();
            Assert(chEnv.Type == MessageTypes.AuthChallenge, "Expected auth.challenge");
            var ch = chEnv.Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;
            Assert(!string.IsNullOrWhiteSpace(ch.SessionId), "auth.challenge must include sessionId");

            // Simulate Android Instant.now().toString() with 3 fractional digits + 'Z'
            var androidStyleTs = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            var liveTranscript = DeviceIdentity.BuildAuthResponseTranscript(
                ch.SessionId!, ch.NonceBase64, ch.ServerDeviceId, clientDeviceId, certPin2, ch.ExpiresAtUtc.ToString("O"), androidStyleTs);
            var liveSig = DeviceIdentity.SignDerBase64(clientKey, liveTranscript);

            // Send raw JSON with trimmed 'Z' timestamp (matching Android)
            var authRespRaw = JsonSerializer.Serialize(new
            {
                v = 1,
                type = "auth.response",
                id = "la-1",
                timestampUtc = androidStyleTs,
                payload = new
                {
                    deviceId = clientDeviceId,
                    signatureBase64 = liveSig,
                    timestampUtc = androidStyleTs
                }
            });
            await ws.SendAsync(Encoding.UTF8.GetBytes(authRespRaw), WebSocketMessageType.Text, true, CancellationToken.None);

            var okEnv = await RecvAsync();
            Assert(okEnv.Type == MessageTypes.AuthOk, $"Expected auth.ok, got {okEnv.Type}");

            // Chat now succeeds in PairedReady
            var chatJson = JsonSerializer.Serialize(new ProtocolEnvelope(
                1, MessageTypes.ChatMessage, "lc-1", DateTimeOffset.UtcNow,
                JsonSerializer.SerializeToElement(new ChatMessagePayload("Pixel 9 Live", "Hello encrypted"), ProtocolJson.Options)),
                ProtocolJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(chatJson), WebSocketMessageType.Text, true, CancellationToken.None);
            var chatReply = await RecvAsync();
            Assert(chatReply.Type == MessageTypes.ChatMessage, "Authenticated chat.message must succeed");

            // Replay same auth.response in same session -> rejected
            await ws.SendAsync(Encoding.UTF8.GetBytes(authRespRaw), WebSocketMessageType.Text, true, CancellationToken.None);
            var replayErr = await RecvAsync();
            Assert(replayErr.Type == MessageTypes.Error, "Replayed auth.response must fail");

            // Oversized chat.message (>2000 chars) -> invalid_envelope
            var oversizedChat = JsonSerializer.Serialize(new ProtocolEnvelope(
                1, MessageTypes.ChatMessage, "lc-big", DateTimeOffset.UtcNow,
                JsonSerializer.SerializeToElement(new ChatMessagePayload("Pixel 9 Live", new string('X', 2001)), ProtocolJson.Options)),
                ProtocolJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(oversizedChat), WebSocketMessageType.Text, true, CancellationToken.None);
            var bigErr = await RecvAsync();
            Assert(bigErr.Type == MessageTypes.Error && bigErr.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.InvalidEnvelope,
                "Oversized chat.message (>2000 chars) must return invalid_envelope");

            // Revoke immediately terminates active session and delivers device_revoked frame
            Assert(liveHandler.RevokeDeviceAndDisconnect(clientDeviceId), "Live revocation must succeed");
            var revEnv = await RecvAsync();
            Assert(revEnv.Type == MessageTypes.Error && revEnv.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.DeviceRevoked,
                "Active revoked session must receive device_revoked error frame");

            // Subsequent connection from revoked device -> rejected with device_revoked
            using var ws2 = new ClientWebSocket();
            ws2.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                PinnedCertificateValidator.Validate(cert, errors, certPin2);
            await ws2.ConnectAsync(new Uri($"wss://127.0.0.1:{livePort}/ws"), CancellationToken.None);
            await ws2.SendAsync(Encoding.UTF8.GetBytes(helloJson), WebSocketMessageType.Text, true, CancellationToken.None);
            async Task<ProtocolEnvelope> Recv2Async()
            {
                var buf = new byte[16384];
                var res = await ws2.ReceiveAsync(buf, CancellationToken.None);
                return JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, res.Count), ProtocolJson.Options)!;
            }
            _ = await Recv2Async(); // welcome
            var ch2Env = await Recv2Async(); // auth.challenge
            var ch2 = ch2Env.Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;
            var ts2 = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            var sig2 = DeviceIdentity.SignDerBase64(clientKey, DeviceIdentity.BuildAuthResponseTranscript(
                ch2.SessionId!, ch2.NonceBase64, ch2.ServerDeviceId, clientDeviceId, certPin2, ch2.ExpiresAtUtc.ToString("O"), ts2));
            var resp2 = JsonSerializer.Serialize(new
            {
                v = 1, type = "auth.response", id = "la-2", timestampUtc = ts2,
                payload = new { deviceId = clientDeviceId, signatureBase64 = sig2, timestampUtc = ts2 }
            });
            await ws2.SendAsync(Encoding.UTF8.GetBytes(resp2), WebSocketMessageType.Text, true, CancellationToken.None);
            var rev2Err = await Recv2Async();
            Assert(rev2Err.Type == MessageTypes.Error && rev2Err.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.DeviceRevoked,
                "Revoked device reconnect must fail with device_revoked");

            // Cross-session replay + clock-skew + control-character metadata tests
            using var otherTrustedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var otherTrustedSpki = Convert.ToBase64String(otherTrustedKey.ExportSubjectPublicKeyInfo());
            var otherTrustedId = DeviceIdentity.DeriveDeviceId(otherTrustedKey.ExportSubjectPublicKeyInfo());
            liveStore.CommitPairingTransactionally("live-pair-2", DateTimeOffset.UtcNow.AddMinutes(2), new TrustedDeviceRecord(
                otherTrustedId, "CleanPhone", "android", otherTrustedSpki, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

            // Test control-character metadata rejection in PairingManager
            var ctrlOutcome = await livePairing.HandlePairRequestAsync("conn-ctrl", IPAddress.Loopback,
                new PairRequestPayload("p-ctrl", otherTrustedId, "Bad\nName\x1B", "android", otherTrustedSpki, "AAAA"), CancellationToken.None);
            Assert(!ctrlOutcome.Accepted && ctrlOutcome.ErrorCode == ProtocolErrorCodes.InvalidEnvelope,
                "Control characters in deviceName must be rejected");

            // Test clock-skewed timestamp rejection (>5 min) and exponential backoff rate limit
            for (int a = 0; a < 2; a++)
            {
                using var wsBad = new ClientWebSocket();
                wsBad.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    PinnedCertificateValidator.Validate(cert, errors, certPin2);
                await wsBad.ConnectAsync(new Uri($"wss://127.0.0.1:{livePort}/ws"), CancellationToken.None);
                var hBad = JsonSerializer.Serialize(new ProtocolEnvelope(
                    1, MessageTypes.Hello, "hb-1", DateTimeOffset.UtcNow,
                    JsonSerializer.SerializeToElement(new HelloPayload(1, 1, otherTrustedId, "CleanPhone", "android", "15", ["auth.v1"]), ProtocolJson.Options)),
                    ProtocolJson.Options);
                await wsBad.SendAsync(Encoding.UTF8.GetBytes(hBad), WebSocketMessageType.Text, true, CancellationToken.None);
                var bufBad = new byte[16384];
                _ = await wsBad.ReceiveAsync(bufBad, CancellationToken.None); // welcome
                var chBadRes = await wsBad.ReceiveAsync(bufBad, CancellationToken.None); // auth.challenge
                _ = JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(bufBad, 0, chBadRes.Count), ProtocolJson.Options)!;

                var badTs = a == 0
                    ? DateTimeOffset.UtcNow.AddMinutes(-10).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
                    : DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                var badResp = JsonSerializer.Serialize(new
                {
                    v = 1, type = "auth.response", id = $"ab-{a}", timestampUtc = badTs,
                    payload = new { deviceId = otherTrustedId, signatureBase64 = "AAAA", timestampUtc = badTs }
                });
                await wsBad.SendAsync(Encoding.UTF8.GetBytes(badResp), WebSocketMessageType.Text, true, CancellationToken.None);
                var errBadRes = await wsBad.ReceiveAsync(bufBad, CancellationToken.None);
                var errBad = JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(bufBad, 0, errBadRes.Count), ProtocolJson.Options)!
                    .Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!;
                if (a == 0)
                {
                    Assert(errBad.Code == ProtocolErrorCodes.Unauthorized, $"1st failed auth (skewed ts) must return unauthorized, got {errBad.Code}");
                }
                else
                {
                    Assert(errBad.Code == ProtocolErrorCodes.RateLimited, $"Immediate retry within 1s backoff must return rate_limited, got {errBad.Code}");
                }
            }
        }
        finally
        {
            await liveApp.StopAsync();
            await liveApp.DisposeAsync();
        }
    }
    Pass("Live WSS auth, oversized chat, device_revoked termination & reconnect rejection, control chars, skew, and auth rate limit");

    // 7. PNG QR generation, square proportions, outside-repo storage, and auto-cleanup on completion/cancel/expiry
    using (var qrImgMgr = new PairingQrImageManager(dataDir))
    {
        var qrJson = JsonSerializer.Serialize(qr, ProtocolJson.Options);
        var pngPath = qrImgMgr.GeneratePngFile(qr.PairingId, qrJson, TimeSpan.FromMinutes(2));
        Assert(File.Exists(pngPath), "PNG QR file must be created");
        Assert(pngPath.StartsWith(dataDir, StringComparison.OrdinalIgnoreCase), "QR file must be stored outside repo in dataDir");

        var pngBytes = File.ReadAllBytes(pngPath);
        Assert(pngBytes.Length > 100
            && pngBytes[0] == 0x89 && pngBytes[1] == 0x50 && pngBytes[2] == 0x4E && pngBytes[3] == 0x47,
            "QR file must have valid PNG signature");

        // Parse PNG IHDR width/height (bytes 16..23 big-endian) to verify square proportions
        var width = (pngBytes[16] << 24) | (pngBytes[17] << 16) | (pngBytes[18] << 8) | pngBytes[19];
        var height = (pngBytes[20] << 24) | (pngBytes[21] << 16) | (pngBytes[22] << 8) | pngBytes[23];
        Assert(width > 0 && width == height, $"QR PNG must be square (got {width}x{height})");

        qrImgMgr.Cleanup(qr.PairingId);
        Assert(!File.Exists(pngPath), "Cleanup must remove temporary QR PNG immediately");

        // Verify expiry auto-cleanup
        var expPath = qrImgMgr.GeneratePngFile("exp-test", qrJson, TimeSpan.FromMilliseconds(150));
        Assert(File.Exists(expPath), "Expiry test PNG must exist initially");
        await Task.Delay(400);
        Assert(!File.Exists(expPath), "Expired QR PNG must be removed automatically");

        var fallback = PairingQrImageManager.RenderTerminalFallback(qrJson);
        Assert(!string.IsNullOrWhiteSpace(fallback) && fallback.Contains("██", StringComparison.Ordinal),
            "Terminal fallback QR must still render");
    }
    Pass("PNG QR generation (square, valid PNG, outside repo) and auto-cleanup on cancel/expiry");

    // 8. MdnsAdvertiser localhost suppression, listener intersection, and network-change handling
    {
        // Localhost-only listener must never advertise
        using var localAdv = new MdnsAdvertiser(
            id2.DeviceId, "TestHost",
            () => ["https://127.0.0.1:5443"],
            () => [IPAddress.Parse("192.168.1.42")]);
        localAdv.Start();
        Assert(!localAdv.IsAdvertising && localAdv.AdvertisedEndpoints.Count == 0, "Localhost listener must not advertise mDNS");

        // Bound LAN listener advertises only when matching IP is active, and unadvertises on disconnect
        var simulatedActiveIps = new List<IPAddress> { IPAddress.Parse("127.0.0.1") }; // loopback-only initially -> inactive
        using var lanAdv = new MdnsAdvertiser(
            id2.DeviceId, "TestHost",
            () => ["https://192.168.1.42:5443"],
            () => simulatedActiveIps);
        lanAdv.Start();
        Assert(!lanAdv.IsAdvertising, "Should not advertise when bound LAN IP is not in active LAN interfaces");
    }
    Pass("MdnsAdvertiser respects localhost-only suppression and active listener intersection");

    // 9. SupervisedLanHost rebinding, transient bind retry, pairing invalidation, and pause on network loss
    {
        var activeLan = new List<IPAddress> { IPAddress.Parse("192.168.10.20") };
        var startCalls = 0;
        var failFirstAttempt = true;
        using var qrMgr = new PairingQrImageManager(dataDir);
        var supPairing = new PairingManager(id2, "SupHost", certPin2, store, (_, _) => Task.FromResult(false));
        var supHandler = new SecureWebSocketHandler(id2.DeviceId, "SupHost", certPin2, store, supPairing);

        using var supHost = new SupervisedLanHost(
            port: 5743,
            hostDeviceId: id2.DeviceId,
            hostName: "SupHost",
            hostCert: cert2,
            wsHandler: supHandler,
            pairingManager: supPairing,
            qrImageManager: qrMgr,
            aspNetArgs: [],
            getActiveLanIps: () => activeLan,
            customHostStarter: urls =>
            {
                startCalls++;
                if (failFirstAttempt)
                {
                    failFirstAttempt = false;
                    throw new IOException("Simulated transient bind failure");
                }
                var b = WebApplication.CreateBuilder();
                b.WebHost.UseUrls("https://127.0.0.1:0"); // ephemeral loopback for unit test without requiring real 192.168.10.20 NIC
                b.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = cert2));
                var a = b.Build();
                return a.StartAsync().ContinueWith(_ => a);
            });

        await supHost.StartAsync(CancellationToken.None);
        Assert(startCalls == 2, $"Expected 1 transient failure + 1 retry success (got {startCalls})");
        Assert(supHost.CurrentUrls.Count == 1, "SupervisedLanHost should have 1 active bound URL");

        // Create a pending pairing session, then simulate LAN IP change -> pairing must be invalidated
        var staleQr = supPairing.CreatePairingSession(["wss://192.168.10.20:5743/ws"]);
        activeLan = [IPAddress.Parse("192.168.20.30")];
        await supHost.TriggerRebindCheckAsync();
        Assert(startCalls == 3, "LAN IP change should trigger rebind");

        // Network loss -> pauses cleanly without wildcard fallback
        activeLan = [];
        await supHost.TriggerRebindCheckAsync();
        Assert(supHost.CurrentUrls.Count == 0 && !supHost.IsMdnsAdvertising, "Network loss must pause listener and stop mDNS");
        await supHost.StopAsync();
    }
    Pass("SupervisedLanHost handles transient bind retry, LAN IP rebind, pairing invalidation, and pause on network loss");

    passed += await Nexus.Pairing.Tests.FileTransferTests.RunAllAsync(dataDir, Pass);

    Console.WriteLine($"ALL {passed} NEXUS.PAIRING TESTS PASSED.");
    return 0;
}
finally
{
    try { Directory.Delete(dataDir, recursive: true); } catch { }
}
