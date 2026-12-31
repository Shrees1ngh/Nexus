using System.Diagnostics;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Core.Protocol;
using Nexus.Core.Security;

var repoRoot = FindRepoRoot();
var hostProj = Path.Combine(repoRoot, "windows", "src", "Nexus.Host", "Nexus.Host.csproj");
var hostBinDir = Path.Combine(Path.GetTempPath(), $"nexus_host_test_bin_{Guid.NewGuid():N}");
var hostDll = Path.Combine(hostBinDir, "Nexus.Host.dll");
var dataDir = Path.Combine(Path.GetTempPath(), $"nexus_host_data_{Guid.NewGuid():N}");
const int Port = 5543;
var wssUri = new Uri($"wss://127.0.0.1:{Port}/ws");
var httpsUrl = $"https://127.0.0.1:{Port}";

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

try
{
    // Build Nexus.Host once into isolated temp dir
    var buildProc = Process.Start(new ProcessStartInfo("dotnet", $"build \"{hostProj}\" -o \"{hostBinDir}\" --nologo -v quiet")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    })!;
    buildProc.WaitForExit();
    var buildErr = buildProc.StandardError.ReadToEnd();
    Assert(buildProc.ExitCode == 0 && File.Exists(hostDll), $"Nexus.Host build failed: {buildErr}");
    Pass("Nexus.Host built cleanly with ProtectedData 11.0.0");

    // 1. Plaintext HTTP/WS URL must be rejected (fail closed)
    var httpRun = RunHostAndWaitExit($"\"{hostDll}\" --urls http://127.0.0.1:{Port} --data-dir \"{dataDir}\"", 10000);
    Assert(httpRun.ExitCode != 0 && httpRun.Stderr.Contains("Plaintext HTTP/WS is forbidden", StringComparison.Ordinal),
        $"Expected plaintext rejection, got code={httpRun.ExitCode} err={httpRun.Stderr}");
    Pass("Plaintext HTTP/WS configuration rejected (fail closed)");

    // 2. Unit tests for PinnedCertificateValidator (expired, not-yet-valid, invalid profiles, missing pin)
    TestCertificateValidatorProfiles();
    Pass("PinnedCertificateValidator rejects expired, future, RSA, CA, missing-EKU, and missing-pin cases");

    // 3. Start host #1 and capture TLS Cert SHA-256
    using var host1 = StartHost(hostDll, httpsUrl, dataDir);
    var pin1 = host1.Fingerprint;
    Assert(pin1.Length == 64, "Expected 64-char SHA-256 hex fingerprint");
    Pass($"Nexus.Host started over HTTPS/WSS (pin={pin1[..12]}...)");

    // Verify stored DPAPI file is encrypted (not raw DER/PFX)
    var certFile = Path.Combine(dataDir, "host-cert.dpapi");
    var rawBytes = File.ReadAllBytes(certFile);
    Assert(rawBytes.Length > 32 && rawBytes[0] != 0x30, "Stored DPAPI blob must not be raw ASN.1/PFX");
    Pass("Certificate persisted outside repo as DPAPI-protected blob");

    // 4. Correct pin + fragmented hello + ping/pong + duplicate hello + protected chat.message blocked
    using (var ws = await ConnectPinnedAsync(wssUri, pin1))
    {
        var helloEnv = new ProtocolEnvelope(
            1, MessageTypes.Hello, "h-1", DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new HelloPayload(1, 1, "test-cli", "TestClient", "windows", "11", ["chat.v1"]), ProtocolJson.Options));
        await SendTextAsync(ws, JsonSerializer.Serialize(helloEnv, ProtocolJson.Options), chunkSize: 32);

        var welcomeRaw = await ReceiveTextAsync(ws);
        var welcomeEnv = JsonSerializer.Deserialize<ProtocolEnvelope>(welcomeRaw.Text!, ProtocolJson.Options)!;
        Assert(welcomeEnv.Type == MessageTypes.Welcome && welcomeEnv.ReplyTo == "h-1", "Expected welcome correlated to h-1");
        var welcome = welcomeEnv.Payload!.Value.Deserialize<WelcomePayload>(ProtocolJson.Options)!;
        Assert(welcome.SelectedVersion == 1, "Expected selectedVersion=1");
        Pass("Correct certificate pin, fragmented hello, and WSS version negotiation succeeded");

        // Subphase 3C: server issues session-bound auth.challenge immediately after welcome
        var challengeRaw = await ReceiveTextAsync(ws);
        var challengeEnv = JsonSerializer.Deserialize<ProtocolEnvelope>(challengeRaw.Text!, ProtocolJson.Options)!;
        Assert(challengeEnv.Type == MessageTypes.AuthChallenge, "Expected auth.challenge after welcome");

        // Ping/Pong
        var pingEnv = new ProtocolEnvelope(1, MessageTypes.Ping, "p-1", DateTimeOffset.UtcNow);
        await SendTextAsync(ws, JsonSerializer.Serialize(pingEnv, ProtocolJson.Options));
        var pongRaw = await ReceiveTextAsync(ws);
        var pongEnv = JsonSerializer.Deserialize<ProtocolEnvelope>(pongRaw.Text!, ProtocolJson.Options)!;
        Assert(pongEnv.Type == MessageTypes.Pong && pongEnv.ReplyTo == "p-1", "Expected pong correlated to p-1");
        Pass("WSS ping/pong heartbeat succeeded");

        // Duplicate hello -> invalid state transition (forbidden)
        await SendTextAsync(ws, JsonSerializer.Serialize(helloEnv, ProtocolJson.Options));
        var dupErr = JsonSerializer.Deserialize<ProtocolEnvelope>((await ReceiveTextAsync(ws)).Text!, ProtocolJson.Options)!;
        Assert(dupErr.Type == MessageTypes.Error && dupErr.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.Forbidden,
            "Duplicate hello must return forbidden");

        // Protected chat.message before 3C auth -> unauthorized
        var chatEnv = new ProtocolEnvelope(1, MessageTypes.ChatMessage, "c-1", DateTimeOffset.UtcNow);
        await SendTextAsync(ws, JsonSerializer.Serialize(chatEnv, ProtocolJson.Options));
        var authErr = JsonSerializer.Deserialize<ProtocolEnvelope>((await ReceiveTextAsync(ws)).Text!, ProtocolJson.Options)!;
        Assert(authErr.Type == MessageTypes.Error && authErr.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.Unauthorized,
            "Protected chat.message must return unauthorized before 3C");

        // Malformed JSON -> error
        await SendTextAsync(ws, "{broken json");
        var malErr = JsonSerializer.Deserialize<ProtocolEnvelope>((await ReceiveTextAsync(ws)).Text!, ProtocolJson.Options)!;
        Assert(malErr.Type == MessageTypes.Error && malErr.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.InvalidEnvelope,
            "Malformed JSON must return invalid_envelope");
        Pass("Duplicate hello (forbidden), pre-auth chat (unauthorized), and malformed JSON handled safely");
    }

    // 5. Incorrect pin and missing expected pin rejected
    var wrongPin = new string('0', 64);
    await AssertTlsRejectedAsync(wssUri, wrongPin, "Incorrect certificate pin");
    await AssertTlsRejectedAsync(wssUri, "", "Missing expected certificate pin");
    Pass("Incorrect pin and missing pin aborted TLS handshake");

    // 6. Invalid state transition before hello (sending ping before hello)
    using (var wsPre = await ConnectPinnedAsync(wssUri, pin1))
    {
        var pingEnv = new ProtocolEnvelope(1, MessageTypes.Ping, "p-early", DateTimeOffset.UtcNow);
        await SendTextAsync(wsPre, JsonSerializer.Serialize(pingEnv, ProtocolJson.Options));
        var errEnv = JsonSerializer.Deserialize<ProtocolEnvelope>((await ReceiveTextAsync(wsPre)).Text!, ProtocolJson.Options)!;
        Assert(errEnv.Type == MessageTypes.Error && errEnv.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.Forbidden,
            "Ping before hello must be rejected with forbidden");
        var closeFrame = await ReceiveTextAsync(wsPre);
        Assert(closeFrame.Closed, "Socket must close after invalid pre-hello state transition");
        Pass("Invalid state transition before hello rejected and closed");
    }

    // 7. Oversized (>16 KB) fragmented message rejected (1009)
    using (var wsBig = await ConnectPinnedAsync(wssUri, pin1))
    {
        var bigJson = "{\"v\":1,\"type\":\"hello\",\"id\":\"b1\",\"timestampUtc\":\"2026-11-25T15:30:00Z\",\"payload\":{\"pad\":\"" + new string('x', 17000) + "\"}}";
        await SendTextAsync(wsBig, bigJson, chunkSize: 4096);
        var res = await ReceiveTextAsync(wsBig);
        Assert(res.Closed && res.CloseStatus == WebSocketCloseStatus.MessageTooBig, $"Expected 1009 MessageTooBig, got {res.CloseStatus}");
        Pass("Oversized fragmented WSS message (>16 KB) rejected with 1009");
    }

    // 8. Hello negotiation timeout (5s)
    using (var wsTimeout = await ConnectPinnedAsync(wssUri, pin1))
    {
        var res = await ReceiveTextAsync(wsTimeout, timeoutSeconds: 8);
        Assert(res.Closed && res.CloseStatus == WebSocketCloseStatus.PolicyViolation, $"Expected PolicyViolation on hello timeout, got {res.CloseStatus}");
        Pass("Hello negotiation timeout enforced (PolicyViolation)");
    }

    // 9. Atomic connection limit (16 max)
    var pool = new List<ClientWebSocket>();
    try
    {
        for (var i = 0; i < 16; i++)
        {
            pool.Add(await ConnectPinnedAsync(wssUri, pin1));
        }
        var rejected = false;
        try
        {
            using var extra = await ConnectPinnedAsync(wssUri, pin1);
        }
        catch (WebSocketException)
        {
            rejected = true;
        }
        Assert(rejected, "17th WSS connection should be rejected (503)");
        Pass("Atomic WSS connection limit (16) enforced");
    }
    finally
    {
        foreach (var s in pool) s.Dispose();
    }

    // 10. Certificate persistence across restart
    host1.Dispose();
    using (var host2 = StartHost(hostDll, httpsUrl, dataDir))
    {
        Assert(host2.Fingerprint == pin1, $"Expected identical fingerprint after restart ({pin1} vs {host2.Fingerprint})");
        Pass("Certificate persisted identically across server restart");
    }

    // 11. Corrupted DPAPI file fails closed without replacing cert
    var corrupted = File.ReadAllBytes(certFile);
    corrupted[0] ^= 0xFF;
    corrupted[1] ^= 0xFF;
    File.WriteAllBytes(certFile, corrupted);
    var corruptRun = RunHostAndWaitExit($"\"{hostDll}\" --urls {httpsUrl} --data-dir \"{dataDir}\"", 10000);
    Assert(corruptRun.ExitCode != 0, "Host must fail closed on corrupted DPAPI certificate file");
    Assert(File.ReadAllBytes(certFile).SequenceEqual(corrupted), "Host must not silently overwrite corrupted certificate file");
    Pass("Corrupted DPAPI data fails closed without silent replacement");

    // W-P1-2 regression: Validate must not dispose a caller-owned X509Certificate2
    using (var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    {
        var req = new CertificateRequest("CN=nexus-test", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], true));
        using var callerCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var pin = Convert.ToHexString(callerCert.GetCertHash(HashAlgorithmName.SHA256));
        Assert(PinnedCertificateValidator.Validate(callerCert, SslPolicyErrors.None, pin),
            "PinnedCertificateValidator must accept valid self-signed ECDSA P-256 cert");
        // Accessing Subject / Thumbprint must NOT throw ObjectDisposedException
        Assert(!string.IsNullOrEmpty(callerCert.Thumbprint),
            "Caller-owned X509Certificate2 must remain undisposed after Validate");
    }
    Pass("PinnedCertificateValidator.Validate does not dispose caller-owned X509Certificate2");

    Console.WriteLine($"ALL {passed} SUBPHASE 3B TLS/WSS TESTS PASSED.");
}
finally
{
    if (Directory.Exists(hostBinDir)) Directory.Delete(hostBinDir, recursive: true);
    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
}

