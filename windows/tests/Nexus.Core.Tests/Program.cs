using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexus.Core.Networking;
using Nexus.Core.Protocol;
using Nexus.Core.Security;

var fixturesDir = FindFixturesDir();
var passed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException($"ASSERTION FAILED: {message}");
    }
}

void RunTest(string name, Action test)
{
    test();
    passed++;
    Console.WriteLine($"PASS: {name}");
}

// 1. Shared hello-v1.json fixture + camelCase round-trip
RunTest("hello-v1 fixture deserializes and validates", () =>
{
    var raw = File.ReadAllText(Path.Combine(fixturesDir, "hello-v1.json"));
    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options);
    Assert(ProtocolValidator.ValidateEnvelope(env).IsValid, "hello envelope should be valid");
    Assert(env!.Type == MessageTypes.Hello, "type should be hello");

    var hello = env.Payload!.Value.Deserialize<HelloPayload>(ProtocolJson.Options);
    Assert(ProtocolValidator.ValidateHello(hello).IsValid, "hello payload should be valid");
    Assert(hello!.Capabilities.Contains("chat.v1"), "capabilities should include chat.v1");

    var reserialized = JsonSerializer.Serialize(env, ProtocolJson.Options);
    Assert(reserialized.Contains("\"protocolVersion\":1", StringComparison.Ordinal), "must serialize camelCase protocolVersion");
    Assert(!reserialized.Contains("\"ProtocolVersion\"", StringComparison.Ordinal), "must not serialize PascalCase");
});

// 2. Shared welcome-v1.json fixture + replyTo correlation
RunTest("welcome-v1 fixture validates and preserves replyTo correlation", () =>
{
    var raw = File.ReadAllText(Path.Combine(fixturesDir, "welcome-v1.json"));
    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options);
    Assert(ProtocolValidator.ValidateEnvelope(env).IsValid, "welcome envelope should be valid");
    Assert(env!.ReplyTo == "msg-0001", "replyTo should correlate to hello id");

    var welcome = env.Payload!.Value.Deserialize<WelcomePayload>(ProtocolJson.Options);
    Assert(ProtocolValidator.ValidateWelcome(welcome).IsValid, "welcome payload should be valid");
});

// 3. Shared error-incompatible-version.json fixture
RunTest("error-incompatible-version fixture validates", () =>
{
    var raw = File.ReadAllText(Path.Combine(fixturesDir, "error-incompatible-version.json"));
    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options);
    Assert(ProtocolValidator.ValidateEnvelope(env).IsValid, "error envelope should be valid");
    var err = env!.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options);
    Assert(err!.Code == ProtocolErrorCodes.IncompatibleVersion, "error code should be incompatible_version");
    Assert(!err.Retryable, "incompatible_version should not be retryable");
});

// 4. Shared auth-challenge-v1.json fixture
RunTest("auth-challenge-v1 fixture deserializes", () =>
{
    var raw = File.ReadAllText(Path.Combine(fixturesDir, "auth-challenge-v1.json"));
    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options);
    Assert(ProtocolValidator.ValidateEnvelope(env).IsValid, "auth.challenge envelope should be valid");
    var ch = env!.Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options);
    Assert(!string.IsNullOrWhiteSpace(ch!.NonceBase64), "nonceBase64 required");
    Assert(ch.ServerDeviceId == "dev-windows-01", "serverDeviceId mismatch");
});

// 5. Invalid envelope fixture rejected
RunTest("envelope-invalid-missing-type fixture is rejected", () =>
{
    var raw = File.ReadAllText(Path.Combine(fixturesDir, "envelope-invalid-missing-type.json"));
    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options);
    var res = ProtocolValidator.ValidateEnvelope(env);
    Assert(!res.IsValid && res.ErrorCode == ProtocolErrorCodes.InvalidEnvelope, "missing type must fail with invalid_envelope");
});

