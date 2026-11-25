using System.Text.Json;
using Nexus.Core.Protocol;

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
