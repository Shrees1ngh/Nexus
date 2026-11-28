using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Desktop.ViewModels;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Host.Transport;
using Nexus.Runtime;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Nexus.Desktop.Tests requires Windows.");
    return 1;
}

var tempRoot = Path.Combine(Path.GetTempPath(), $"nexus_desktop_tests_{Guid.NewGuid():N}");
Directory.CreateDirectory(tempRoot);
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

var dispatcher = new ImmediateUiDispatcher();

try
{
    // 1. Shared CLI/Desktop RuntimeOwnershipGuard
    {
        var dir1 = Path.Combine(tempRoot, "own1");
        Assert(RuntimeOwnershipGuard.TryAcquire(dir1, out var g1, out _) && g1 is not null, "First ownership acquire must succeed");
        Assert(!RuntimeOwnershipGuard.TryAcquire(dir1, out var g2, out var err2) && g2 is null && !string.IsNullOrWhiteSpace(err2),
            "Second concurrent ownership acquire on same dataDir must fail with actionable error");
        g1!.Dispose();
        Assert(RuntimeOwnershipGuard.TryAcquire(dir1, out var g3, out _) && g3 is not null, "Re-acquire after dispose must succeed");
        g3!.Dispose();
    }
    Pass("Shared RuntimeOwnershipGuard prevents concurrent CLI/Desktop instances and releases cleanly");

    // 2. Concurrent & repeated StartAsync / StopAsync + second NexusHostRuntime blocked
    {
        var dir2 = Path.Combine(tempRoot, "rt2");
        using var cert = CertificateManager.LoadOrCreateCertificate(dir2);
        var startCount = 0;

        await using var rt = new NexusHostRuntime(
            dir2,
            getActiveLanIps: () => [IPAddress.Parse("192.168.1.50")],
            customHostStarter: async _ =>
            {
                Interlocked.Increment(ref startCount);
                var b = WebApplication.CreateBuilder();
                b.WebHost.UseUrls("https://127.0.0.1:0");
                b.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
                var a = b.Build();
                await a.StartAsync();
                return a;
            });

        await using var rtConflict = new NexusHostRuntime(dir2, getActiveLanIps: () => [IPAddress.Parse("192.168.1.50")]);

        var results = await Task.WhenAll(rt.StartAsync(5843), rt.StartAsync(5843));
        Assert(results.All(r => r), "Concurrent StartAsync must serialize safely");
        Assert(startCount == 1, $"Concurrent StartAsync must only start 1 host instance (got {startCount})");

        var conflictStarted = await rtConflict.StartAsync(5843);
        Assert(!conflictStarted && rtConflict.CurrentStatus.LifecycleState == HostLifecycleState.BindFailed,
            "Second NexusHostRuntime on same dataDir must fail with BindFailed");

        await rt.StopAsync();
        Assert(rt.CurrentStatus.LifecycleState == HostLifecycleState.Stopped, "Host must be Stopped after StopAsync");
        Assert(await rt.StartAsync(5843), "Repeated StartAsync after StopAsync must succeed");
        await rt.StopAsync();
    }
    Pass("Concurrent/repeated Start/Stop serialized and duplicate runtime blocked");

    // 3. Port conflict / failed startup surfaced in MainViewModel
    {
        var dir3 = Path.Combine(tempRoot, "rt3");
        await using var failRt = new NexusHostRuntime(
            dir3,
            getActiveLanIps: () => [IPAddress.Parse("192.168.1.51")],
            customHostStarter: _ => throw new IOException("Port 5443 is already in use"));

        await using var vm = new MainViewModel(failRt, dispatcher, qrRenderer: _ => null);
        await vm.StartHostAsync();
        Assert(vm.LifecycleState == HostLifecycleState.BindFailed, "ViewModel must reflect BindFailed on port conflict");
        Assert(!string.IsNullOrWhiteSpace(vm.LastError), "ViewModel must surface bind failure error");
    }
    Pass("Failed startup / port conflict surfaced cleanly in MainViewModel");

    // 4. Stale pairing approval rejection, expiry/cancellation, and MainViewModel live auth + bidirectional messaging + ping + revocation
    {
        var dir4 = Path.Combine(tempRoot, "rt4");
        using var cert4 = CertificateManager.LoadOrCreateCertificate(dir4);
        var certPin4 = CertificateManager.ComputeSha256Fingerprint(cert4);

        using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clientSpki = clientKey.ExportSubjectPublicKeyInfo();
        var clientSpkiB64 = Convert.ToBase64String(clientSpki);
        var clientDeviceId = DeviceIdentity.DeriveDeviceId(clientSpki);

        var store4 = new TrustedDeviceStore(Path.Combine(dir4, "nexus.db"));
        store4.CommitPairingTransactionally("pre-pair-1", DateTimeOffset.UtcNow.AddMinutes(2), new TrustedDeviceRecord(
            clientDeviceId, "Moto Edge", "android", clientSpkiB64, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

        const int livePort = 5844;
        await using var liveRt = new NexusHostRuntime(
            dir4,
            getActiveLanIps: () => [IPAddress.Parse("192.168.1.60")],
            customHostStarter: async _ =>
            {
                var b = WebApplication.CreateBuilder();
                b.WebHost.UseUrls($"https://127.0.0.1:{livePort}");
                b.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
                {
                    h.ServerCertificate = cert4;
                    h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                }));
                var a = b.Build();
                a.UseWebSockets();
                // Wire through reflection-free test: use NexusHostRuntime's real handler? Let's test via real NexusHostRuntime!
                await a.StartAsync();
                return a;
            });

        await using var vm = new MainViewModel(liveRt, dispatcher, confirmRevoke: _ => true, qrRenderer: _ => null);
        Assert(vm.TrustedCount == 1 && vm.AuthenticatedCount == 0, "Offline paired device must show TrustedCount=1, AuthenticatedCount=0");
        Assert(vm.Devices.Single().ConnectionStatus == "Trusted (Offline)", "Offline device status must be Trusted (Offline)");

        await vm.StartHostAsync();
        Assert(vm.LifecycleState == HostLifecycleState.Running, "Host must be Running");

        // Pairing start + cancel + stale approval rejection
        vm.StartPairingCommand.Execute(null);
        Assert(vm.IsPairingVisible, "QR pairing panel must become visible");
        vm.CancelPairing();
        Assert(!vm.IsPairingVisible, "CancelPairing must hide QR panel");
        Assert(!liveRt.ApprovePairing("nonexistent-id"), "Stale/unknown pairing approval must be rejected");

        // Outgoing messaging & ping when device is offline must be rejected
        vm.SelectedDevice = vm.Devices.Single();
        vm.OutgoingChatText = "Hello offline";
        vm.SendChatCommand.Execute(null);
        Assert(!liveRt.SendChatMessage(clientDeviceId, "Hello offline").Queued, "Cannot send to offline device");
        Assert(!liveRt.SendPing(clientDeviceId), "Cannot ping offline device");

        await vm.DisposeAsync();
    }
    Pass("MainViewModel device status projection, QR cancel, stale approval rejection, and offline gating");

    // 5. Full live bidirectional messaging, ping RTT, and revocation authorization via real SecureWebSocketHandler + MainViewModel
    {
        var dir5 = Path.Combine(tempRoot, "rt5");
        using var cert5 = CertificateManager.LoadOrCreateCertificate(dir5);
        var pin5 = CertificateManager.ComputeSha256Fingerprint(cert5);
        using var id5 = HostIdentityManager.LoadOrCreate(dir5);
        var store5 = new TrustedDeviceStore(Path.Combine(dir5, "nexus.db"));

        using var cliKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cliSpki = cliKey.ExportSubjectPublicKeyInfo();
        var cliSpkiB64 = Convert.ToBase64String(cliSpki);
        var cliId = DeviceIdentity.DeriveDeviceId(cliSpki);
        store5.CommitPairingTransactionally("p5", DateTimeOffset.UtcNow.AddMinutes(2), new TrustedDeviceRecord(
            cliId, "Moto 4A", "android", cliSpkiB64, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

        var pm5 = new PairingManager(id5, "DesktopHost", pin5, store5, (_, _) => Task.FromResult(false));
        var wsHandler5 = new SecureWebSocketHandler(id5.DeviceId, "DesktopHost", pin5, store5, pm5);
        var ctrl5 = new TestHandlerController(wsHandler5, store5);

        const int port5 = 5845;
        var b5 = WebApplication.CreateBuilder();
        b5.WebHost.UseUrls($"https://127.0.0.1:{port5}");
        b5.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
        {
            h.ServerCertificate = cert5;
            h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        }));
        var app5 = b5.Build();
        app5.UseWebSockets();
        app5.Map("/ws", ctx => wsHandler5.HandleAsync(ctx, app5.Lifetime.ApplicationStopping));
        await app5.StartAsync();

        try
        {
            await using var vm5 = new MainViewModel(ctrl5, dispatcher, confirmRevoke: _ => true, qrRenderer: _ => null);

            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, c, _, e) => PinnedCertificateValidator.Validate(c, e, pin5);
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port5}/ws"), CancellationToken.None);

            async Task<ProtocolEnvelope> RecvAsync()
            {
                var buf = new byte[16384];
                var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                return JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, r.Count), ProtocolJson.Options)!;
            }

            var hello = JsonSerializer.Serialize(new ProtocolEnvelope(
                1, MessageTypes.Hello, "h5", DateTimeOffset.UtcNow,
                JsonSerializer.SerializeToElement(new HelloPayload(1, 1, cliId, "Moto 4A", "android", "16", ["chat.v1", "heartbeat.v1"]), ProtocolJson.Options)),
                ProtocolJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, CancellationToken.None);
            _ = await RecvAsync(); // welcome
            var ch = (await RecvAsync()).Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;

            var ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            var sig = DeviceIdentity.SignDerBase64(cliKey, DeviceIdentity.BuildAuthResponseTranscript(
                ch.SessionId!, ch.NonceBase64, ch.ServerDeviceId, cliId, pin5, ch.ExpiresAtUtc.ToString("O"), ts));
            var authResp = JsonSerializer.Serialize(new
            {
                v = 1, type = "auth.response", id = "a5", timestampUtc = ts,
                payload = new { deviceId = cliId, signatureBase64 = sig, timestampUtc = ts }
            });
            await ws.SendAsync(Encoding.UTF8.GetBytes(authResp), WebSocketMessageType.Text, true, CancellationToken.None);
            var ok = await RecvAsync();
            Assert(ok.Type == MessageTypes.AuthOk, "Expected auth.ok");

            Assert(vm5.AuthenticatedCount == 1 && vm5.Devices.Single().ConnectionStatus == "Authenticated (Online)",
                "MainViewModel must project Authenticated (Online) immediately after auth.ok");

            // Host -> Client chat.message
            vm5.SelectedDevice = vm5.Devices.Single();
            vm5.OutgoingChatText = "Hello from Desktop";
            vm5.SendChatCommand.Execute(null);
            var clientRecvChat = await RecvAsync();
            Assert(clientRecvChat.Type == MessageTypes.ChatMessage && clientRecvChat.Payload!.Value.Deserialize<ChatMessagePayload>(ProtocolJson.Options)!.Text == "Hello from Desktop",
                "Client must receive host-initiated chat.message");

            // Host -> Client ping -> pong RTT
            vm5.SendPingCommand.Execute(null);
            var clientRecvPing = await RecvAsync();
            Assert(clientRecvPing.Type == MessageTypes.Ping, "Client must receive host-initiated ping");
            var pongJson = JsonSerializer.Serialize(new ProtocolEnvelope(
                1, MessageTypes.Pong, "p-reply", DateTimeOffset.UtcNow, clientRecvPing.Payload, clientRecvPing.Id), ProtocolJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(pongJson), WebSocketMessageType.Text, true, CancellationToken.None);
            await Task.Delay(50);
            Assert(vm5.LastPingStatus.Contains("RTT:", StringComparison.Ordinal), "MainViewModel must update LastPingStatus with RTT");

            // Revoke -> immediate device_revoked + outgoing blocked
            vm5.RevokeDeviceCommand.Execute(vm5.SelectedDevice);
            var revMsg = await RecvAsync();
            Assert(revMsg.Type == MessageTypes.Error && revMsg.Payload!.Value.Deserialize<ErrorPayload>(ProtocolJson.Options)!.Code == ProtocolErrorCodes.DeviceRevoked,
                "Revoked client must receive device_revoked");
            Assert(vm5.Devices.Single().ConnectionStatus == "Revoked", "MainViewModel must immediately show Revoked");
            Assert(ctrl5.SendChatMessage(cliId, "After revoke").ErrorCode == ProtocolErrorCodes.DeviceRevoked,
                "Outgoing chat after revocation must be rejected with device_revoked");
        }
        finally
        {
            await app5.StopAsync();
            await app5.DisposeAsync();
        }
    }
    Pass("Live bidirectional messaging, desktop ping RTT, and revocation authorization in MainViewModel");

    Console.WriteLine($"ALL {passed} NEXUS.DESKTOP TESTS PASSED.");
    return 0;
}
finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch { }
}

sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public void Invoke(Action action) => action();
}

sealed class TestHandlerController : INexusHostController
{
    private readonly SecureWebSocketHandler _handler;
    private readonly TrustedDeviceStore _store;

    public TestHandlerController(SecureWebSocketHandler handler, TrustedDeviceStore store)
    {
        _handler = handler;
        _store = store;
        _handler.SessionsChanged += () => DevicesChanged?.Invoke();
        _handler.ChatMessageReceived += (d, s, t) => ChatMessageReceived?.Invoke(d, s, t);
        _handler.PongReceived += (d, r) => PongReceived?.Invoke(d, r);
        CurrentStatus = new HostStatusSnapshot(HostLifecycleState.Running, "id", "Desktop", "pin", "dir", 5845, ["https://127.0.0.1:5845"], false, [], null);
    }

    public HostStatusSnapshot CurrentStatus { get; }
#pragma warning disable CS0067
    public event Action<HostStatusSnapshot>? StatusChanged;
    public event Action? DevicesChanged;
    public event Action<PendingApprovalRequest>? PairingApprovalRequested;
    public event Action<PairingLifecycleEvent>? PairingStateChanged;
    public event Action<string, string, string>? ChatMessageReceived;
    public event Action<string, long>? PongReceived;
    public event Action<string>? LogEmitted;
#pragma warning restore CS0067

    public Task<bool> StartAsync(int port = 5443, CancellationToken ct = default) => Task.FromResult(true);
    public Task StopAsync() => Task.CompletedTask;
    public QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = "n/a"; return null; }
    public bool CancelPairing() => false;
    public bool ApprovePairing(string pairingId) => false;
    public bool RejectPairing(string pairingId) => false;
    public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices() => _store.ListDevices();
    public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() => _handler.GetAuthenticatedSessions();
    public bool RevokeDevice(string deviceId)
    {
        var ok = _handler.RevokeDeviceAndDisconnect(deviceId);
        DevicesChanged?.Invoke();
        return ok;
    }
    public SendMessageOutcome SendChatMessage(string deviceId, string text) => _handler.SendChatMessageToDevice(deviceId, text);
    public bool SendPing(string deviceId) => _handler.SendPingToDevice(deviceId);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