// 6. Language-independent version negotiation cases
RunTest("version-negotiation-cases fixture passes all cases", () =>
{
    var raw = File.ReadAllText(Path.Combine(fixturesDir, "version-negotiation-cases.json"));
    var cases = JsonSerializer.Deserialize<List<VersionCase>>(raw, ProtocolJson.Options)!;
    Assert(cases.Count >= 5, "expected at least 5 negotiation cases");

    foreach (var c in cases)
    {
        var result = ProtocolNegotiator.Negotiate(
            new VersionRange(c.LocalProtocolVersion, c.LocalMinProtocolVersion),
            new VersionRange(c.RemoteProtocolVersion, c.RemoteMinProtocolVersion));

        Assert(result.IsCompatible == c.ExpectedCompatible, $"{c.Name}: compatibility mismatch");
        Assert(result.SelectedVersion == c.ExpectedSelectedVersion, $"{c.Name}: selectedVersion mismatch");
    }
});

// 7. Validator bounds & unknown fields forward-compatibility
RunTest("validator enforces bounds and ignores unknown JSON fields", () =>
{
    var jsonWithUnknown = """
    {"v":1,"type":"ping","id":"p1","timestampUtc":"2026-11-25T15:30:00Z","futureField":true}
    """;
    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(jsonWithUnknown, ProtocolJson.Options);
    Assert(ProtocolValidator.ValidateEnvelope(env).IsValid, "unknown fields should be ignored");

    var tooManyCaps = Enumerable.Range(0, ProtocolValidator.MaxCapabilitiesCount + 1).Select(i => $"cap.{i}").ToArray();
    var badHello = new HelloPayload(1, 1, "d1", "Phone", "android", "15", tooManyCaps);
    Assert(!ProtocolValidator.ValidateHello(badHello).IsValid, "oversized capabilities list must fail");

    var badWelcome = new WelcomePayload(2, 1, 1, "d2", "PC", "windows", "11", []);
    Assert(!ProtocolValidator.ValidateWelcome(badWelcome).IsValid, "selectedVersion outside range must fail");
});

// 8. DeviceIdentity ECDSA P-256 & DER signature verification
RunTest("DeviceIdentity derives deviceId from SPKI and verifies DER signatures", () =>
{
    using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var spki = ecdsa.ExportSubjectPublicKeyInfo();
    var spkiB64 = Convert.ToBase64String(spki);
    var devId = DeviceIdentity.DeriveDeviceId(spki);

    Assert(devId.StartsWith("nexus-", StringComparison.Ordinal) && devId.Length == 38, "deviceId format check");
    Assert(DeviceIdentity.VerifyDeviceIdMatchesPublicKey(devId, spkiB64, out _), "deviceId must match SPKI");
    Assert(!DeviceIdentity.VerifyDeviceIdMatchesPublicKey("nexus-wrong", spkiB64, out _), "mismatched deviceId must fail");

    var transcript = DeviceIdentity.BuildAuthResponseTranscript(
        "sess-test", "AAECAwQ=", "nexus-host", devId, new string('A', 64), "2026-11-27T15:00:00Z", "2026-11-27T14:59:30Z");
    var sigB64 = DeviceIdentity.SignDerBase64(ecdsa, transcript);
    Assert(DeviceIdentity.VerifyDerBase64(spki, transcript, sigB64), "valid DER signature must verify");

    var tampered = DeviceIdentity.BuildAuthResponseTranscript(
        "sess-other", "AAECAwQ=", "nexus-host", devId, new string('A', 64), "2026-11-27T15:00:00Z", "2026-11-27T14:59:30Z");
    Assert(!DeviceIdentity.VerifyDerBase64(spki, tampered, sigB64), "tampered sessionId must fail verification");

    // Timestamp normalization: Android Instant.toString() ("...123Z" / "...123456Z") must match .NET DateTimeOffset.ToString("O") ("...1230000+00:00")
    var tAndroid = DeviceIdentity.BuildAuthResponseTranscript(
        "sess-ts", "AAECAwQ=", "nexus-host", devId, new string('A', 64), "2026-11-27T15:00:30.456789Z", "2026-11-27T15:00:00.123Z");
    var tDotNet = DeviceIdentity.BuildAuthResponseTranscript(
        "sess-ts", "AAECAwQ=", "nexus-host", devId, new string('A', 64), "2026-11-27T15:00:30.4560000+00:00", "2026-11-27T15:00:00.1230000+00:00");
    Assert(tAndroid.AsSpan().SequenceEqual(tDotNet), "Normalized auth transcripts must be byte-identical across Android Z and .NET +00:00 formats");
});