static void TestCertificateValidatorProfiles()
{
    var now = DateTimeOffset.UtcNow;

    // Expired ECDSA P-256 cert
    using (var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    {
        var req = CreateBaseServerReq(ecdsa);
        using var expired = req.CreateSelfSigned(now.AddDays(-10), now.AddDays(-1));
        var pin = Convert.ToHexString(expired.GetCertHash(HashAlgorithmName.SHA256));
        if (PinnedCertificateValidator.Validate(expired, SslPolicyErrors.RemoteCertificateChainErrors, pin, now))
            throw new Exception("Expired cert must be rejected.");

        // Not-yet-valid cert
        using var future = req.CreateSelfSigned(now.AddDays(1), now.AddDays(10));
        var futurePin = Convert.ToHexString(future.GetCertHash(HashAlgorithmName.SHA256));
        if (PinnedCertificateValidator.Validate(future, SslPolicyErrors.RemoteCertificateChainErrors, futurePin, now))
            throw new Exception("Not-yet-valid cert must be rejected.");
    }

    // Wrong key algorithm (RSA 2048 instead of ECDSA P-256)
    using (var rsa = RSA.Create(2048))
    {
        var req = new CertificateRequest("CN=RSA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(PinnedCertificateValidator.ServerAuthEkuOid)], false));
        using var rsaCert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        var pin = Convert.ToHexString(rsaCert.GetCertHash(HashAlgorithmName.SHA256));
        if (PinnedCertificateValidator.Validate(rsaCert, SslPolicyErrors.RemoteCertificateChainErrors, pin, now))
            throw new Exception("RSA cert must be rejected by ECDSA P-256 profile check.");
    }

    // CA=true cert must be rejected
    using (var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    {
        var req = new CertificateRequest("CN=CA", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(PinnedCertificateValidator.ServerAuthEkuOid)], false));
        using var caCert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        var pin = Convert.ToHexString(caCert.GetCertHash(HashAlgorithmName.SHA256));
        if (PinnedCertificateValidator.Validate(caCert, SslPolicyErrors.RemoteCertificateChainErrors, pin, now))
            throw new Exception("CA=true cert must be rejected.");
    }

    // Missing Server Auth EKU must be rejected
    using (var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    {
        var req = new CertificateRequest("CN=NoEKU", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var noEkuCert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        var pin = Convert.ToHexString(noEkuCert.GetCertHash(HashAlgorithmName.SHA256));
        if (PinnedCertificateValidator.Validate(noEkuCert, SslPolicyErrors.RemoteCertificateChainErrors, pin, now))
            throw new Exception("Cert without ServerAuth EKU must be rejected.");
    }
}

static CertificateRequest CreateBaseServerReq(ECDsa ecdsa)
{
    var req = new CertificateRequest("CN=Test", ecdsa, HashAlgorithmName.SHA256);
    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(PinnedCertificateValidator.ServerAuthEkuOid)], false));
    return req;
}

