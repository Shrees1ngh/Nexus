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