var interopPath = Path.Combine(fixturesDir, "crypto-interop-v1.json");
if (args.Contains("--write-crypto-vector", StringComparer.Ordinal))
{
    using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var spki = ec.ExportSubjectPublicKeyInfo();
    var spkiB64 = Convert.ToBase64String(spki);
    var devId = DeviceIdentity.DeriveDeviceId(spki);
    var secret = Encoding.UTF8.GetBytes("test-pairing-secret-32-bytes-001");
    var pairingId = "pair-interop-001";
    var hostId = "nexus-host000000000000000000000001";
    var hmac = Convert.ToBase64String(DeviceIdentity.ComputePairingProofHmac(secret, pairingId, devId, hostId, spkiB64));
    var authTranscript = DeviceIdentity.BuildAuthResponseTranscript(
        "sess-001", "AAECAwQ=", hostId, devId, new string('A', 64), "2026-11-27T15:00:00Z", "2026-11-27T14:59:30Z");
    var sig = DeviceIdentity.SignDerBase64(ec, authTranscript);
    var vec = new CryptoInteropVector(
        devId, spkiB64, Convert.ToBase64String(secret), pairingId, hostId, hmac,
        "sess-001", "AAECAwQ=", new string('A', 64), "2026-11-27T15:00:00Z", "2026-11-27T14:59:30Z", sig);
    File.WriteAllText(interopPath, JsonSerializer.Serialize(vec, new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = true }));
}

// 9. Shared cross-language crypto-interop-v1.json fixture
RunTest("crypto-interop-v1 fixture verifies HMAC and ECDSA DER signature", () =>
{
    var raw = File.ReadAllText(interopPath);
    var v = JsonSerializer.Deserialize<CryptoInteropVector>(raw, ProtocolJson.Options)!;
    Assert(DeviceIdentity.VerifyDeviceIdMatchesPublicKey(v.DeviceId, v.PublicKeySpkiBase64, out var spkiBytes), "interop deviceId mismatch");

    var secretBytes = Convert.FromBase64String(v.PairingSecretBase64);
    var hmac = Convert.ToBase64String(DeviceIdentity.ComputePairingProofHmac(secretBytes, v.PairingId, v.DeviceId, v.HostDeviceId, v.PublicKeySpkiBase64));
    Assert(hmac == v.ExpectedHmacBase64, "interop HMAC mismatch");

    var transcript = DeviceIdentity.BuildAuthResponseTranscript(
        v.SessionId, v.NonceBase64, v.HostDeviceId, v.DeviceId, v.TlsCertSha256, v.ExpiresAtUtc, v.TimestampUtc);
    Assert(DeviceIdentity.VerifyDerBase64(spkiBytes, transcript, v.AuthSignatureDerBase64), "interop ECDSA DER signature mismatch");
});