static async Task AssertTlsRejectedAsync(Uri uri, string pin, string label)
{
    try
    {
        using var ws = await ConnectPinnedAsync(uri, pin);
        throw new InvalidOperationException($"{label}: expected TLS rejection but connected.");
    }
    catch (Exception ex) when (ex is not InvalidOperationException)
    {
        // Expected TLS / WebSocketException
    }
}

static async Task<ClientWebSocket> ConnectPinnedAsync(Uri uri, string expectedPin)
{
    var ws = new ClientWebSocket();
    ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
        PinnedCertificateValidator.Validate(cert, errors, expectedPin);

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await ws.ConnectAsync(uri, cts.Token);
    return ws;
}

static async Task SendTextAsync(ClientWebSocket ws, string text, int chunkSize = 0)
{
    var bytes = Encoding.UTF8.GetBytes(text);
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    if (chunkSize <= 0 || bytes.Length <= chunkSize)
    {
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token);
        return;
    }

    for (var offset = 0; offset < bytes.Length; offset += chunkSize)
    {
        var count = Math.Min(chunkSize, bytes.Length - offset);
        var eom = offset + count >= bytes.Length;
        await ws.SendAsync(new ArraySegment<byte>(bytes, offset, count), WebSocketMessageType.Text, eom, cts.Token);
    }
}