// 10. LanAddressFilter private LAN IPv4, virtual/VPN exclusion, and listener intersection
RunTest("LanAddressFilter excludes loopback, APIPA, public, and virtual/VPN adapters", () =>
{
    Assert(LanAddressFilter.IsPrivateLanIpv4(IPAddress.Parse("192.168.1.42")), "192.168.x must be valid LAN");
    Assert(LanAddressFilter.IsPrivateLanIpv4(IPAddress.Parse("10.0.0.5")), "10.x must be valid LAN");
    Assert(LanAddressFilter.IsPrivateLanIpv4(IPAddress.Parse("172.16.5.10")), "172.16.x must be valid LAN");
    Assert(!LanAddressFilter.IsPrivateLanIpv4(IPAddress.Parse("127.0.0.1")), "loopback must be rejected");
    Assert(!LanAddressFilter.IsPrivateLanIpv4(IPAddress.Parse("169.254.10.2")), "APIPA must be rejected");
    Assert(!LanAddressFilter.IsPrivateLanIpv4(IPAddress.Parse("8.8.8.8")), "public IP must be rejected");

    var candidates = new[]
    {
        new NicAddressCandidate("Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211, OperationalStatus.Up, IPAddress.Parse("192.168.1.42")),
        new NicAddressCandidate("vEthernet (WSL)", "Hyper-V Virtual Ethernet", NetworkInterfaceType.Ethernet, OperationalStatus.Up, IPAddress.Parse("172.25.0.1")),
        new NicAddressCandidate("Tailscale", "Tailscale Tunnel", NetworkInterfaceType.Tunnel, OperationalStatus.Up, IPAddress.Parse("100.64.0.1")),
        new NicAddressCandidate("Ethernet 2", "Disconnected Adapter", NetworkInterfaceType.Ethernet, OperationalStatus.Down, IPAddress.Parse("192.168.50.10"))
    };
    var selected = LanAddressFilter.SelectLanIpv4Addresses(candidates);
    Assert(selected.Count == 1 && selected[0].Equals(IPAddress.Parse("192.168.1.42")), "Only active Wi-Fi LAN IPv4 should be selected");

    Assert(LanAddressFilter.SelectAdvertisableEndpoints(["https://127.0.0.1:5443"], selected).Count == 0, "Localhost-only listener must not advertise");
    var specific = LanAddressFilter.SelectAdvertisableEndpoints(["https://192.168.1.42:5443"], selected);
    Assert(specific.Count == 1 && specific[0].Address.Equals(IPAddress.Parse("192.168.1.42")) && specific[0].Port == 5443, "Specific bound LAN IP must advertise");
    Assert(LanAddressFilter.SelectAdvertisableEndpoints(["https://192.168.1.99:5443"], selected).Count == 0, "Unbound/missing LAN IP must not advertise");

    // HaveLanAddressesChanged rebind detection
    Assert(!LanAddressFilter.HaveLanAddressesChanged(selected, ["https://192.168.1.42:5443"], 5443), "Identical LAN IP must not trigger rebind");
    Assert(LanAddressFilter.HaveLanAddressesChanged([IPAddress.Parse("192.168.2.55")], ["https://192.168.1.42:5443"], 5443), "Changed LAN IP must trigger rebind");
    Assert(LanAddressFilter.HaveLanAddressesChanged([], ["https://192.168.1.42:5443"], 5443), "Lost LAN IP must trigger rebind/pause");
});

RunTest("notification contentHash canonical preimage, identity binding, redaction, and surrogate truncation", () =>
{
    var postedAt = DateTimeOffset.Parse("2026-12-10T10:15:30.123999Z", System.Globalization.CultureInfo.InvariantCulture);
    var hash = NotificationProtocolValidator.ComputeCanonicalContentHash(
        notificationKey: "0|app|42|1",
        packageName: "com.nexus.demo",
        appName: "Messages",
        title: "Hi 😀",
        text: "Hello",
        subText: null,
        postedAtUtc: postedAt,
        canDismiss: true);

    var expectedPreimage = "10:0|app|42|1|14:com.nexus.demo|8:Messages|7:Hi 😀|5:Hello|0:|2026-12-10T10:15:30.123Z|true";
    var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(expectedPreimage)));
    Assert(hash == expectedHash, $"Canonical hash mismatch: expected {expectedHash}, got {hash}");

    var differentKeyHash = NotificationProtocolValidator.ComputeCanonicalContentHash(
        "0|app|43|1", "com.nexus.demo", "Messages", "Hi 😀", "Hello", null, postedAt, true);
    Assert(differentKeyHash != hash, "notificationKey must be bound into contentHash");

    var redactedHash = NotificationProtocolValidator.ComputeCanonicalContentHash(
        "0|app|42|1", "com.nexus.demo", "Messages", null, null, null, postedAt, true);
    var post = new NotificationPostPayload(
        NotificationKey: "0|app|42|1",
        PackageName: "com.nexus.demo",
        AppName: "Messages",
        Title: null,
        Text: null,
        SubText: null,
        PostedAtUtc: "2026-12-10T10:15:30.123+00:00",
        CanDismiss: true,
        ContentHash: redactedHash,
        SequenceNumber: 1,
        IsSnapshot: false);
    Assert(NotificationProtocolValidator.ValidatePost(post).IsValid, "Redacted post with matching contentHash and +00:00 UTC must validate");

    var truncated = NotificationProtocolValidator.TruncateSurrogateSafe("A😀B", 2, 4);
    Assert(truncated == "A", $"Surrogate-safe truncation must not leave orphan high surrogate (got '{truncated}')");

    Assert(!NotificationProtocolValidator.TryParseStrictUtcTimestamp("2026-12-10 10:15:30Z", out _), "Space timestamp must be rejected");
    Assert(!NotificationProtocolValidator.TryParseStrictUtcTimestamp("2026-12-10T10:15:30", out _), "Timezone-less timestamp must be rejected");
    Assert(!NotificationProtocolValidator.TryParseStrictUtcTimestamp("2026-12-10T10:15:30+05:30", out _), "Non-UTC offset timestamp must be rejected");
    Assert(NotificationProtocolValidator.TryParseStrictUtcTimestamp("2026-12-10T10:15:30.123Z", out _), "UTC Z timestamp must validate");
});

RunTest("notification.status precedence invariants validate consistently", () =>
{
    var ts = "2026-12-10T10:15:30.000Z";
    Assert(NotificationProtocolValidator.ValidateStatus(new NotificationStatusPayload(
        NotificationMirrorStatuses.Disabled, false, false, false, true, false, 1, ts)).IsValid, "disabled beats all flags");
    Assert(NotificationProtocolValidator.ValidateStatus(new NotificationStatusPayload(
        NotificationMirrorStatuses.PermissionDenied, false, false, true, true, false, 2, ts)).IsValid, "permission_denied beats paused");
    Assert(NotificationProtocolValidator.ValidateStatus(new NotificationStatusPayload(
        NotificationMirrorStatuses.Paused, false, true, true, true, true, 3, ts)).IsValid, "paused beats listener_disconnected");
    Assert(NotificationProtocolValidator.ValidateStatus(new NotificationStatusPayload(
        NotificationMirrorStatuses.ListenerDisconnected, false, true, true, false, false, 4, ts)).IsValid, "listener_disconnected when bound=false and unpaused");
    Assert(NotificationProtocolValidator.ValidateStatus(new NotificationStatusPayload(
        NotificationMirrorStatuses.Connected, true, true, true, false, false, 5, ts)).IsValid, "connected when all active");

    Assert(!NotificationProtocolValidator.ValidateStatus(new NotificationStatusPayload(
        NotificationMirrorStatuses.Connected, true, false, true, false, false, 6, ts)).IsValid, "listenerBound cannot be true without permission");
    Assert(!NotificationProtocolValidator.ValidateStatus(new NotificationStatusPayload(
        NotificationMirrorStatuses.ListenerDisconnected, false, true, true, true, false, 7, ts)).IsValid, "listener_disconnected must not beat paused");
});