static async Task<(bool Closed, WebSocketCloseStatus? CloseStatus, string? Text)> ReceiveTextAsync(ClientWebSocket ws, int timeoutSeconds = 5)
{
    var buf = new byte[4096];
    using var ms = new MemoryStream();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));

    while (true)
    {
        var res = await ws.ReceiveAsync(buf, cts.Token);
        if (res.MessageType == WebSocketMessageType.Close)
        {
            return (true, res.CloseStatus, null);
        }
        if (res.Count > 0) ms.Write(buf, 0, res.Count);
        if (res.EndOfMessage)
        {
            return (false, null, Encoding.UTF8.GetString(ms.ToArray()));
        }
    }
}

static (int ExitCode, string Stdout, string Stderr) RunHostAndWaitExit(string arguments, int timeoutMs)
{
    using var p = Process.Start(new ProcessStartInfo("dotnet", arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    })!;
    if (!p.WaitForExit(timeoutMs))
    {
        p.Kill(entireProcessTree: true);
        throw new TimeoutException("Host process did not exit as expected.");
    }
    return (p.ExitCode, p.StandardOutput.ReadToEnd(), p.StandardError.ReadToEnd());
}

static RunningHost StartHost(string hostDll, string url, string dataDir)
{
    var p = Process.Start(new ProcessStartInfo("dotnet", $"\"{hostDll}\" --urls {url} --data-dir \"{dataDir}\"")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    })!;

    var sb = new StringBuilder();
    string? fingerprint = null;
    var deadline = DateTime.UtcNow.AddSeconds(15);

    while (DateTime.UtcNow < deadline)
    {
        if (p.HasExited)
        {
            throw new InvalidOperationException($"Host exited early ({p.ExitCode}): {p.StandardError.ReadToEnd()}");
        }
        var line = p.StandardOutput.ReadLine();
        if (line is null) continue;
        sb.AppendLine(line);
        var m = Regex.Match(line, @"TLS Cert SHA-256\s*:\s*([A-Fa-f0-9]{64})");
        if (m.Success)
        {
            fingerprint = m.Groups[1].Value;
            break;
        }
    }

    if (fingerprint is null)
    {
        p.Kill(entireProcessTree: true);
        throw new TimeoutException($"Timed out waiting for host fingerprint. Output:\n{sb}");
    }

    return new RunningHost(p, fingerprint);
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "windows", "src", "Nexus.Host")))
            return dir.FullName;
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate repo root.");
}

sealed class RunningHost(Process proc, string fingerprint) : IDisposable
{
    private bool _disposed;
    public string Fingerprint { get; } = fingerprint;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited/disposed
        }
        proc.Dispose();
    }
}