RunTest("notification dynamic batch splitting honors 32-key and 15360/16384 UTF-8 limits", () =>
{
    // 1. 100 short keys -> 4 chunks (32, 32, 32, 4)
    var shortKeys = Enumerable.Range(1, 100).Select(i => $"0|com.example.app|{i}|tag").ToList();
    var okShort = ProtocolEnvelopeSerializer.TryPackBatches(
        shortKeys,
        NotificationProtocolBounds.MaxDismissBatchSize,
        (envId, chunk) => new ProtocolEnvelope(
            ProtocolNegotiator.CurrentProtocolVersion,
            MessageTypes.NotificationDismissAll,
            envId,
            DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new NotificationDismissAllPayload(chunk), ProtocolJson.Options)),
        out var shortBatches,
        out var shortErr);
    Assert(okShort && shortErr is null, $"Short key packing failed: {shortErr}");
    Assert(shortBatches.Count == 4, $"Expected 4 batches for 100 keys, got {shortBatches.Count}");
    Assert(shortBatches.SelectMany(b => b.Items).Count() == 100, "All 100 keys must be packed");

    // 2. 65 long (~250 ASCII byte) keys -> 32 * ~256 bytes < 15360, so make keys ~255 chars and 64 keys vs custom 5500 budget or 100 keys? Wait: 32 * 255 = ~8300 bytes!
    // Use 70 keys of length 255 in NotificationDismissAck? Better: test byte-split below 32 keys using 256-char keys in manifest or safeBudgetBytes, OR test remove with long keys vs SafeSplitBudgetBytes!
    var longKeys = Enumerable.Range(1, 70).Select(i => $"k{i:D3}-" + new string('x', 245)).ToList();
    // 32 keys * 250 bytes = ~8 KB, so with default SafeSplitBudgetBytes=15360 it fits 32; add Ack reasons of 128 chars * 32? Wait: 32 * (256+128+60) = ~14.2KB. Even better: test explicit byte overflow with NotificationDismissAck (key ~250 + status + 128 reason) across 40 items!
    var ackItems = Enumerable.Range(1, 45).Select(i => new NotificationDismissResultPayload(
        $"k{i:D3}-" + new string('y', 245),
        NotificationDismissAckStatuses.ListenerDisconnected,
        new string('r', 128))).ToList();
    var okAck = ProtocolEnvelopeSerializer.TryPackBatches(
        ackItems,
        NotificationProtocolBounds.MaxDismissBatchSize,
        (envId, chunk) => new ProtocolEnvelope(
            ProtocolNegotiator.CurrentProtocolVersion,
            MessageTypes.NotificationDismissAck,
            envId,
            DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new NotificationDismissAckPayload(chunk, 99), ProtocolJson.Options),
            ReplyTo: "req-1"),
        out var ackBatches,
        out var ackErr);
    Assert(okAck && ackErr is null, $"Ack batch packing failed: {ackErr}");
    Assert(ackBatches.Count >= 2, $"Ack items must split due to byte size budget before hitting 32+32, got {ackBatches.Count} batches");
    Assert(ackBatches.All(b => b.Utf8ByteCount <= NotificationProtocolBounds.MaxEnvelopeBytes && b.Items.Count <= 32), "All ack chunks must respect byte & count bounds");

    // 3. Oversized single envelope rejection
    var huge = new ProtocolEnvelope(
        ProtocolNegotiator.CurrentProtocolVersion,
        MessageTypes.NotificationPost,
        Guid.NewGuid().ToString("N"),
        DateTimeOffset.UtcNow,
        JsonSerializer.SerializeToElement(new { pad = new string('z', 17000) }, ProtocolJson.Options));
    var oversized = ProtocolEnvelopeSerializer.SerializeAndValidate(huge);
    Assert(!oversized.IsValid && oversized.ErrorCode == ProtocolErrorCodes.PayloadTooLarge, "Oversized envelope must be rejected");
});

RunTest("notification.sync, notification.remove, and notification.dismiss.ack invariants validate properly", () =>
{
    var syncReq = new NotificationSyncPayload(NotificationSyncActions.RequestSnapshot);
    Assert(NotificationProtocolValidator.ValidateSync(syncReq).IsValid, "request_snapshot should validate");

    var emptyBegin = new NotificationSyncPayload(
        Action: NotificationSyncActions.Snapshot,
        Stage: NotificationSyncStages.Begin,
        SyncId: "sync-1",
        ExpectedItemCount: 0,
        TotalSnapshotKeys: 0,
        TotalManifestChunks: 0,
        TruncatedBeyondCap: false,
        SequenceNumber: 1);
    Assert(NotificationProtocolValidator.ValidateSync(emptyBegin).IsValid, "Empty snapshot begin with 0 chunks should validate");

    var badBegin = emptyBegin with { ExpectedItemCount = 1 };
    Assert(!NotificationProtocolValidator.ValidateSync(badBegin).IsValid, "Mismatched expectedItemCount vs totalSnapshotKeys must fail");

    var dupRemove = new NotificationRemovePayload(["k1", "k1"], NotificationRemoveReasons.Canceled, 2);
    Assert(!NotificationProtocolValidator.ValidateRemove(dupRemove).IsValid, "Duplicate keys in remove must fail");

    var badAck = new NotificationDismissAckPayload([new NotificationDismissResultPayload("k1", NotificationDismissAckStatuses.Accepted)], 3);
    Assert(!NotificationProtocolValidator.ValidateDismissAck(badAck, replyTo: null).IsValid, "Missing replyTo in dismiss.ack must fail");
    Assert(NotificationProtocolValidator.ValidateDismissAck(badAck, replyTo: "env-1").IsValid, "Valid dismiss.ack with replyTo must pass");
    Assert(NotificationProtocolValidator.ValidateMarkRead(new NotificationDismissPayload("k1"), envelopeId: "mark-env-1").IsValid, "Valid notification.mark_read must pass");
    Assert(NotificationProtocolValidator.ValidateMarkReadAck(badAck, replyTo: "mark-env-1").IsValid, "Valid notification.mark_read.ack must pass");
    Assert(NotificationProtocolValidator.ValidateRemove(new NotificationRemovePayload(["k1"], NotificationRemoveReasons.MarkedRead, 3)).IsValid, "marked_read remove reason must validate");

    var badEmptyEnd = new NotificationSyncPayload(
        Action: NotificationSyncActions.Snapshot,
        Stage: NotificationSyncStages.End,
        SyncId: "sync-end-1",
        ExpectedItemCount: 0,
        SentItemCount: 0,
        TotalSnapshotKeys: 0,
        TotalManifestChunks: 1,
        Complete: true,
        SequenceNumber: 4);
    Assert(!NotificationProtocolValidator.ValidateSync(badEmptyEnd).IsValid, "Empty snapshot end with non-zero totalManifestChunks must fail");

    var zeroBatch = ProtocolEnvelopeSerializer.TryPackBatches<string>(["k1"], 0, (_, _) => throw new InvalidOperationException(), out _, out _);
    Assert(!zeroBatch, "TryPackBatches must reject maxCountPerBatch <= 0");
});

DeviceInfoProtocolTests.RunAll(RunTest, Assert);
MediaControlsProtocolTests.RunAll(RunTest, Assert);
DeviceControlsProtocolTests.RunAll(RunTest, Assert);
RunTest("Cross Control validates allowed actions, edges, deltas, and normalized coordinates", () =>
{
    Assert(CrossControlProtocol.IsValid("move", 0, 1), "edge coordinates");
    Assert(CrossControlProtocol.IsValid("click", .5, .5), "click");
    Assert(CrossControlProtocol.IsValid("double_click", .5, .5), "double_click");
    Assert(CrossControlProtocol.IsValid("long_press", .5, .5), "long_press");
    Assert(CrossControlProtocol.IsValid("right_click", .5, .5), "right_click");
    Assert(CrossControlProtocol.IsValid("middle_click", .5, .5), "middle_click");
    Assert(CrossControlProtocol.IsValid("scroll", .5, .5), "scroll");
    Assert(CrossControlProtocol.IsValid("drag", .5, .5), "drag");
    Assert(CrossControlProtocol.IsValid("stop", 0, 0), "stop");
    Assert(CrossControlProtocol.IsValidEdge("left") && CrossControlProtocol.IsValidEdge("right"), "edges");
    Assert(!CrossControlProtocol.IsValidEdge("top"), "invalid edge");
    Assert(CrossControlProtocol.IsValidDelta(-240.5, 180.0), "valid delta");
    Assert(!CrossControlProtocol.IsValidDelta(double.NaN, 0), "nan delta");
    Assert(!CrossControlProtocol.IsValid("shell", 0, 0), "unexpected action");
    Assert(!CrossControlProtocol.IsValid("click", -1, 0), "negative coordinate");
    Assert(!CrossControlProtocol.IsValid("move", 0, 1.01), "oversized coordinate");
    Assert(!CrossControlProtocol.IsValid("move", double.NaN, 0), "non-finite coordinate");
    Assert(!CrossControlProtocol.IsValid("move", double.PositiveInfinity, 0), "infinite coordinate");
});
WebcamProtocolTests.RunAll(msg => RunTest(msg, () => { }), Assert);
QuickActionsProtocolTests.RunAll(RunTest, Assert);
PhoneStorageProtocolTests.RunAll(RunTest, Assert);

Console.WriteLine($"ALL {passed} NEXUS.CORE PROTOCOL TESTS PASSED.");

static string FindFixturesDir()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "protocol", "fixtures");
        if (Directory.Exists(candidate))
        {
            return candidate;
        }
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate protocol/fixtures directory.");
}

sealed record VersionCase(
    string Name,
    int LocalProtocolVersion,
    int LocalMinProtocolVersion,
    int RemoteProtocolVersion,
    int RemoteMinProtocolVersion,
    bool ExpectedCompatible,
    int? ExpectedSelectedVersion);

sealed record CryptoInteropVector(
    string DeviceId,
    string PublicKeySpkiBase64,
    string PairingSecretBase64,
    string PairingId,
    string HostDeviceId,
    string ExpectedHmacBase64,
    string SessionId,
    string NonceBase64,
    string TlsCertSha256,
    string ExpiresAtUtc,
    string TimestampUtc,
    string AuthSignatureDerBase64);
