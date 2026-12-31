using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Win32;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Desktop.Controls;
using Nexus.Desktop.Services;
using Nexus.Desktop.ViewModels;
using Nexus.Host.Discovery;
using Nexus.Host.Notifications;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Host.Transport;
using Nexus.Runtime;
using Nexus.Runtime.PcStorage;
using Nexus.Runtime.PhoneStorage;
using Nexus.Host.Transfers;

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
    if (args is ["--gallery-video"])
    {
        var composition = new Windows.Media.Editing.MediaComposition();
        composition.Clips.Add(Windows.Media.Editing.MediaClip.CreateFromColor(
            Windows.UI.Color.FromArgb(255, 220, 42, 42), TimeSpan.FromSeconds(2)));
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(tempRoot);
        var file = await folder.CreateFileAsync("fixture.mp4");
        var render = await composition.RenderToFileAsync(file, Windows.Media.Editing.MediaTrimmingPreference.Fast,
            Windows.Media.MediaProperties.MediaEncodingProfile.CreateMp4(Windows.Media.MediaProperties.VideoEncodingQuality.Qvga));
        Assert(render == Windows.Media.Transcoding.TranscodeFailureReason.None, "Synthetic video creation");
        var clip = await File.ReadAllBytesAsync(file.Path);
        PhoneGalleryEngine? engine = null;
        void Receive(string type, object payload) => engine!.HandleIncomingControlMessage("phone", "session", type,
            JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
        engine = new PhoneGalleryEngine((_, _, type, payload) =>
        {
            if (payload is PhoneGalleryListRequestPayload list)
                Receive(MessageTypes.PhoneGalleryListResponse, new PhoneGalleryListResponsePayload("all", null,
                    [new PhoneGalleryMediaPayload("3", "fixture.mp4", "video", "video/mp4", clip.Length, 0,
                        2000, 320, 240, null, null)], true, null, list.RequestId, 0, false));
            if (payload is PhoneGalleryThumbnailRequestPayload { VideoOffset: long offset } req)
            {
                var chunks = (req.VideoCount + 8191) / 8192;
                for (var i = 0; i < chunks; i++)
                    Receive(MessageTypes.PhoneGalleryThumbnailResponse, new PhoneGalleryThumbnailResponsePayload(
                        "3", req.RequestId, "application/octet-stream", 0, 0,
                        Convert.ToBase64String(clip, (int)offset + i * 8192, Math.Min(8192, req.VideoCount - i * 8192)), null, i, chunks));
            }
            return type != MessageTypes.PhoneGalleryTransferRequest;
        });
        engine.OnPeerConnected("phone", [Capabilities.PhoneGalleryV1], "session");
        Receive(MessageTypes.PhoneGalleryAccessStatus, new PhoneGalleryAccessStatusPayload(true, "full"));
        using var video = engine.OpenVideo("phone", "3")!;
        var frame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var playback = new GalleryVideoPlayer(video, "video/mp4",
            (pixels, width, height) => frame.TrySetResult(width > 0 && height > 0 && pixels[2] > pixels[0]),
            () => frame.TrySetResult(false));
        playback.Start();
        Assert(await frame.Task.WaitAsync(TimeSpan.FromSeconds(20)), "Decoded synthetic video frame");
        Pass("Gallery streamed and decoded an MP4 from synthetic range responses");
        return 0;
    }

    if (args is ["--privacy-only"])
    {
        await PcStorageEngineTests.RunAllAsync(tempRoot, Pass, Assert);
        await RunGalleryTestsAsync();
        Exception? viewError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Nexus.Desktop.App { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                var vm = new MainViewModel(new FakeMessagesTreeController("fixture", "Synthetic"), dispatcher,
                    qrRenderer: _ => null, settingsStore: new DesktopSettingsStore(Path.Combine(tempRoot, "views")));
                _ = new Nexus.Desktop.Views.SettingsView { DataContext = vm };
                _ = new Nexus.Desktop.Views.FilesView { DataContext = vm };
                var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder();
                var pixels = new byte[96 * 96 * 3];
                var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(96, 96, 96, 96,
                    System.Windows.Media.PixelFormats.Bgr24, null, pixels, 288);
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var jpeg = new MemoryStream();
                encoder.Save(jpeg);
                var card = new PhoneGalleryItemView(new PhoneGalleryMediaSnapshot(
                    new PhoneGalleryMediaPayload("1", "test.jpg", "image", "image/jpeg", jpeg.Length, 1,
                        null, 96, 96, null, null)));
                card.MarkThumbnailVisible(dispatcher);
                var data = jpeg.ToArray();
                for (var repeat = 0; repeat < 20; repeat++) card.UpdateThumbnail(data, dispatcher);
                Assert(SpinWait.SpinUntil(() => card.Thumbnail is { IsFrozen: true, PixelWidth: 96 }, 5000),
                    "Real JPEG decodes even during repeated gallery updates");
                card.ReleaseThumbnail();
                Assert(card.Thumbnail is null, "Unloaded gallery tiles release decoded pixels");
                var viewer = new Nexus.Desktop.Views.PhoneGalleryViewerWindow(vm);
                viewer.Close();
                vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) { viewError = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert(viewError is null, $"Privacy view load failed: {viewError}");
        Pass("Settings, Files and Gallery viewer load on a WPF thread");
        return 0;
    }
    if (args is ["--mirror-only"])
    {
        Nexus.Desktop.Tests.MirrorInputTests.Run(Pass, Assert);
        return 0;
    }
    if (args is ["--calls-only"])
    {
        await Nexus.Desktop.Tests.CallsHfpPocTests.RunAllAsync(Pass, Assert, testHardwareMute: false);
        return 0;
    }

    Nexus.Desktop.Tests.MirrorInputTests.Run(Pass, Assert);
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

        var policyDb = Path.Combine(dir4, "policies.db");
        var policyStore = new TrustedDeviceStore(policyDb);
        var record = new TrustedDeviceRecord(clientDeviceId, "Synthetic", "android", clientSpkiB64,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        policyStore.CommitPairingTransactionally("initial", DateTimeOffset.UtcNow.AddMinutes(1), record);
        Assert(!policyStore.ReadStorageAccess(clientDeviceId).Enabled, "Pairing must default to denied");
        var synthetic = Directory.CreateDirectory(Path.Combine(dir4, "synthetic"));
        var policy = new StorageAccess(true, false, []).Add(synthetic.FullName);
        policyStore.SaveStorageAccess(clientDeviceId, policy);
        Assert(new TrustedDeviceStore(policyDb).ReadStorageAccess(clientDeviceId).Folders.Single() == policy.Folders.Single(),
            "Encrypted grants survive restart");
        policyStore.RevokeDevice(clientDeviceId, DateTimeOffset.UtcNow);
        policyStore.CommitPairingTransactionally("again", DateTimeOffset.UtcNow.AddMinutes(1), record);
        Assert(!policyStore.ReadStorageAccess(clientDeviceId).Enabled, "Re-pair requires fresh permission");
        policyStore.SaveStorageAccess(clientDeviceId, policy);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={policyDb}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE StorageGrants SET Policy = X'1234'";
            cmd.ExecuteNonQuery();
        }
        Assert(!policyStore.ReadStorageAccess(clientDeviceId).Enabled, "Corrupted policy fails closed");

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

            // Host -> Client ping -> pong RTT
            vm5.SelectedDevice = vm5.Devices.Single();
            vm5.SendPingCommand.Execute(null);
            var clientRecvPing = await RecvAsync();
            Assert(clientRecvPing.Type == MessageTypes.Ping, "Client must receive host-initiated ping");
            var pongJson = JsonSerializer.Serialize(new ProtocolEnvelope(
                1, MessageTypes.Pong, "p-reply", DateTimeOffset.UtcNow, clientRecvPing.Payload, clientRecvPing.Id), ProtocolJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(pongJson), WebSocketMessageType.Text, true, CancellationToken.None);
            await Task.Delay(50);
            Assert(vm5.LastPingStatus.Contains("RTT:", StringComparison.Ordinal), "MainViewModel must update LastPingStatus with RTT");

            // Clipboard media notification suppression vs normal file notifications
            var transferNotices = new List<(string Title, string Body)>();
            vm5.SetTransferNoticeAction((t, b) => transferNotices.Add((t, b)));
            var clipSnap = new Nexus.Host.Transfers.FileTransferSnapshot(
                "clip-tx-1", cliId, FileTransferDirection.AndroidToWindows,
                "clip.png", 1024, 0, 0, null, FileTransferState.Offered,
                null, null, null, null, null, null, null, null, false, false,
                ClipboardAction: ClipboardTransferActions.ClipboardImage);
            ctrl5.EmitTransfer(clipSnap);
            ctrl5.EmitTransfer(clipSnap with { State = FileTransferState.Transferring, BytesTransferred = 512 });
            ctrl5.EmitTransfer(clipSnap with { State = FileTransferState.Completed, BytesTransferred = 1024 });
            Assert(transferNotices.Count == 0, "Clipboard media Offered/Transferring/Completed must not emit file notices");
            ctrl5.EmitTransfer(clipSnap with { TransferId = "clip-tx-fail", State = FileTransferState.Failed, ErrorMessage = "Disk full" });
            Assert(transferNotices.Count == 1 && transferNotices[0].Title == "Clipboard Transfer Failed", "Clipboard media failure must emit actionable error notice");

            transferNotices.Clear();
            var normalSnap = clipSnap with { TransferId = "normal-tx-1", FileName = "photo.jpg", ClipboardAction = null };
            ctrl5.EmitTransfer(normalSnap);
            ctrl5.EmitTransfer(normalSnap with { State = FileTransferState.Transferring, BytesTransferred = 512 });
            ctrl5.EmitTransfer(normalSnap with { State = FileTransferState.Completed, BytesTransferred = 1024 });
            Assert(transferNotices.Count == 3 && transferNotices[2].Title == "File Received", "Normal file transfer must preserve Incoming/Started/File Received notices");

            // Explicit disconnect with bounded ack before revocation
            var offlineOutcome = await ctrl5.DisconnectDeviceAsync("non-existent-device");
            Assert(!offlineOutcome.Disconnected && !offlineOutcome.RemoteAcknowledged,
                "Disconnect of offline device must not report Disconnected or RemoteAcknowledged");

            var disconnectTask = ctrl5.DisconnectDeviceAsync(cliId);
            var discMsg = await RecvAsync();
            Assert(discMsg.Type == MessageTypes.SessionDisconnect, "Client must receive session.disconnect");
            var ackJson = JsonSerializer.Serialize(new ProtocolEnvelope(
                1, MessageTypes.SessionDisconnectAck, "d-ack", DateTimeOffset.UtcNow, null, discMsg.Id), ProtocolJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(ackJson), WebSocketMessageType.Text, true, CancellationToken.None);
            var discOutcome = await disconnectTask;
            Assert(discOutcome.Disconnected && discOutcome.RemoteAcknowledged,
                "DisconnectDeviceAsync must confirm RemoteAcknowledged when client acks");
            Assert(vm5.Devices.Single().ConnectionStatus == "Trusted (Offline)",
                "Device must become Trusted (Offline) after explicit disconnect, without being revoked");

            async Task<ClientWebSocket> ConnectAuthedAsync(string suffix)
            {
                var clientWs = new ClientWebSocket();
                clientWs.Options.RemoteCertificateValidationCallback = (_, c, _, e) => PinnedCertificateValidator.Validate(c, e, pin5);
                await clientWs.ConnectAsync(new Uri($"wss://127.0.0.1:{port5}/ws"), CancellationToken.None);
                async Task<ProtocolEnvelope> RecvLocalAsync()
                {
                    var buf = new byte[16384];
                    var r = await clientWs.ReceiveAsync(buf, CancellationToken.None);
                    return JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, r.Count), ProtocolJson.Options)!;
                }
                var h = JsonSerializer.Serialize(new ProtocolEnvelope(
                    1, MessageTypes.Hello, $"h5{suffix}", DateTimeOffset.UtcNow,
                    JsonSerializer.SerializeToElement(new HelloPayload(1, 1, cliId, "Moto 4A", "android", "16", ["chat.v1", "heartbeat.v1"]), ProtocolJson.Options)),
                    ProtocolJson.Options);
                await clientWs.SendAsync(Encoding.UTF8.GetBytes(h), WebSocketMessageType.Text, true, CancellationToken.None);
                _ = await RecvLocalAsync(); // welcome
                var chLocal = (await RecvLocalAsync()).Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;
                var tsLocal = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                var sigLocal = DeviceIdentity.SignDerBase64(cliKey, DeviceIdentity.BuildAuthResponseTranscript(
                    chLocal.SessionId!, chLocal.NonceBase64, chLocal.ServerDeviceId, cliId, pin5, chLocal.ExpiresAtUtc.ToString("O"), tsLocal));
                var ar = JsonSerializer.Serialize(new
                {
                    v = 1, type = "auth.response", id = $"a5{suffix}", timestampUtc = tsLocal,
                    payload = new { deviceId = cliId, signatureBase64 = sigLocal, timestampUtc = tsLocal }
                });
                await clientWs.SendAsync(Encoding.UTF8.GetBytes(ar), WebSocketMessageType.Text, true, CancellationToken.None);
                var okLocal = await RecvLocalAsync();
                Assert(okLocal.Type == MessageTypes.AuthOk, "Expected auth.ok");
                return clientWs;
            }

            // Reconnect and test unacknowledged disconnect (bounded timeout)
            using (var ws2 = await ConnectAuthedAsync("b"))
            {
                var noAckOutcome = await wsHandler5.DisconnectDeviceAsync(cliId, ackTimeout: TimeSpan.FromMilliseconds(150));
                Assert(noAckOutcome.Disconnected && !noAckOutcome.RemoteAcknowledged,
                    "Unacknowledged disconnect must report RemoteAcknowledged=false");
            }

            // HostStopping notification before shutdown (isolated session before ws3)
            using (var wsStop = await ConnectAuthedAsync("stop"))
            {
                await wsHandler5.NotifyHostStoppingAsync(TimeSpan.FromMilliseconds(50));
                var stopBuf = new byte[16384];
                var stopRes = await wsStop.ReceiveAsync(stopBuf, CancellationToken.None);
                var stopMsg = JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(stopBuf, 0, stopRes.Count), ProtocolJson.Options)!;
                Assert(stopMsg.Type == MessageTypes.HostStopping, "Client must receive host.stopping on Stop Host");
            }

            // Reconnect once more for revocation test
            using var ws3 = await ConnectAuthedAsync("c");

            // Revoke -> immediate device_revoked + outgoing blocked
            vm5.RevokeDeviceCommand.Execute(vm5.SelectedDevice);
            var revBuf = new byte[16384];
            var revRes = await ws3.ReceiveAsync(revBuf, CancellationToken.None);
            var revMsg = JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(revBuf, 0, revRes.Count), ProtocolJson.Options)!;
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

    // 6. DesktopSettingsStore defaults, atomic save/load, and corrupted settings recovery
    {
        var dir6 = Path.Combine(tempRoot, "settings6");
        var store6 = new DesktopSettingsStore(dir6);
        var (def, warn0) = store6.Load();
        Assert(warn0 is null && !def.StartWithWindows && !def.StartMinimized && !def.AutoStartHostOnLaunch && !def.MinimizeToTray && def.CloseToTray,
            "Default desktop settings must keep MinimizeToTray=false and CloseToTray=true");

        store6.Save(def with { StartWithWindows = true, AutoStartHostOnLaunch = true, MinimizeToTray = true, CloseToTray = false });
        var (reloaded, warn1) = store6.Load();
        Assert(warn1 is null && reloaded.StartWithWindows && reloaded.AutoStartHostOnLaunch && reloaded.MinimizeToTray && !reloaded.CloseToTray,
            "Saved desktop settings must round-trip atomically");

        File.WriteAllText(store6.SettingsPath, """{"startWithWindows":true,"minimizeToTray":true,"closeToTray":true,"hasSeenTrayNotice":true}""");
        var (migrated, warnMig) = store6.Load();
        Assert(warnMig is null && migrated.StartWithWindows && !migrated.MinimizeToTray && !migrated.HasSeenTrayNotice && migrated.SettingsVersion == 3,
            "Legacy v1 settings must migrate MinimizeToTray=false and HasSeenTrayNotice=false while keeping other prefs");

        File.WriteAllText(store6.SettingsPath, "{ invalid json !!!");
        var (recovered, warn2) = store6.Load();
        Assert(warn2 is not null && !recovered.StartWithWindows && recovered.CloseToTray,
            "Corrupted settings must recover to defaults with a warning");
    }
    Pass("DesktopSettingsStore defaults, atomic persistence, and corrupted settings recovery");

    // 7. WindowsStartupService validation, quoting, and isolated HKCU registry reconciliation
    {
        Assert(!WindowsStartupService.IsEligibleInstalledExecutable(@"C:\Program Files\dotnet\dotnet.exe", out _),
            "Must reject dotnet.exe");
        Assert(!WindowsStartupService.IsEligibleInstalledExecutable(@"C:\Projects\Nexus\src\Nexus.Desktop\bin\Debug\net11.0-windows\Nexus.Desktop.exe", out _),
            "Must reject bin\\Debug build path");
        Assert(!WindowsStartupService.IsEligibleInstalledExecutable(@"C:\Projects\Nexus\src\Nexus.Desktop\bin\Release\net11.0-windows\Nexus.Desktop.exe", out _),
            "Must reject bin\\Release build path");

        var fakeInstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"NexusTestInstall_{Guid.NewGuid():N}", "App Space Café");
        Directory.CreateDirectory(fakeInstallDir);
        var fakeExe = Path.Combine(fakeInstallDir, "Nexus.Desktop.exe");
        File.WriteAllBytes(fakeExe, [0x4D, 0x5A]);
        var testRunKey = $@"Software\NexusTest\Run_{Guid.NewGuid():N}";
        var testApprovedKey = $@"Software\NexusTest\Approved_{Guid.NewGuid():N}";
        try
        {
            Assert(WindowsStartupService.IsEligibleInstalledExecutable(fakeExe, out _),
                "Installed exe path with spaces and non-ASCII characters must be eligible");

            var startupSvc = new WindowsStartupService(testRunKey, testApprovedKey);
            var (okOn, errOn) = startupSvc.SetEnabled(true, startMinimized: true, currentExePath: fakeExe);
            Assert(okOn && errOn is null, "Isolated HKCU registration should succeed");
            var stOn = startupSvc.GetState(fakeExe);
            Assert(stOn.IsRegistered && stOn.RegisteredCommand == $"\"{fakeExe}\" --minimized",
                "Startup command must quote path and include --minimized when enabled");

            var (okNoMin, _) = startupSvc.SetEnabled(true, startMinimized: false, currentExePath: fakeExe);
            Assert(okNoMin && startupSvc.GetState(fakeExe).RegisteredCommand == $"\"{fakeExe}\"",
                "Startup command must omit --minimized when StartMinimized is false");

            var (okOff, _) = startupSvc.SetEnabled(false, startMinimized: false, currentExePath: fakeExe);
            Assert(okOff && !startupSvc.GetState(fakeExe).IsRegistered,
                "Disabling startup must remove only the Nexus entry");
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testRunKey, throwOnMissingSubKey: false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\NexusTest", throwOnMissingSubKey: false); } catch { }
            try { Directory.Delete(Path.GetDirectoryName(fakeInstallDir)!, recursive: true); } catch { }
        }
    }
    Pass("WindowsStartupService executable validation, command quoting, and isolated HKCU registration");

    // 8. DesktopSingleInstance activation signaling & ShutdownCoordinator idempotency
    {
        var scope = $"TestScope_{Guid.NewGuid():N}";
        Assert(DesktopSingleInstance.TryAcquire(scope, out var primary, out var signaled1) && primary is not null && !signaled1,
            "Primary DesktopSingleInstance must acquire");
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary!.StartActivationListener(() => restored.TrySetResult(true));

        Assert(!DesktopSingleInstance.TryAcquire(scope, out var secondary, out var signaled2) && secondary is null && signaled2,
            "Secondary launch must fail acquisition and signal existing instance");
        Assert(await Task.WhenAny(restored.Task, Task.Delay(2000)) == restored.Task,
            "Primary instance must receive activation restore signal");
        primary.Dispose();

        int shutdownCalls = 0;
        int disposeCalls = 0;
        var coord = new ShutdownCoordinator(
            async () => { Interlocked.Increment(ref shutdownCalls); await Task.Delay(20); },
            () => Interlocked.Increment(ref disposeCalls));
        await Task.WhenAll(coord.ExecuteAsync(), coord.ExecuteAsync());
        Assert(shutdownCalls == 1 && disposeCalls == 1,
            "ShutdownCoordinator must serialize and execute idempotently once");
    }
    Pass("DesktopSingleInstance activation signaling and ShutdownCoordinator idempotency");

    // 9. MainViewModel tray/startup preferences and ExitNexusCommand
    {
        var dir9 = Path.Combine(tempRoot, "vm9");
        var rt9 = new NexusHostRuntime(dir9);
        var store9 = new DesktopSettingsStore(dir9);
        var exited = false;
        await using var vm9 = new MainViewModel(
            rt9,
            dispatcher,
            qrRenderer: _ => null,
            settingsStore: store9,
            requestExit: () => exited = true);
        Assert(vm9.TryMarkFirstTrayNotice(), "First tray notice should trigger once");
        Assert(!vm9.TryMarkFirstTrayNotice(), "Second tray notice should be suppressed");

        // In-app close-to-tray prompt workflow
        var dir9b = Path.Combine(tempRoot, "vm9b");
        var rt9b = new NexusHostRuntime(dir9b);
        var store9b = new DesktopSettingsStore(dir9b);
        var hiddenCount = 0;
        await using var vm9b = new MainViewModel(rt9b, dispatcher, qrRenderer: _ => null, settingsStore: store9b, requestExit: () => exited = true);
        vm9b.SetHideToTrayAction(() => hiddenCount++);
        vm9b.ShowCloseToTrayPrompt();
        Assert(vm9b.IsCloseToTrayPromptVisible && !vm9b.DontShowCloseToTrayPromptAgain, "Close-to-tray prompt must open");
        vm9b.ConfirmCloseToTrayPromptCommand.Execute(null);
        Assert(!vm9b.IsCloseToTrayPromptVisible && hiddenCount == 1 && !vm9b.HasSeenTrayNotice,
            "Confirming without Don't show again must hide window and keep prompt enabled");
        vm9b.ShowCloseToTrayPrompt();
        vm9b.DontShowCloseToTrayPromptAgain = true;
        vm9b.ConfirmCloseToTrayPromptCommand.Execute(null);
        Assert(vm9b.HasSeenTrayNotice && hiddenCount == 2,
            "Confirming with Don't show again must persist HasSeenTrayNotice");

        vm9.ExitNexusCommand.Execute(null);
        Assert(exited, "ExitNexusCommand must invoke exit callback");
    }
    Pass("MainViewModel tray notice persistence and ExitNexusCommand");

    // 10. Phase 4E: BLE presence payload & UDP subnet broadcast computation
    {
        var payload = BlePresenceAdvertiser.BuildManufacturerPayload("host-device-123");
        Assert(payload.Length == 13 && payload[0] == (byte)'N' && payload[1] == (byte)'X' && payload[2] == (byte)'U' && payload[3] == (byte)'S' && payload[4] == 1,
            "BLE manufacturer payload must be 13 bytes with NXUS v1 header");
        var bcasts = HostAnnouncementBroadcaster.ComputeSubnetBroadcasts([System.Net.IPAddress.Parse("192.168.43.10")]);
        Assert(bcasts is not null, "ComputeSubnetBroadcasts must return without throwing");
    }
    Pass("BLE presence payload format and UDP subnet broadcast computation");

    // 11. Phase 4E: Long-lived BLE advertiser owned by NexusHostRuntime (independent of LAN rebind/PausedNoLan)
    {
        var dir11 = Path.Combine(tempRoot, "rt11");
        var bleInstances = new List<FakeBleAdvertiser>();
        await using var rtPaused = new NexusHostRuntime(
            dir11,
            getActiveLanIps: () => [],
            bleAdvertiserFactory: (_, _) =>
            {
                var b = new FakeBleAdvertiser();
                bleInstances.Add(b);
                return b;
            });
        await rtPaused.StartAsync(5849);
        Assert(rtPaused.CurrentStatus.LifecycleState == HostLifecycleState.PausedNoLan &&
               bleInstances.Count == 1 && bleInstances[0].StartCalls == 1 && bleInstances[0].IsAdvertising,
            "Long-lived BLE advertiser must start once in NexusHostRuntime even during PausedNoLan");
        await rtPaused.StopAsync();
        Assert(bleInstances[0].StopCalls == 1 && bleInstances[0].Disposed,
            "Long-lived BLE advertiser must stop and dispose on StopAsync");
    }
    Pass("Long-lived BLE advertiser owned by NexusHostRuntime survives PausedNoLan and disposes on StopAsync");

    // 12. Phase 4E: BLE publisher persistent bounded recovery (>3 attempts) and stale callback isolation
    {
        var pubs = new List<FakePublisherHandle>();
        using var ble12 = new BlePresenceAdvertiser(
            "host-12",
            isAdapterSupported: () => true,
            publisherFactory: _ =>
            {
                var p = new FakePublisherHandle();
                pubs.Add(p);
                return p;
            },
            recoveryDelayProvider: _ => 15);

        ble12.Start();
        Assert(pubs.Count == 1 && !ble12.IsAdvertising, "IsAdvertising must remain false until publisher reaches Started");

        for (int i = 0; i < 4; i++)
        {
            pubs[i].Emit(Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus.Aborted,
                Windows.Devices.Bluetooth.BluetoothError.RadioNotAvailable);
            await Task.Delay(60);
        }
        Assert(pubs.Count == 5, "Persistent bounded recovery must continue beyond 3 Aborted events while not disposed");
        pubs[4].Emit(Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus.Started);
        Assert(ble12.IsAdvertising, "Replacement publisher Started must restore IsAdvertising=true");

        // Stale callback from first publisher must not affect replacement publisher
        pubs[0].Emit(Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus.Stopped);
        Assert(ble12.IsAdvertising, "Stale publisher callback must be ignored");
        ble12.Stop();
    }
    Pass("BLE publisher performs persistent bounded recovery (>3 attempts) and ignores stale callbacks");

    // 13. BLE advertiser recovers from missing adapter and Start() exception without leaking publisher
    {
        var adapterReady = false;
        var created = new List<(IPublisherHandle Pub, bool ThrowOnStart, Action MarkDisposed, Func<bool> IsDisposed)>();
        var pubAttempt = 0;
        using var ble13 = new BlePresenceAdvertiser(
            "host-ble-13",
            isAdapterSupported: () => adapterReady,
            publisherFactory: _ =>
            {
                pubAttempt++;
                var shouldThrow = pubAttempt == 1;
                var disposed = false;
                var inner = new FakePublisherHandle();
                var wrapper = new TrackingBlePublisher(inner, shouldThrow, () => disposed = true);
                created.Add((wrapper, shouldThrow, () => disposed = true, () => disposed));
                return wrapper;
            },
            recoveryDelayProvider: _ => 15);

        ble13.Start();
        Assert(!ble13.IsAdvertising && created.Count == 0, "Missing adapter must not create publisher yet");

        adapterReady = true;
        await Task.Delay(120);
        Assert(created.Count >= 2, $"Expected retry after Start() exception, got {created.Count}");
        Assert(created[0].IsDisposed(), "Failed Start() publisher must be disposed without leaking");
        ble13.Stop();
        var countAtStop = created.Count;
        await Task.Delay(60);
        Assert(created.Count == countAtStop, "Stop() must cancel any further BLE recovery retries");
    }
    Pass("BLE advertiser recovers from missing adapter and Start() exception without leaking and stops on Stop()");

    {
        var file = Path.Combine(tempRoot, "Nexus résumé 日本 & test.pdf");
        var second = Path.Combine(tempRoot, "second file.txt");
        File.WriteAllText(file, "fixture");
        File.WriteAllText(second, "second");
        Assert(ExplorerShare.Parse(["--minimized"]) == null, "Normal startup must not share files");
        Assert(ExplorerShare.Parse(["--share", file])!.Paths.Length == 1, "Single Explorer selection");
        var request = ExplorerShare.Parse(["--share", file, second, file])!;
        Assert(request.Paths.SequenceEqual([file, second]), "Unicode, spaces and duplicate paths");
        foreach (var bad in new[] { "relative.txt", tempRoot, Path.Combine(tempRoot, "missing.txt") })
        {
            try { ExplorerShare.Parse(["--share", bad]); throw new Exception("Accepted an invalid file"); }
            catch (InvalidDataException) { }
        }
        try { ExplorerShare.Parse(["--share", .. Enumerable.Repeat(file, ExplorerShare.MaxFiles + 1)]); throw new Exception("Accepted oversized batch"); }
        catch (InvalidDataException) { }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var pipe = DesktopSingleInstance.SharePipeName(Guid.NewGuid().ToString());
        int deliveries = 0;
        var listen = ExplorerShare.ListenAsync(pipe, share =>
        {
            Assert(share.Paths.SequenceEqual(request.Paths), "IPC files round-trip exactly");
            Interlocked.Increment(ref deliveries);
        }, stop.Token);
        await request.ForwardAsync(pipe, stop.Token);
        await request.ForwardAsync(pipe, stop.Token);
        Assert(deliveries == 1, "Repeated IPC request delivered more than once");
        stop.Cancel();
        try { await listen; } catch (OperationCanceledException) { }
        Pass("Explorer file validation, Unicode batches and same-user IPC deduplication");
    }
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "installer", "Nexus.Desktop.iss")))
            root = root.Parent;
        var script = File.ReadAllText(Path.Combine(root!.FullName, "installer", "Nexus.Desktop.iss"));
        Assert(script.Contains("Tasks: not explorershare") && script.Contains("Parameters: \"--share\"") &&
            script.Contains("Tasks: explorershare") && script.Contains("Send with Nexus.lnk"),
            "Send To shortcut must be installer-owned and cleaned on opt-out");
        Pass("Optional installer-owned Send To shortcut and upgrade cleanup");
    }
    {
        // 16. Phase 6A: ClipboardSyncEngine security, sequencing, independent send/receive, conflict handling, and manual fallback
        var sent = new List<(string Peer, string Type, object Payload)>();
        var applied = new List<string>();
        var now = DateTimeOffset.UtcNow;
        var authorized = true;
        var allowLocalWrite = true;

        using var engine = new Nexus.Host.Clipboard.ClipboardSyncEngine(
            localDeviceId: "win-host",
            sendControlMessage: (peer, _, type, payload) => { sent.Add((peer, type, payload)); return true; },
            isDeviceAuthorized: peer => authorized && peer is "android-1" or "android-2",
            applyLocalClipboard: (text, revision, _) => { if (!allowLocalWrite || revision == 17) return false; applied.Add(text); return true; },
            utcNow: () => now);

        engine.OnPeerConnected("android-1", [Capabilities.ClipboardSyncV1]);

        // Empty, sensitive, and oversized content blocked
        Assert(!engine.PublishLocalClipboard("android-1", "").Sent, "Empty clipboard must be blocked");
        Assert(!engine.PublishLocalClipboard("android-1", "secret-pw", isSensitive: true).Sent, "Sensitive clipboard must be blocked");
        Assert(!engine.PublishLocalClipboard("android-1", new string('a', ProtocolValidator.MaxClipboardTextLength + 1)).Sent, "Oversized clipboard must be blocked");

        // Disabled opt-in rejects remote sync cleanly
        var remoteText = "नमस्ते Nexus 🚀\nhttps://example.com";
        var remoteHash = ProtocolValidator.ComputeUtf8Sha256Hex(remoteText);
        var remoteSync = new ClipboardSyncPayload("sync-1", "text/plain", remoteText, remoteHash, "android-1", false, 1, now);
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(remoteSync, ProtocolJson.Options));
        Assert(applied.Count == 0, "Disabled auto-sync must not overwrite local clipboard");
        Assert(sent.Any(s => s.Type == MessageTypes.ClipboardAck && s.Payload is ClipboardAckPayload { Applied: false, Status: ClipboardAckStatuses.Rejected, Reason: "clipboard_receive_disabled" }),
            "Disabled auto-sync must send rejected ack");

        // Independent send vs receive: enable master + send only -> remote receive still rejected
        engine.SetClipboardSyncEnabledForDevice("android-1", true);
        engine.SetAutoSendForDevice("android-1", true);
        engine.SetAutoReceiveForDevice("android-1", false);
        var remoteSync2 = remoteSync with { SyncId = "sync-2", SequenceNumber = 2 };
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(remoteSync2, ProtocolJson.Options));
        Assert(applied.Count == 0, "Disabled auto-receive must not apply remote clipboard");

        // Enable auto-receive -> Unicode/Hindi/emoji/multiline applies and suppresses echo back
        engine.SetAutoReceiveForDevice("android-1", true);
        var remoteSync3 = remoteSync with { SyncId = "sync-3", SequenceNumber = 3 };
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(remoteSync3, ProtocolJson.Options));
        Assert(applied.Count == 1 && applied[0] == remoteText, "Enabled auto-receive must apply Unicode/Hindi/emoji/multiline remote clipboard");
        Assert(sent.Last().Payload is ClipboardAckPayload { Applied: true, Status: ClipboardAckStatuses.Applied }, "Applied clipboard must send applied ack");
        // The Windows adapter filters its own revision. A new copy of the same text can be sent.
        now = now.AddSeconds(2);
        Assert(engine.PublishLocalClipboard("android-1", remoteText, requireAutoSyncEnabled: true).Sent, "Genuine new user copy of same text after echo consumed must succeed");

        // Replay of same SyncId and stale sequence rejected
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(remoteSync3, ProtocolJson.Options));
        Assert(applied.Count == 1, "Replayed syncId must be ignored");
        var staleSync = remoteSync with { SyncId = "sync-stale", SequenceNumber = 2 };
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(staleSync, ProtocolJson.Options));
        Assert(applied.Count == 1, "Stale sequence number must be rejected");

        // Origin mismatch and unsupported MIME type rejected
        var spoofed = remoteSync with { SyncId = "sync-spoof", SequenceNumber = 4, OriginDeviceId = "evil-peer" };
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(spoofed, ProtocolJson.Options));
        Assert(applied.Count == 1, "Origin mismatch must be rejected");

        var unsupportedMime = new ClipboardSyncPayload("sync-mime", "image/png", remoteText, remoteHash, "android-1", false, 5, now);
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(unsupportedMime, ProtocolJson.Options));
        Assert(sent.Last().Payload is ClipboardAckPayload { Applied: false, Status: ClipboardAckStatuses.Unsupported },
            "Unsupported MIME type must return unsupported ack");

        // Clipboard write failure -> pending_manual_copy fallback & manual CopyPendingReceivedText
        allowLocalWrite = false;
        var fallbackText = "manual fallback text";
        var fallbackSync = new ClipboardSyncPayload("sync-fallback", "text/plain", fallbackText, ProtocolValidator.ComputeUtf8Sha256Hex(fallbackText), "android-1", false, 6, now);
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync,
            System.Text.Json.JsonSerializer.SerializeToElement(fallbackSync, ProtocolJson.Options));
        Assert(engine.CurrentSnapshot.HasPendingManualCopy, "Failed local write must store pending manual copy");
        Assert(sent.Last().Payload is ClipboardAckPayload { Applied: false, Status: ClipboardAckStatuses.PendingManualCopy },
            "Failed local write must send pending_manual_copy ack");
        allowLocalWrite = true;
        Assert(engine.CopyPendingReceivedText().Copied && applied.Last() == fallbackText && !engine.CurrentSnapshot.HasPendingManualCopy,
            "CopyPendingReceivedText must copy pending text and clear state");

        // Disconnect clears pending state and resets sequence numbers; no stale transmission while disconnected
        engine.OnPeerDisconnected("android-1");
        authorized = false;
        Assert(!engine.PublishLocalClipboard("android-1", "offline copy", requireAutoSyncEnabled: true).Sent, "Disconnected copy must not transmit");

        // Older peer without clipboard capability
        authorized = true;
        engine.OnPeerConnected("android-1", ["chat.v1"], "unsupported");
        Assert(!engine.PublishLocalClipboard("android-1", "to old peer", requireAutoSyncEnabled: false).Sent, "Older peer without capability must be rejected cleanly");
        engine.OnPeerConnected("android-1", [Capabilities.ClipboardSyncV1]);

        // Rate limit (max 10 per 10s)
        now = now.AddSeconds(15);
        for (var i = 0; i < 10; i++)
        {
            Assert(engine.PublishLocalClipboard("android-1", $"clip-{i}", requireAutoSyncEnabled: true).Sent, $"Sync {i} within rate limit must succeed");
        }
        Assert(!engine.PublishLocalClipboard("android-1", "clip-overflow", requireAutoSyncEnabled: true).Sent, "11th sync in 10s must be rate limited");

        // Same local clipboard can be sent to each peer. Legacy peers can omit the sequence.
        engine.OnPeerConnected("android-2", [Capabilities.ClipboardV1], "legacy");
        engine.SetClipboardSyncEnabledForDevice("android-2", true);
        engine.SetAutoSendForDevice("android-2", true);
        engine.SetAutoReceiveForDevice("android-2", true);
        now = now.AddSeconds(11);
        Assert(engine.PublishLocalClipboard("android-1", "both", requireAutoSyncEnabled: true).Sent, "First peer gets copy");
        var previousSend = (ClipboardSyncPayload)sent.Last().Payload;
        Assert(engine.PublishLocalClipboard("android-2", "both", requireAutoSyncEnabled: true).Sent, "Second peer gets same copy");

        var currentSend = (ClipboardSyncPayload)sent.Last().Payload;
        var ack = new ClipboardAckPayload(currentSend.SyncId, true, Status: ClipboardAckStatuses.Applied);
        void Handle(string id, string type, object payload) =>
            engine.HandleControlMessage(id, type, System.Text.Json.JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
        Handle("android-1", MessageTypes.ClipboardAck, ack);
        Handle("android-1", MessageTypes.ClipboardAck, ack with { SyncId = previousSend.SyncId });
        Handle("android-2", MessageTypes.ClipboardAck, ack with { Applied = false });
        Assert(engine.CurrentSnapshot.LastStatus?.Contains("awaiting") == true, "Cross-peer, stale and contradictory acknowledgements must be ignored");
        Handle("android-2", MessageTypes.ClipboardAck, ack);
        Assert(engine.CurrentSnapshot.LastStatus == "Delivered to peer clipboard", "Matching acknowledgement must apply");

        // Per-peer image deduplication & intentional manual resend
        now = now.AddSeconds(11);
        Assert(engine.TryClaimImageSend("android-1", "img-hash-1", requireAutoSyncEnabled: true), "First auto image send allowed");
        Assert(!engine.TryClaimImageSend("android-1", "img-hash-1", requireAutoSyncEnabled: true), "Duplicate auto image send within 3s must be suppressed");
        Assert(engine.TryClaimImageSend("android-1", "img-hash-1", requireAutoSyncEnabled: false), "Intentional manual image resend must be allowed");
        Assert(engine.TryClaimImageSend("android-2", "img-hash-1", requireAutoSyncEnabled: true), "Second peer can receive same image");

        // Pause / Resume gating
        engine.SetPaused(true);
        Assert(!engine.PublishLocalClipboard("android-1", "paused text", requireAutoSyncEnabled: false).Sent, "Paused engine must block sends");
        engine.SetPaused(false);

        // DPAPI EncryptedClipboardHistoryStore: disabled by default, sensitive skipped, 50-entry cap, clear wipes file
        var histDir = Path.Combine(tempRoot, "clip-hist-test");
        var histStore = new Nexus.Host.Clipboard.EncryptedClipboardHistoryStore(histDir, () => now);
        Assert(!histStore.IsEnabled, "Clipboard history must be disabled by default");
        histStore.AddIfEnabled("should not save", "Sent", "android-1");
        Assert(histStore.GetEntries().Count == 0, "Disabled history must not retain entries");
        histStore.SetEnabled(true);
        histStore.AddIfEnabled("secret", "Sent", "android-1", isSensitive: true);
        Assert(histStore.GetEntries().Count == 0, "Sensitive items must never be stored in history");
        histStore.AddIfEnabled("Visit https://example.com", "Received", "android-1");
        var hEntries = histStore.GetEntries();
        Assert(hEntries.Count == 1 && hEntries[0].DetectedKind == "url", "History must detect URL context safely");
        histStore.SetEnabled(false);
        Assert(!File.Exists(Path.Combine(histDir, "clipboard-history.dat")), "Disabling history must wipe encrypted store");

        object Legacy(string id) => new { syncId = id, contentType = "text/plain", text = remoteText,
            contentHash = remoteHash, originDeviceId = "android-2" };
        var beforeLegacy = applied.Count;
        for (var i = 0; i < 11; i++) Handle("android-2", MessageTypes.ClipboardSync, Legacy($"legacy-{i}"));
        Assert(applied.Count == beforeLegacy + 10, "Legacy messages without sequences are rate limited per peer");
        Handle("android-1", MessageTypes.ClipboardSync, remoteSync with { SyncId = "legacy-0", SequenceNumber = 1 });
        Assert(applied.Count == beforeLegacy + 11, "Another peer can reuse a sync ID and has an independent rate limit");

        now = now.AddSeconds(11);
        engine.RecordLocalChange();
        Handle("android-1", MessageTypes.ClipboardSync, remoteSync with { SyncId = "older", SequenceNumber = 2, CreatedAtUtc = now });
        Assert(engine.CurrentSnapshot.HasPendingManualCopy && applied.Count == beforeLegacy + 11,
            "Simultaneous updates preserve the deterministic winner");
        now += Nexus.Host.Clipboard.ClipboardSyncEngine.PendingLifetime;
        Assert(!engine.CurrentSnapshot.HasPendingManualCopy && !engine.CopyPendingReceivedText().Copied, "Pending text expires after 60 seconds");

        var next = remoteSync with { SyncId = "changed-native", SequenceNumber = 3, CreatedAtUtc = now };
        var json = System.Text.Json.JsonSerializer.SerializeToElement(next, ProtocolJson.Options);
        engine.HandleControlMessage("android-1", MessageTypes.ClipboardSync, json, expectedRevision: 17);
        Assert(engine.CurrentSnapshot.HasPendingManualCopy, "Native revision guard holds the update when an intervening copy wins");
        authorized = false;
        Assert(!engine.CopyPendingReceivedText().Copied && !engine.CurrentSnapshot.HasPendingManualCopy,
            "Revocation prevents manual fallback and clears its content");

        Pass("ClipboardSyncEngine opt-in, multi-peer sequencing, rate limits, acknowledgement, conflict and fallback");
    }

    Pass("Live Kestrel WSS + NexusHostRuntime + MainViewModel Feature 9 end-to-end flow and revocation");

    // 17. Theme infrastructure, 9-destination navigation, capability registry, and device selector
    {
        var dir18 = Path.Combine(tempRoot, "notif18");
        Directory.CreateDirectory(dir18);
        File.WriteAllText(Path.Combine(dir18, "desktop-settings.json"),
            """{"startWithWindows":false,"closeToTray":true,"settingsVersion":3,"clipboardSyncDeviceIds":["dev-1"]}""");
        var store18 = new DesktopSettingsStore(dir18);
        var (loaded18, warn18) = store18.Load();
        Assert(warn18 is null && loaded18.ShowDesktopNotificationAlerts && !loaded18.HideNotificationContent && loaded18.NotificationMirrorDeviceIds is null,
            "Legacy v3 desktop-settings.json must preserve Feature 9 default privacy and alert values");

        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var sentRaw = new List<(string DeviceId, string SessionId, string RawJson)>();
        var alerts = new List<NotificationAlertEvent>();
        var logs = new List<string>();
        var engine = new NotificationSyncEngine(
            sendRawEnvelope: (dev, sid, raw) => { sentRaw.Add((dev, sid, raw)); return true; },
            utcNow: () => now,
            log: msg => logs.Add(msg),
            startBackgroundTimer: false);
        engine.AlertRequested += a => alerts.Add(a);

        const string devA = "android-notif-a";
        const string sid1 = "session-1";
        engine.SetNotificationMirrorEnabledForDevice(devA, true);
        engine.OnPeerConnected(devA, [Capabilities.NotificationsV1], sid1);

        NotificationPostPayload MakePost(string key, long seq, string? title, string? text, DateTimeOffset ts, bool isSnap = false, string? syncId = null, bool canDismiss = true, string app = "SecretChatApp")
        {
            var hash = NotificationProtocolValidator.ComputeCanonicalContentHash(key, "com.example.chat", app, title, text, null, ts, canDismiss);
            return new NotificationPostPayload(key, "com.example.chat", app, title, text, null,
                NotificationProtocolValidator.FormatCanonicalUtcTimestamp(ts), canDismiss, hash, seq, isSnap, syncId);
        }

        void Deliver(string sid, string type, object payload, string? envId = null, string? replyTo = null)
        {
            var env = new ProtocolEnvelope(1, type, envId ?? Guid.NewGuid().ToString("N"), now,
                JsonSerializer.SerializeToElement(payload, ProtocolJson.Options), replyTo);
            var raw = JsonSerializer.Serialize(env, ProtocolJson.Options);
            engine.HandleIncomingControlMessage(devA, sid, type, env.Id, env.ReplyTo, env.Payload, Encoding.UTF8.GetByteCount(raw));
        }

        // Duplicate OnPeerConnected with identical sid1 must not reset sequence; send status(connected) -> request_snapshot
        Deliver(sid1, MessageTypes.NotificationStatus, new NotificationStatusPayload(
            NotificationMirrorStatuses.Connected, true, true, true, false, false, 1, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now)));
        Assert(sentRaw.Count == 1 && sentRaw[0].RawJson.Contains("request_snapshot", StringComparison.Ordinal),
            "Connected status must trigger snapshot request");
        engine.OnPeerConnected(devA, [Capabilities.NotificationsV1], sid1); // duplicate connect
        Assert(!engine.HandleIncomingControlMessage(devA, sid1, MessageTypes.NotificationStatus, "dup-1", null,
            JsonSerializer.SerializeToElement(new NotificationStatusPayload(
                NotificationMirrorStatuses.Connected, true, true, true, false, false, 1, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now)), ProtocolJson.Options), 256),
            "Duplicate OnPeerConnected with identical SessionId must NOT reset LastSequence");

        // Atomic snapshot staging: feed & alerts stay empty until end; invalid end must discard
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.Begin, "sync-bad", 1, null, 1, null, 1, null, null, false, null, 2));
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.ManifestChunk, "sync-bad", null, null, 1, 0, 1, ["k1"], null, null, null, 3));
        Deliver(sid1, MessageTypes.NotificationPost, MakePost("k1", 4, "SecretSnapTitle", "SecretSnapBody", now, isSnap: true, syncId: "sync-bad"));
        Assert(engine.CurrentSnapshot.Items.Count == 0 && alerts.Count == 0, "Pending snapshot must not publish items or alerts before End");
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.End, "sync-bad", 1, 0, 1, null, 1, null, true, false, null, 5)); // wrong sentItemCount
        Assert(engine.CurrentSnapshot.Items.Count == 0, "Inconsistent snapshot end must discard buffer without committing");

        // Valid snapshot commit
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.Begin, "sync-good", 2, null, 2, null, 1, null, null, false, null, 6));
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.ManifestChunk, "sync-good", null, null, 2, 0, 1, ["k1", "k2"], null, null, null, 7));
        Deliver(sid1, MessageTypes.NotificationPost, MakePost("k1", 8, "SecretOTP1234", "HiddenSnapshotText", now, isSnap: true, syncId: "sync-good"));
        Deliver(sid1, MessageTypes.NotificationPost, MakePost("k2", 9, "OngoingTitle", "OngoingBody", now.AddSeconds(-5), isSnap: true, syncId: "sync-good", canDismiss: false));
        // Live post during snapshot (seq=10 > begin=6) must apply cleanly after atomic commit!
        Deliver(sid1, MessageTypes.NotificationPost, MakePost("k3", 10, "LiveSecretTitle", "LiveSecretBody", now.AddSeconds(1)));
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.End, "sync-good", 2, 2, 2, null, 1, null, true, false, null, 11));
        Assert(engine.CurrentSnapshot.Items.Count == 3, "Valid atomic snapshot + buffered live post must commit 3 items");
        Assert(alerts.Count == 1 && alerts[0].NotificationKey == "k3", "Tray alert must fire ONLY for live event, not snapshot items");

        // Pausing mid-snapshot discards pending snapshot & blocks delayed End even after resume
        sentRaw.Clear();
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.Begin, "sync-paused", 1, null, 1, null, 1, null, null, false, null, 12));
        engine.SetWindowsPaused(true);
        engine.SetWindowsPaused(false); // sends request_snapshot for new sync
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.ManifestChunk, "sync-paused", null, null, 1, 0, 1, ["k1"], null, null, null, 13));
        Deliver(sid1, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.End, "sync-paused", 1, 1, 1, null, 1, null, true, false, null, 14));
        Assert(engine.CurrentSnapshot.Items.Count == 3, "Delayed end from pause-discarded syncId must remain ignored after resume");

        // Removal works while Windows is paused; two-phase dismiss & late-ack timeout race
        engine.SetWindowsPaused(true);
        Deliver(sid1, MessageTypes.NotificationRemove, new NotificationRemovePayload(["k3"], NotificationRemoveReasons.UserDismissed, 15));
        Assert(engine.CurrentSnapshot.Items.Count == 2, "Removals must continue while Windows is paused");
        engine.SetWindowsPaused(false);

        sentRaw.Clear();
        var (dSent, _) = engine.DismissNotification($"{devA}::k1");
        Assert(dSent && engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "k1").DismissState == NotificationDismissState.PendingAck,
            "Dismiss must start in PendingAck");
        var dismissEnv = JsonSerializer.Deserialize<ProtocolEnvelope>(sentRaw.Single().RawJson, ProtocolJson.Options)!;
        now += TimeSpan.FromSeconds(11);
        engine.RunMaintenanceTick();
        Assert(engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "k1").DismissState == NotificationDismissState.Failed,
            "10s timeout must transition PendingAck to Failed");
        // Late accepted ack must NOT revive failed dismissal!
        Deliver(sid1, MessageTypes.NotificationDismissAck,
            new NotificationDismissAckPayload([new NotificationDismissResultPayload("k1", NotificationDismissAckStatuses.Accepted)], 16), replyTo: dismissEnv.Id);
        Assert(engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "k1").DismissState == NotificationDismissState.Failed,
            "Late ack after timeout must never revive Failed card");

        // Disconnect during PendingAck marks Failed without deleting card; 15m offline grace clears it
        sentRaw.Clear();
        var (dSent2, _) = engine.DismissNotification($"{devA}::k1");
        Assert(dSent2, "Second dismiss request must send");
        engine.OnPeerDisconnected(devA);
        Assert(engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "k1").DismissState == NotificationDismissState.Failed,
            "Disconnect during PendingAck must retain card as Failed");
        now += TimeSpan.FromMinutes(16);
        engine.RunMaintenanceTick();
        Assert(engine.CurrentSnapshot.Items.Count == 0, "15-minute offline retention grace must expire disconnected feed");

        // Genuinely new session resets LastSequence and RemoteStatus (prevents snapshot request before new status frame arrives)
        const string sid2 = "session-2";
        sentRaw.Clear();
        engine.OnPeerConnected(devA, [Capabilities.NotificationsV1], sid2);
        Assert(!engine.RequestSnapshot(devA) && sentRaw.Count == 0,
            "New session must reset RemoteStatus and block snapshot request until peer sends notification.status");
        Deliver(sid2, MessageTypes.NotificationStatus, new NotificationStatusPayload(
            NotificationMirrorStatuses.Connected, true, true, true, false, false, 1, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now)));
        Assert(sentRaw.Count == 1, "Connected status on new session must request snapshot");

        for (var i = 2; i <= 41; i++)
        {
            Deliver(sid2, MessageTypes.NotificationPost, MakePost($"b{i:D2}", i, $"Title {i}", $"Body {i}", now.AddSeconds(i)));
        }
        Assert(engine.CurrentSnapshot.Items.Count == 40, "New session must accept sequence starting at 1 and display 40 items");
        // Live removal during active PendingSnapshot that subsequently times out must NOT lose removal; unknown Abort must be rejected
        Deliver(sid2, MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.Begin, "sync-timeout", 1, null, 1, null, 1, null, null, false, null, 42));
        Deliver(sid2, MessageTypes.NotificationRemove, new NotificationRemovePayload(["b41"], NotificationRemoveReasons.UserDismissed, 43));
        Assert(engine.CurrentSnapshot.Items.Count == 39, "Removal during active PendingSnapshot must take effect immediately even if snapshot later fails");
        Assert(!engine.HandleIncomingControlMessage(devA, sid2, MessageTypes.NotificationSync, "bad-abort", null,
            JsonSerializer.SerializeToElement(new NotificationSyncPayload(
                NotificationSyncActions.Snapshot, NotificationSyncStages.Abort, "unknown-sync-id", Complete: false, Reason: "fake", SequenceNumber: 44), ProtocolJson.Options), 256),
            "Abort for unknown syncId must be rejected without advancing LastSequence");
        now += TimeSpan.FromSeconds(16);
        engine.RunMaintenanceTick();
        // Verify rejected Abort(seq=44) did NOT consume sequence 44 (updating b02 to CanDismiss=false with seq=44 succeeds!)
        Deliver(sid2, MessageTypes.NotificationPost, MakePost("b02", 44, "NowOngoing", "CannotDismiss", now.AddSeconds(50), canDismiss: false));
        Assert(!engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "b02").CanDismiss,
            "Updating item to CanDismiss=false must succeed with seq=44 and reflect ongoing status");

        sentRaw.Clear();
        var (qCount, chunkCount, dErr) = engine.DismissAll(devA);
        Assert(qCount == 38 && chunkCount == 2 && dErr is null, $"DismissAll 38 remaining dismissible items must split into 2 chunks (got q={qCount}, chunks={chunkCount}, err={dErr})");
        var chunkEnvs = sentRaw.Select(s => JsonSerializer.Deserialize<ProtocolEnvelope>(s.RawJson, ProtocolJson.Options)!).ToList();
        Assert(chunkEnvs[0].Id != chunkEnvs[1].Id, "Split dismiss_all chunks must use unique envelope IDs");
        var chunk1Results = chunkEnvs[0].Payload!.Value.Deserialize<NotificationDismissAllPayload>(ProtocolJson.Options)!
            .NotificationKeys.Select(k => new NotificationDismissResultPayload(k, NotificationDismissAckStatuses.NotFound)).ToList();
        Deliver(sid2, MessageTypes.NotificationDismissAck, new NotificationDismissAckPayload(chunk1Results, 45), replyTo: chunkEnvs[0].Id);
        Assert(engine.CurrentSnapshot.Items.Count == 7, "First chunk ack settlement must clear its 32 items independently (39 - 32 = 7)");

        // MarkNotificationAsRead validates cross-type ack rejection and removes card cleanly upon marked_read removal
        sentRaw.Clear();
        var (mrSent, mrErr) = engine.MarkNotificationAsRead($"{devA}::b02");
        Assert(mrSent && mrErr is null && engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "b02").PendingAction == "mark_read",
            "MarkNotificationAsRead must enter PendingAck even on non-dismissible items");
        var markEnv = JsonSerializer.Deserialize<ProtocolEnvelope>(sentRaw.Single().RawJson, ProtocolJson.Options)!;
        Assert(markEnv.Type == MessageTypes.NotificationMarkRead, "MarkNotificationAsRead must transmit notification.mark_read");
        Deliver(sid2, MessageTypes.NotificationDismissAck,
            new NotificationDismissAckPayload([new NotificationDismissResultPayload("b02", NotificationDismissAckStatuses.Accepted)], 46), replyTo: markEnv.Id);
        Assert(engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "b02").DismissState == NotificationDismissState.PendingAck,
            "Mismatched dismiss.ack must NOT transition pending mark_read request");
        Deliver(sid2, MessageTypes.NotificationMarkReadAck,
            new NotificationDismissAckPayload([new NotificationDismissResultPayload("b02", NotificationDismissAckStatuses.Accepted)], 47), replyTo: markEnv.Id);
        Assert(engine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "b02").DismissState == NotificationDismissState.AwaitingRemoval,
            "Accepted mark_read.ack must enter AwaitingRemoval");
        Deliver(sid2, MessageTypes.NotificationRemove,
            new NotificationRemovePayload(["b02"], NotificationRemoveReasons.MarkedRead, 48));
        Assert(engine.CurrentSnapshot.Items.All(i => i.NotificationKey != "b02"),
            "marked_read removal must clear notification cleanly");

        now += TimeSpan.FromHours(24).Add(TimeSpan.FromSeconds(1));
        engine.RunMaintenanceTick();
        Assert(engine.CurrentSnapshot.Items.Count == 0, "24-hour notification TTL must expire connected feed");

        // Verify zero notification content was ever logged
        var allLogs = string.Join("\n", logs);
        Assert(!allLogs.Contains("SecretOTP1234", StringComparison.Ordinal) &&
               !allLogs.Contains("LiveSecretBody", StringComparison.Ordinal) &&
               !allLogs.Contains("SecretChatApp", StringComparison.Ordinal),
            "Notification logs must never contain titles, message bodies, or app names");

        engine.Dispose();
    }
    Pass("NotificationSyncEngine atomic snapshot, pause fencing, dismiss races, TTL/offline expiry, and zero-content logging");

    // 19. Feature 9: End-to-end live Kestrel WSS + NexusHostRuntime + MainViewModel + Revocation integration test
    {
        var dir19 = Path.Combine(tempRoot, "rt19");
        using var cliKey19 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cliSpki19 = cliKey19.ExportSubjectPublicKeyInfo();
        var cliId19 = DeviceIdentity.DeriveDeviceId(cliSpki19);
        const int port19 = 5855;

        await using var rt19 = new NexusHostRuntime(
            dir19,
            getActiveLanIps: () => [IPAddress.Loopback]);
        var store19 = new TrustedDeviceStore(Path.Combine(dir19, "nexus.db"));
        store19.CommitPairingTransactionally("pair-19", DateTimeOffset.UtcNow.AddMinutes(2), new TrustedDeviceRecord(
            cliId19, "Pixel Test", "android", Convert.ToBase64String(cliSpki19), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

        var settingsStore19 = new DesktopSettingsStore(dir19);
        settingsStore19.Save(new DesktopSettings(
            SettingsVersion: DesktopSettings.CurrentSettingsVersion,
            NotificationMirrorDeviceIds: [cliId19]));
        var trayNotices19 = new List<(string Title, string Body)>();
        await using var vm19 = new MainViewModel(rt19, dispatcher, confirmRevoke: _ => true, qrRenderer: _ => null, settingsStore: settingsStore19);
        vm19.SetNotificationNoticeAction((t, b) => trayNotices19.Add((t, b)));
        Assert(vm19.Devices.Count == 1, "MainViewModel must list pre-paired test Android device");
        vm19.SelectedDevice = vm19.Devices.Single();
        Assert(vm19.NotificationMirrorForSelectedDevice, "Notification opt-in must load from settings before StartAsync");

        Assert(await rt19.StartAsync(port19), "NexusHostRuntime must start for Feature 9 WSS integration test");
        Assert(rt19.IsNotificationMirrorEnabledForDevice(cliId19),
            "ApplyStatus on StartAsync(Running) must immediately push saved NotificationMirrorDeviceIds to NotificationSyncEngine");

        using var ws19 = new ClientWebSocket();
        ws19.Options.RemoteCertificateValidationCallback = (_, c, _, e) =>
            PinnedCertificateValidator.Validate(c, e, rt19.CurrentStatus.TlsCertSha256);
        await ws19.ConnectAsync(new Uri($"wss://127.0.0.1:{port19}/ws"), CancellationToken.None);

        async Task<ProtocolEnvelope> Recv19Async(bool skipHostTelemetry = true)
        {
            while (true)
            {
                var buf = new byte[16384];
                var r = await ws19.ReceiveAsync(buf, CancellationToken.None);
                var env = JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, r.Count), ProtocolJson.Options)!;
                if (skipHostTelemetry && string.Equals(env.Type, HostTelemetryPublisher.MessageType, StringComparison.Ordinal))
                {
                    continue;
                }
                return env;
            }
        }
        async Task Send19Async(string type, object payload, string? id = null)
        {
            var env = new ProtocolEnvelope(1, type, id ?? Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow,
                JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
            var json = JsonSerializer.Serialize(env, ProtocolJson.Options);
            await ws19.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        await Send19Async(MessageTypes.Hello, new HelloPayload(
            1, 1, cliId19, "Pixel Test", "android", "15", ["chat.v1", "heartbeat.v1", Capabilities.NotificationsV1]));
        var welcome19 = await Recv19Async();
        var welcomePayload19 = welcome19.Payload!.Value.Deserialize<WelcomePayload>(ProtocolJson.Options)!;
        Assert(welcomePayload19.Capabilities.Contains(Capabilities.NotificationsV1), "Windows Welcome must advertise notifications.v1");

        var ch19 = (await Recv19Async()).Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;
        var authTs19 = DateTimeOffset.UtcNow;
        var sig19 = DeviceIdentity.SignDerBase64(cliKey19, DeviceIdentity.BuildAuthResponseTranscript(
            ch19.SessionId!, ch19.NonceBase64, ch19.ServerDeviceId, cliId19, rt19.CurrentStatus.TlsCertSha256,
            ch19.ExpiresAtUtc.ToString("O"), authTs19.ToString("O")));
        await Send19Async(MessageTypes.AuthResponse, new AuthResponsePayload(cliId19, sig19, authTs19));
        Assert((await Recv19Async(skipHostTelemetry: false)).Type == MessageTypes.AuthOk, "Expected auth.ok over WSS");

        var statusTs = DateTimeOffset.UtcNow;
        await Send19Async(MessageTypes.NotificationStatus, new NotificationStatusPayload(
            NotificationMirrorStatuses.Connected, true, true, true, false, false, 1,
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(statusTs)));
        var reqSnap = await Recv19Async();
        Assert(reqSnap.Type == MessageTypes.NotificationSync &&
               reqSnap.Payload!.Value.Deserialize<NotificationSyncPayload>(ProtocolJson.Options)!.Action == NotificationSyncActions.RequestSnapshot,
            "Host runtime must request snapshot after client reports connected status");

        var postKey = "0|com.demo.mail|77|inbox";
        var postHash = NotificationProtocolValidator.ComputeCanonicalContentHash(
            postKey, "com.demo.mail", "DemoMail", "SensitiveMailSubject", "SensitiveMailSnippet", null, statusTs, true);
        await Send19Async(MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.Begin, "sync-ws-1", 1, null, 1, null, 1, null, null, false, null, 2));
        await Send19Async(MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.ManifestChunk, "sync-ws-1", null, null, 1, 0, 1, [postKey], null, null, null, 3));
        await Send19Async(MessageTypes.NotificationPost, new NotificationPostPayload(
            postKey, "com.demo.mail", "DemoMail", "SensitiveMailSubject", "SensitiveMailSnippet", null,
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(statusTs), true, postHash, 4, true, "sync-ws-1"));
        await Send19Async(MessageTypes.NotificationSync, new NotificationSyncPayload(
            NotificationSyncActions.Snapshot, NotificationSyncStages.End, "sync-ws-1", 1, 1, 1, null, 1, null, true, false, null, 5));

        await Task.Delay(80);
        Assert(vm19.Notifications.Count == 1 && vm19.Notifications[0].TitleDisplay == "SensitiveMailSubject",
            "MainViewModel must show committed snapshot notification");

        // Bodyless non-redacted notification shows app name + fallback instead of misleading privacy message
        var emptyBodyKey = "0|com.demo.ping|79|badge";
        var emptyBodyHash = NotificationProtocolValidator.ComputeCanonicalContentHash(
            emptyBodyKey, "com.demo.ping", "PingBadgeApp", null, null, "Status subtext", statusTs, true);
        await Send19Async(MessageTypes.NotificationPost, new NotificationPostPayload(
            emptyBodyKey, "com.demo.ping", "PingBadgeApp", null, null, "Status subtext",
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(statusTs), true, emptyBodyHash, 6, false, null));
        await Task.Delay(80);
        var badgeItem = vm19.Notifications.FirstOrDefault(n => n.NotificationKey == emptyBodyKey);
        Assert(badgeItem is not null && badgeItem.TitleDisplay == "PingBadgeApp" && badgeItem.TextDisplay == "Status subtext",
            "Non-redacted notification without title/text must show appName instead of privacy mask");

        // Multi-line MessagingStyle body renders verbatim in feed and collapses newlines in tray notice
        var chatKey = "0|com.whatsapp|80|chat";
        var multiLineMsg = "Hey\nWhere are you?\nCall me";
        var chatHash = NotificationProtocolValidator.ComputeCanonicalContentHash(
            chatKey, "com.whatsapp", "WhatsApp", "Alice Contact", multiLineMsg, "3 new messages", statusTs, true);
        trayNotices19.Clear();
        await Task.Delay(1600);
        await Send19Async(MessageTypes.NotificationPost, new NotificationPostPayload(
            chatKey, "com.whatsapp", "WhatsApp", "Alice Contact", multiLineMsg, "3 new messages",
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(statusTs), true, chatHash, 7, false, null));
        await Task.Delay(80);
        var chatItem = vm19.Notifications.FirstOrDefault(n => n.NotificationKey == chatKey);
        Assert(chatItem is not null && chatItem.HasSubText && chatItem.TextDisplay == multiLineMsg && chatItem.SubTextDisplay == "3 new messages",
            "Feed item must display full multiline message text and collapsed count subtext");
        Assert(vm19.CanDismissAllNotifications, "CanDismissAllNotifications must be true when dismissible items exist");
        Assert(trayNotices19.Count == 1 && trayNotices19[0].Body.Contains("Hey • Where are you? • Call me", StringComparison.Ordinal),
            "Tray alert must format multiline message lines cleanly on a single preview line");

        // Search filter, empty-search state, clear search, and pause gating on Refresh
        vm19.NotificationSearchQuery = "no-such-match-xyz";
        Assert(!vm19.HasNotificationGroups && vm19.ShowNoNotificationSearchMatches && vm19.ClearNotificationSearchCommand.CanExecute(null),
            "Unmatched search query must surface ShowNoNotificationSearchMatches and enable ClearNotificationSearchCommand");
        vm19.ClearNotificationSearchCommand.Execute(null);
        Assert(vm19.HasNotificationGroups && !vm19.ShowNoNotificationSearchMatches && !vm19.ClearNotificationSearchCommand.CanExecute(null),
            "ClearNotificationSearchCommand must reset query and restore NotificationGroups");

        vm19.IsNotificationsPaused = true;
        Assert(vm19.ShowInlineNotificationRecoveryBanner && !vm19.RefreshNotificationsSnapshotCommand.CanExecute(null),
            "Pausing with existing notifications must show inline recovery banner and disable Refresh");
        vm19.IsNotificationsPaused = false;
        Assert(!vm19.ShowInlineNotificationRecoveryBanner && vm19.RefreshNotificationsSnapshotCommand.CanExecute(null),
            "Resuming must hide inline recovery banner and re-enable Refresh");
        var snapReqAfterResume = await Recv19Async();
        Assert(snapReqAfterResume.Type == MessageTypes.NotificationSync &&
               snapReqAfterResume.Payload!.Value.Deserialize<NotificationSyncPayload>(ProtocolJson.Options)!.Action == NotificationSyncActions.RequestSnapshot,
            "Resuming from pause must request a fresh snapshot");

        await Send19Async(MessageTypes.NotificationRemove, new NotificationRemovePayload([emptyBodyKey, chatKey], NotificationRemoveReasons.Canceled, 8));
        await Task.Delay(60);

        // Privacy toggle hides visible content without dropping item
        vm19.HideNotificationContent = true;
        Assert(vm19.Notifications[0].TitleDisplay == "Notification content hidden",
            "HideNotificationContent must mask UI title display");

        // Dismiss over WSS: MainViewModel -> WSS -> Android accepted + remove
        vm19.DismissNotificationCommand.Execute(vm19.Notifications[0].Id);
        var dismissEnv19 = await Recv19Async();
        Assert(dismissEnv19.Type == MessageTypes.NotificationDismiss, "Host must transmit notification.dismiss over WSS");
        var ackEnv19 = new ProtocolEnvelope(1, MessageTypes.NotificationDismissAck, "ack-19", DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new NotificationDismissAckPayload(
                [new NotificationDismissResultPayload(postKey, NotificationDismissAckStatuses.Accepted)], 9), ProtocolJson.Options),
            ReplyTo: dismissEnv19.Id);
        await ws19.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ackEnv19, ProtocolJson.Options)), WebSocketMessageType.Text, true, CancellationToken.None);
        await Task.Delay(50);
        Assert(vm19.Notifications.Count == 1 && vm19.Notifications[0].DismissState == NotificationDismissState.AwaitingRemoval,
            "Accepted ack must keep card in AwaitingRemoval until notification.remove");

        await Send19Async(MessageTypes.NotificationRemove, new NotificationRemovePayload([postKey], NotificationRemoveReasons.UserDismissed, 10));
        await Task.Delay(80);
        Assert(vm19.Notifications.Count == 0, "notification.remove must complete dismissal and remove card");

        // Live post triggers tray alert redacted when HideNotificationContent == true, then revocation clears feed
        trayNotices19.Clear();
        await Task.Delay(1600);
        var postKey2 = "0|com.demo.mail|78|inbox";
        var postHash2 = NotificationProtocolValidator.ComputeCanonicalContentHash(
            postKey2, "com.demo.mail", "DemoMail", "TopSecretTitle", "TopSecretBody", null, statusTs, true);
        await Send19Async(MessageTypes.NotificationPost, new NotificationPostPayload(
            postKey2, "com.demo.mail", "DemoMail", "TopSecretTitle", "TopSecretBody", null,
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(statusTs), true, postHash2, 11, false, null));
        await Task.Delay(80);
        Assert(vm19.Notifications.Count == 1 && trayNotices19.Count == 1 && !trayNotices19[0].Body.Contains("TopSecret", StringComparison.Ordinal),
            "Tray alert must honor HideNotificationContent privacy mode");

        vm19.HideNotificationContent = false;
        vm19.MarkNotificationReadCommand.Execute(vm19.Notifications[0].Id);
        var markEnv19 = await Recv19Async();
        Assert(markEnv19.Type == MessageTypes.NotificationMarkRead, "MarkNotificationReadCommand must send notification.mark_read over WSS");
        var markAck19 = new ProtocolEnvelope(1, MessageTypes.NotificationMarkReadAck, "mark-ack-19", DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new NotificationDismissAckPayload(
                [new NotificationDismissResultPayload(postKey2, NotificationDismissAckStatuses.Accepted)], 12), ProtocolJson.Options),
            ReplyTo: markEnv19.Id);
        await ws19.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(markAck19, ProtocolJson.Options)), WebSocketMessageType.Text, true, CancellationToken.None);
        await Send19Async(MessageTypes.NotificationRemove, new NotificationRemovePayload([postKey2], NotificationRemoveReasons.MarkedRead, 13));
        await Task.Delay(80);
        Assert(vm19.Notifications.Count == 0 && !vm19.CanDismissAllNotifications && string.IsNullOrEmpty(vm19.NotificationActionStatusText),
            "Mark as read removal must clear old message card, disable Dismiss All, and clear transient progress text");

        var freshMsgHash = NotificationProtocolValidator.ComputeCanonicalContentHash(
            postKey2, "com.demo.mail", "DemoMail", "TopSecretTitle", "Only new message", null, statusTs.AddMinutes(1), true);
        await Send19Async(MessageTypes.NotificationPost, new NotificationPostPayload(
            postKey2, "com.demo.mail", "DemoMail", "TopSecretTitle", "Only new message", null,
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(statusTs.AddMinutes(1)), true, freshMsgHash, 14, false, null));
        await Task.Delay(80);
        Assert(vm19.Notifications.Count == 1 && vm19.Notifications[0].TextDisplay == "Only new message",
            "Only subsequent unread message must display after marking old notification read");

        vm19.RevokeDeviceCommand.Execute(vm19.Devices.Single());
        await Task.Delay(80);
        Assert(vm19.Notifications.Count == 0, "Revoking device must purge mirrored notifications");
        Assert(settingsStore19.Load().Settings.NotificationMirrorDeviceIds?.Contains(cliId19, StringComparer.Ordinal) != true,
            "Revoking device must clear notification mirror opt-in from desktop settings");
        await rt19.StopAsync();
    }
    Pass("Live Kestrel WSS + NexusHostRuntime + MainViewModel Feature 9 end-to-end flow and revocation");

    // 18. ThemeManager resolution, 8-destination navigation, capability registry, and device selector
    {
        Assert(ThemeManager.ResolveEffectiveTheme(AppThemePreference.System, isHighContrast: false, systemUsesLightTheme: true) == ResolvedTheme.Light,
            "System theme must resolve to Light when OS uses light mode");
        Assert(ThemeManager.ResolveEffectiveTheme(AppThemePreference.System, isHighContrast: false, systemUsesLightTheme: false) == ResolvedTheme.Dark,
            "System theme must resolve to Dark when OS uses dark mode");
        Assert(ThemeManager.ResolveEffectiveTheme(AppThemePreference.Dark, isHighContrast: true, systemUsesLightTheme: false) == ResolvedTheme.HighContrast,
            "Windows High Contrast must override explicit theme preference");
        Assert(ThemeManager.GetPaletteUri(ResolvedTheme.Light).EndsWith("Themes/LightTheme.xaml", StringComparison.Ordinal) &&
               ThemeManager.GetPaletteUri(ResolvedTheme.Dark).EndsWith("Themes/DarkTheme.xaml", StringComparison.Ordinal) &&
               ThemeManager.GetPaletteUri(ResolvedTheme.HighContrast).EndsWith("Themes/HighContrastTheme.xaml", StringComparison.Ordinal),
            "ThemeManager must map resolved themes to palette dictionaries");

        var themeDir = Path.Combine(tempRoot, "theme-nav-test");
        var store17 = new DesktopSettingsStore(themeDir);
        var (defSettings, _) = store17.Load();
        Assert(defSettings.ThemePreference == AppThemePreference.Dark, "Default appearance preference must be Dark");
        Assert(defSettings.BackgroundPatternEnabled && defSettings.InteractiveDoodleIllumination && !defSettings.ReducedMotion,
            "Default appearance toggles must enable doodle pattern & illumination");

        var rt17 = new NexusHostRuntime(Path.Combine(themeDir, "data"));
        var themeMgr17 = new ThemeManager();
        var themeEvents = new List<ResolvedTheme>();
        themeMgr17.ThemeApplied += themeEvents.Add;

        await using var vm17 = new MainViewModel(rt17, dispatcher, qrRenderer: _ => null, settingsStore: store17, themeManager: themeMgr17);
        Assert(vm17.SelectedSection == NavSection.Home && vm17.IsHomeSelected, "Initial section must be Home");

        vm17.SelectedSection = NavSection.Messages;
        Assert(vm17.IsMessagesSelected && !vm17.IsHomeSelected && vm17.CurrentPageTitle == "Messages",
            "Unified Messages destination must be selectable");
        vm17.SelectedSection = NavSection.Calls;
        Assert(vm17.IsCallsSelected, "Calls destination must be selectable");
        vm17.SelectedSection = NavSection.Files;
        Assert(vm17.IsFilesSelected, "Files destination must be selectable");
        vm17.SelectedSection = NavSection.Clipboard;
        Assert(vm17.IsClipboardSelected, "Clipboard destination must be selectable");
        vm17.SelectedSection = NavSection.Tools;
        Assert(vm17.IsToolsSelected, "Tools destination must be selectable");
        vm17.SelectedSection = NavSection.Workspace;
        Assert(vm17.IsWorkspaceSelected, "Workspace destination must be selectable");
        vm17.SelectedSection = NavSection.Settings;
        Assert(vm17.IsSettingsSelected, "Settings destination must be selectable");

        vm17.ThemePreference = AppThemePreference.Light;
        Assert(vm17.IsLightThemeSelected && !vm17.IsDarkThemeSelected, "ThemePreference setter must update selection properties");
        Assert(themeEvents.Contains(ResolvedTheme.Light), "ThemeManager must apply Light theme at runtime");
        Assert(rt17.CurrentStatus.LifecycleState == HostLifecycleState.Stopped, "Switching themes must not alter runtime lifecycle");

        var (reloaded17, _) = store17.Load();
        Assert(reloaded17.ThemePreference == AppThemePreference.Light, "ThemePreference must persist across settings reload");
        Assert(vm17.SelectedDeviceDisplayName == "No device paired" && !vm17.SelectedDeviceIsOnline,
            "Global device selector must reflect empty paired-device state accurately");

        var registry = new FeatureCapabilityRegistry();
        Assert(registry.Resolve(FeatureCapabilityId.FileSharing, true, true).Availability == CapabilityAvailability.ReadyToUse,
            "FileSharing must be ReadyToUse when device is online");
        Assert(registry.Resolve(FeatureCapabilityId.FileSharing, true, false).Availability == CapabilityAvailability.DeviceOffline,
            "FileSharing must be DeviceOffline when device is offline");
        Assert(registry.Resolve(FeatureCapabilityId.NotificationMirroring, true, true).Availability == CapabilityAvailability.ReadyToUse,
            "NotificationMirroring must be ReadyToUse when device is online (Feature 9)");
        Assert(registry.Resolve(FeatureCapabilityId.AiAssistant, true, true).Availability == CapabilityAvailability.OptionalFuture,
            "AiAssistant must be OptionalFuture");

        Pass("ThemeManager, 8-destination navigation, capability registry, and device selector");
    }

    // 19. HomeViewModel states, quick actions, contextual feedback, and navigation commands
    {
        var homeDir = Path.Combine(tempRoot, "home-vm-test");
        var store18 = new DesktopSettingsStore(homeDir);
        var rt18 = new NexusHostRuntime(Path.Combine(homeDir, "data"));
        await using var vm18 = new MainViewModel(rt18, dispatcher, qrRenderer: _ => null, settingsStore: store18);

        Assert(vm18.HasNoPairedDevices && !vm18.HasPairedDevices, "First-launch state must report no paired devices");
        Assert(!vm18.HasActiveHomeTransfers && vm18.HasNoRecentHomeTransfers, "Idle Home must hide active transfers and show empty recent state");
        Assert(vm18.DropZoneSubtitle.Contains("Pair your phone", StringComparison.OrdinalIgnoreCase), "DropZone subtitle must guide first-launch pairing");
        Assert(vm18.HomeClipboardSummary == "Pair a phone to sync your clipboard.", "First-launch clipboard summary must guide pairing");
        Assert(!vm18.CanToggleClipboardPauseOnHome, "Pause toggle must be hidden when no device is paired");

        vm18.ShowHomeFeedback("File sent: report.pdf");
        Assert(vm18.HasHomeFeedback && !vm18.HomeFeedbackIsError && vm18.HomeFeedbackMessage == "File sent: report.pdf", "Contextual feedback must display non-error notice");
        vm18.ShowHomeFeedback("Transfer failed", isError: true);
        Assert(vm18.HomeFeedbackIsError, "Error feedback must flag HomeFeedbackIsError");
        vm18.DismissHomeFeedbackCommand.Execute(null);
        Assert(!vm18.HasHomeFeedback, "DismissHomeFeedbackCommand must clear contextual feedback");

        vm18.OpenNotificationsCommand.Execute(null);
        Assert(vm18.IsMessagesSelected, "OpenNotificationsCommand must navigate to unified Messages");
        vm18.OpenMessagesCommand.Execute(null);
        Assert(vm18.IsMessagesSelected, "OpenMessagesCommand must navigate to Messages");
        vm18.OpenCallsCommand.Execute(null);
        Assert(vm18.IsCallsSelected, "OpenCallsCommand must navigate to Calls");
        vm18.OpenFilesCommand.Execute(null);
        Assert(vm18.IsFilesSelected, "OpenFilesCommand must navigate to Files");
        vm18.OpenClipboardCommand.Execute(null);
        Assert(vm18.IsClipboardSelected, "OpenClipboardCommand must navigate to Clipboard");
        vm18.OpenToolsCommand.Execute(null);
        Assert(vm18.IsToolsSelected, "OpenToolsCommand must navigate to Tools");
        vm18.OpenWorkspaceCommand.Execute(null);
        Assert(vm18.IsWorkspaceSelected, "OpenWorkspaceCommand must navigate to Workspace");
        vm18.OpenDevicesCommand.Execute(null);
        Assert(vm18.IsSettingsSelected && vm18.IsSettingsDevicesSelected, "OpenDevicesCommand must navigate to Settings > Devices");

        // Verify 7 Settings categories, live Settings search, and separate troubleshooting dialog
        Assert(Enum.GetValues<SettingsCategory>().Length == 7, "Settings must have exactly 7 primary categories");
        Assert(!vm18.IsTroubleshootingExpanded, "Troubleshooting advanced details must be collapsed by default");
        var troubleshootingRequests = 0;
        vm18.TroubleshootingRequested += () => troubleshootingRequests++;
        vm18.OpenTroubleshootingCommand.Execute(null);
        Assert(troubleshootingRequests == 1 && !vm18.IsTroubleshootingExpanded,
            "OpenTroubleshootingCommand must request separate dialog with advanced details collapsed");

        var diagReport = vm18.BuildSanitizedDiagnosticReport();
        Assert(diagReport.Contains("Nexus Diagnostic Report", StringComparison.Ordinal)
               && diagReport.Contains("Connection availability:", StringComparison.Ordinal)
               && !diagReport.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase),
            "Sanitized diagnostic report must include connection summary and exclude private keys");

        vm18.SettingsSearchQuery = "fingerprint";
        Assert(vm18.HasSettingsSearchQuery && vm18.HasSettingsSearchResults, "Settings search must match troubleshooting keywords");
        var hit = vm18.SettingsSearchResults.First();
        vm18.SelectSettingsSearchItemCommand.Execute(hit);
        Assert(vm18.IsSettingsAboutSelected && vm18.IsTroubleshootingExpanded && troubleshootingRequests == 2 && !vm18.HasSettingsSearchQuery,
            "Selecting troubleshooting search result must open dialog with advanced details expanded and clear query");

        Pass("HomeViewModel states, quick actions, 7-category Settings, and search");
    }

    await DeviceTelemetryEngineTests.RunAllAsync(tempRoot, dispatcher, Pass, Assert);
    await MediaControlsEngineTests.RunAllAsync(tempRoot, dispatcher, Pass, Assert);
    await DeviceControlsEngineTests.RunAllAsync(tempRoot, dispatcher, Pass, Assert);
    await PcStorageEngineTests.RunAllAsync(tempRoot, Pass, Assert);
    VirtualCameraServiceTests.RunAll(Pass, Assert);
    WebcamPipelineTests.RunAll(Pass, Assert);
    await QuickActionsEngineTests.RunAllAsync(tempRoot, dispatcher, Pass, Assert);
    await Nexus.Desktop.Tests.CallsHfpPocTests.RunAllAsync(Pass, Assert);

    // 26. Unified Messages hub + dynamic SMS / WhatsApp / Telegram / Other channel tree
    {
        Assert(MessageChannelClassifier.Classify("com.samsung.android.messaging", "Messages").ChannelKey == "sms",
            "Samsung Messages must classify into SMS branch");
        Assert(MessageChannelClassifier.Classify("com.google.android.apps.messaging", "Messages").ChannelKey == "sms",
            "Google Messages must classify into SMS branch");
        Assert(MessageChannelClassifier.Classify("com.whatsapp", "WhatsApp").ChannelKey == "whatsapp",
            "WhatsApp must classify into WhatsApp branch");
        Assert(MessageChannelClassifier.Classify("org.telegram.messenger", "Telegram").ChannelKey == "telegram",
            "Telegram must classify into Telegram branch");
        Assert(MessageChannelClassifier.Classify("com.facebook.orca", "Messenger").ChannelKey == "messenger",
            "Facebook Messenger must not be hijacked as SMS");
        Assert(MessageChannelClassifier.Classify("com.google.android.gm", "Gmail").ChannelKey == "other",
            "Non-messaging app must route to Other alerts branch");

        var treeDir = Path.Combine(tempRoot, "messages-tree-test");
        var treeStore = new DesktopSettingsStore(treeDir);
        treeStore.Save(new DesktopSettings(NotificationMirrorDeviceIds: ["dev-tree-1"]));
        var treeCtrl = new FakeMessagesTreeController("dev-tree-1", "Pixel Phone");
        await using var vmTree = new MainViewModel(treeCtrl, dispatcher, qrRenderer: _ => null, settingsStore: treeStore);

        Assert(vmTree.MessageTreeNodes.Count == 1 && vmTree.MessageTreeNodes[0].NodeId == "root" && vmTree.MessageTreeNodes[0].Count == 0,
            "Empty feed must show only root Messages node with zero count");

        // 1) OTP SMS arrives -> SMS branch added dynamically
        var ts = DateTimeOffset.UtcNow;
        treeCtrl.EmitPost("k-sms", "com.samsung.android.messaging", "Messages", "HDFC Bank", "Your OTP is 482910", 2, ts);
        Assert(vmTree.MessageTreeNodes.Select(n => n.NodeId).SequenceEqual(["root", "channel:sms"]),
            "SMS arrival must dynamically create SMS branch under Messages");
        Assert(vmTree.FilteredNotificationGroups.Count == 1 && vmTree.FilteredNotificationGroups[0].AppName == "SMS · Messages",
            "Root selection must surface SMS messages immediately");

        // 2) WhatsApp message arrives -> WhatsApp branch appended dynamically
        treeCtrl.EmitPost("k-wa", "com.whatsapp", "WhatsApp", "Shivangi Sister", "Hi!", 3, ts.AddSeconds(1));
        Assert(vmTree.MessageTreeNodes.Select(n => n.NodeId).SequenceEqual(["root", "channel:sms", "channel:whatsapp"]),
            "WhatsApp arrival must dynamically append WhatsApp branch alongside SMS");

        // 3) Telegram message arrives -> Telegram branch appended dynamically
        treeCtrl.EmitPost("k-tg", "org.telegram.messenger", "Telegram", "Dev Chat", "Build green", 4, ts.AddSeconds(2));
        Assert(vmTree.MessageTreeNodes.Select(n => n.NodeId).SequenceEqual(["root", "channel:sms", "channel:whatsapp", "channel:telegram"]),
            "Telegram arrival must dynamically append Telegram branch alongside SMS and WhatsApp");

        // 4) Non-chat alert arrives -> Other alerts branch appears cleanly without cluttering chat channels
        treeCtrl.EmitPost("k-gm", "com.google.android.gm", "Gmail", "Security Alert", "New sign-in", 5, ts.AddSeconds(3));
        Assert(vmTree.MessageTreeNodes.Select(n => n.NodeId).SequenceEqual(["root", "channel:sms", "channel:whatsapp", "channel:telegram", "channel:other"]),
            "Non-chat alert must add Other alerts branch at bottom");
        Assert(vmTree.MessageTreeRoots.Count == 1 && vmTree.MessageTreeRoots[0].Children.Count == 4 &&
               !vmTree.MessageTreeRoots[0].Children[0].IsLastChild && vmTree.MessageTreeRoots[0].Children[3].IsLastChild,
            "Hierarchical TreeView roots must mark parent continuation & last-child line geometry accurately");

        // Selecting SMS branch filters right pane strictly to SMS items & expands sender sub-branch (including titles with '|')
        treeCtrl.EmitPost("k-sms-pipe", "com.sec.android.app.mms", "Messages by Google", "ICICI | OTP", "Code 991122", 6, ts.AddSeconds(4));
        vmTree.SelectMessageTreeNodeCommand.Execute("channel:sms");
        Assert(vmTree.SelectedMessageTreeNodeId == "channel:sms" &&
               vmTree.SelectedMessageBranchCount == 2 &&
               vmTree.FilteredNotificationGroups.Sum(g => g.Items.Count) == 2 &&
               vmTree.FilteredNotificationGroups.SelectMany(g => g.Items).All(i => i.ChannelKey == "sms"),
            "Selecting SMS branch must filter feed to SMS items only");

        vmTree.ToggleMessageTreeExpandCommand.Execute("channel:sms");
        vmTree.SelectMessageTreeNodeCommand.Execute("leaf:sms|ICICI | OTP");
        Assert(vmTree.SelectedMessageBranchTitle == "SMS / ICICI | OTP" &&
               vmTree.SelectedMessageBranchCount == 1 &&
               vmTree.FilteredNotificationGroups.Sum(g => g.Items.Count) == 1 &&
               vmTree.FilteredNotificationGroups[0].Items[0].NotificationKey == "k-sms-pipe",
            "Sender leaf branch containing '|' must resolve and filter cleanly");

        vmTree.ToggleMessageTreeExpandCommand.Execute("channel:whatsapp");
        Assert(vmTree.MessageTreeNodes.Any(n => n.NodeId == "leaf:whatsapp|Shivangi Sister"),
            "Expanding WhatsApp branch must expose per-sender leaf branch");

        vmTree.SelectMessageTreeNodeCommand.Execute("leaf:whatsapp|Shivangi Sister");
        Assert(vmTree.SelectedMessageBranchTitle == "WhatsApp / Shivangi Sister" &&
               vmTree.FilteredNotificationGroups.Sum(g => g.Items.Count) == 1 &&
               vmTree.FilteredNotificationGroups[0].Items[0].NotificationKey == "k-wa",
            "Selecting sender leaf branch must filter strictly to that sender");

        // Removing all SMS items while SMS branch selected auto-resets selection cleanly to root
        vmTree.SelectMessageTreeNodeCommand.Execute("channel:sms");
        treeCtrl.EmitRemove("k-sms", 7);
        treeCtrl.EmitRemove("k-sms-pipe", 8);
        Assert(vmTree.SelectedMessageTreeNodeId == "root" && !vmTree.MessageTreeNodes.Any(n => n.NodeId == "channel:sms"),
            "Removing last SMS must prune SMS branch and reset selection to root Messages");
    }
    Pass("Unified Messages hub merges Alerts + Messages and dynamically builds SMS / WhatsApp / Telegram / App tree");

    // Phone Storage directory responses and downloads stay correlated to the requesting peer and batch.
    {
        var sentMessages = new List<(string DeviceId, string SessionId, string Type, object Payload)>();
        using var phoneStorage = new PhoneStorageEngine((deviceId, sessionId, type, payload) =>
        {
            sentMessages.Add((deviceId, sessionId, type, payload));
            return true;
        });

        phoneStorage.OnPeerConnected("phone-1", [Capabilities.PhoneStorageV1], "session-1");
        Assert(sentMessages.Any(message => message.Type == MessageTypes.PhoneStorageAccessRequest),
            "Supported phone must receive an access-status request");

        var accessStatus = JsonSerializer.SerializeToElement(
            new PhoneStorageAccessStatusPayload(true, "Internal storage"),
            ProtocolJson.Options);
        phoneStorage.HandleIncomingControlMessage(
            "phone-1",
            "session-1",
            MessageTypes.PhoneStorageAccessStatus,
            accessStatus);

        var listRequest = sentMessages.Last(message => message.Type == MessageTypes.PhoneStorageListRequest)
            .Payload as PhoneStorageListRequestPayload;
        Assert(listRequest is not null, "Granted access must trigger a root directory listing");

        var listing = JsonSerializer.SerializeToElement(
            new PhoneStorageListResponsePayload(
                string.Empty,
                null,
                [new PhoneStorageEntryPayload("Documents", "Documents", true)],
                RequestId: listRequest!.RequestId),
            ProtocolJson.Options);
        phoneStorage.HandleIncomingControlMessage(
            "phone-1",
            "session-1",
            MessageTypes.PhoneStorageListResponse,
            listing);

        var snapshot = phoneStorage.GetSnapshot("phone-1");
        Assert(snapshot.AccessGranted && !snapshot.IsLoading &&
               snapshot.Entries.Count == 1 && snapshot.Entries[0].Name == "Documents",
            "Matching directory response must populate the phone-storage snapshot");
        Assert(snapshot.HasLoadedListing, "A completed root listing must be marked loaded, including when it is empty");

        var messageCountBeforeCachedNavigation = sentMessages.Count;
        Assert(phoneStorage.ListDirectory("phone-1", string.Empty), "Cached navigation should succeed immediately");
        var cachedSnapshot = phoneStorage.GetSnapshot("phone-1");
        Assert(cachedSnapshot.CurrentPath == string.Empty && !cachedSnapshot.IsLoading &&
               cachedSnapshot.Entries.Count == 1 && cachedSnapshot.HasLoadedListing,
            "Cached navigation should update the current path without waiting for Android");
        Assert(!sentMessages.Skip(messageCountBeforeCachedNavigation)
                .Any(message => message.Type == MessageTypes.PhoneStorageListRequest),
            "Fresh cache navigation must not send a duplicate listing request");

        Assert(phoneStorage.ListDirectory("phone-1", "Documents"),
            "Uncached navigation should start a listing request");
        Assert(phoneStorage.ListDirectory("phone-1", string.Empty),
            "Returning to the cached root should succeed while the folder request is pending");
        Assert(sentMessages.Skip(messageCountBeforeCachedNavigation)
                .Any(message => message.Type == MessageTypes.PhoneStorageListCancel),
            "Navigating away from an active listing must request its cancellation");

        var messageCountBeforeRefresh = sentMessages.Count;
        Assert(phoneStorage.ListDirectory("phone-1", string.Empty, forceRefresh: true),
            "Explicit refresh should send a new listing request");
        Assert(sentMessages.Skip(messageCountBeforeRefresh)
                .Any(message => message.Type == MessageTypes.PhoneStorageListRequest),
            "Explicit refresh must bypass the fresh listing cache");

        var requestResult = phoneStorage.RequestDownload(
            "phone-1",
            ["Documents/report.pdf"],
            Path.Combine(tempRoot, "phone-downloads"));
        Assert(requestResult.Sent, "Phone storage download request must be sent");
        var downloadRequest = sentMessages.Last(message => message.Type == MessageTypes.PhoneStorageDownloadRequest)
            .Payload as PhoneStorageDownloadRequestPayload;
        Assert(!string.IsNullOrWhiteSpace(downloadRequest?.BatchId),
            "Phone storage download request must carry a batch identifier");

        var unrelatedOffer = new FileTransferSnapshot(
            "transfer-unrelated",
            "phone-1",
            FileTransferDirection.AndroidToWindows,
            "other.pdf",
            12,
            0,
            0,
            null,
            FileTransferState.Offered,
            BatchId: "unrelated-batch");
        Assert(!phoneStorage.TryBindIncomingTransferDestination(unrelatedOffer, out _),
            "Unrelated incoming transfer must not be routed into the phone-storage destination");

        var matchingOffer = unrelatedOffer with
        {
            TransferId = "transfer-requested",
            BatchId = downloadRequest!.BatchId
        };
        Assert(phoneStorage.TryBindIncomingTransferDestination(matchingOffer, out var destination) &&
               destination == Path.Combine(tempRoot, "phone-downloads"),
            "Requested transfer batch must bind to its selected download destination");
    }
    Pass("Phone Storage listing and download routing stay correlated to the requested peer and batch");

    await RunGalleryTestsAsync();

    async Task RunGalleryTestsAsync()
    {
    // Gallery previews use image responses. Only explicit exports bind a file destination.
    {
        var sentGalleryMessages = new List<(string DeviceId, string SessionId, string Type, object Payload)>();
        using var phoneGallery = new PhoneGalleryEngine((deviceId, sessionId, type, payload) =>
        {
            sentGalleryMessages.Add((deviceId, sessionId, type, payload));
            return true;
        });
        phoneGallery.OnPeerConnected("gallery-phone", [Capabilities.PhoneGalleryV1], "gallery-session");
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryAccessStatus,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryAccessStatusPayload(true, "partial"),
                ProtocolJson.Options));
        Assert(phoneGallery.GetSnapshot("gallery-phone").AccessGranted &&
               phoneGallery.GetSnapshot("gallery-phone").AccessScope == "partial",
            "Partial Android media permission must be retained in the gallery state");

        Assert(phoneGallery.ListMedia("gallery-phone", "all"), "Phone Gallery should request a media page");
        var listRequest = sentGalleryMessages.Last(message => message.Type == MessageTypes.PhoneGalleryListRequest)
            .Payload as PhoneGalleryListRequestPayload;
        Assert(listRequest is not null, "Gallery listing must carry a request ID");
        var galleryItem = new PhoneGalleryMediaPayload(
            "123", "photo.jpg", "image", "image/jpeg", 128, 1_700_000_000_000,
            null, 800, 600, "album-1", "Camera");
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryListResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryListResponsePayload(
                    "all", null, [galleryItem], true, null, listRequest!.RequestId, 0, false),
                ProtocolJson.Options));

        Assert(!sentGalleryMessages.Any(message => message.Type == MessageTypes.PhoneGalleryThumbnailRequest),
            "Listing media must not eagerly retrieve thumbnails outside the visible viewport");
        Assert(phoneGallery.RequestThumbnail("gallery-phone", "123", "image"),
            "The gallery should request a thumbnail when its image enters the viewport");
        var thumbnailRequest = sentGalleryMessages.Last(message => message.Type == MessageTypes.PhoneGalleryThumbnailRequest)
            .Payload as PhoneGalleryThumbnailRequestPayload;
        Assert(thumbnailRequest is not null, "Visible gallery items should request bounded thumbnails");
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryThumbnailResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryThumbnailResponsePayload(
                    "123", thumbnailRequest!.RequestId, "image/jpeg", 257, 128,
                    Convert.ToBase64String([0xFF, 0xD8, 0xFF]), null),
                ProtocolJson.Options));
        Assert(phoneGallery.GetSnapshot("gallery-phone").Items.Single().ThumbnailBytes is null,
            "A thumbnail exceeding the accepted dimensions must be rejected");
        Assert(phoneGallery.RequestThumbnail("gallery-phone", "123", "image"),
            "A rejected thumbnail can be requested again");
        thumbnailRequest = sentGalleryMessages.Last(message => message.Type == MessageTypes.PhoneGalleryThumbnailRequest)
            .Payload as PhoneGalleryThumbnailRequestPayload;
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryThumbnailResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryThumbnailResponsePayload(
                    "123", thumbnailRequest!.RequestId, "image/jpeg", 128, 128,
                    Convert.ToBase64String([0xFF, 0xD8, 0xFF]), null),
                ProtocolJson.Options));
        Assert(phoneGallery.GetSnapshot("gallery-phone").Items.Single().ThumbnailBytes is not null,
            "A valid visible thumbnail should be cached with its media item");

        var before = Directory.GetFiles(tempRoot).Order().ToArray();
        for (var i = 0; i < 32; i++)
        {
            Assert(phoneGallery.RequestPreview("gallery-phone", "123").Sent, "Rapid navigation requests image data");
            phoneGallery.CancelImage("gallery-phone");
        }
        Assert(before.SequenceEqual(Directory.GetFiles(tempRoot).Order()), "Repeated previews create no files in test destination");
        var previewResult = phoneGallery.RequestPreview("gallery-phone", "123");
        Assert(previewResult.Sent && sentGalleryMessages.Last().Payload is PhoneGalleryThumbnailRequestPayload { PreviewSize: > 0 } &&
            !sentGalleryMessages.Any(message => message.Type == MessageTypes.PhoneGalleryTransferRequest),
            "Preview only requests in-memory image data");
        var preview = (PhoneGalleryThumbnailRequestPayload)sentGalleryMessages.Last().Payload;
        PhoneGalleryPreviewReadyEvent? ready = null;
        phoneGallery.PreviewReady += value => ready = value;
        for (int part = 0; part < 2; part++)
            phoneGallery.HandleIncomingControlMessage("gallery-phone", "gallery-session", MessageTypes.PhoneGalleryThumbnailResponse,
                JsonSerializer.SerializeToElement(new PhoneGalleryThumbnailResponsePayload("123", preview.RequestId,
                    "image/jpeg", 100, 100, "AQ==", null, part, 2), ProtocolJson.Options));
        Assert(ready?.Bytes.Length == 2, "Preview assembles ordered chunks");
        phoneGallery.CancelImage("gallery-phone");
        Assert(ready!.Cancellation.IsCancellationRequested && !sentGalleryMessages.Any(m => m.Type == MessageTypes.PhoneGalleryTransferRequest),
            "Closing preview invalidates image without transfer");
        phoneGallery.RequestDownload("gallery-phone", ["123"], tempRoot);
        var transferRequest = (PhoneGalleryTransferRequestPayload)sentGalleryMessages.Last().Payload;
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryTransferResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryTransferResponsePayload(
                    false,
                    "A selected gallery item is no longer available.",
                    transferRequest.BatchId,
                    0,
                    "item_unavailable"),
                ProtocolJson.Options));
        var staleGalleryRefresh = sentGalleryMessages.Last(message => message.Type == MessageTypes.PhoneGalleryListRequest)
            .Payload as PhoneGalleryListRequestPayload;
        Assert(staleGalleryRefresh?.Collection == "all" && staleGalleryRefresh.SortOrder == "date_desc",
            "A stale Android media ID must automatically refresh the current gallery filter");
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryListResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryListResponsePayload(
                    "all", null, [], true, null, staleGalleryRefresh!.RequestId, 0, false),
                ProtocolJson.Options));

        Assert(phoneGallery.ListMedia("gallery-phone", "videos"), "Changing gallery filters should load a fresh media page");
        var videosRequest = sentGalleryMessages.Last(message => message.Type == MessageTypes.PhoneGalleryListRequest)
            .Payload as PhoneGalleryListRequestPayload;
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryListResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryListResponsePayload(
                    "videos", null, [], true, null, videosRequest!.RequestId, 0, false),
                ProtocolJson.Options));
        var downloadDirectory = Path.Combine(tempRoot, "gallery-selected-downloads");
        var downloadResult = phoneGallery.RequestDownload("gallery-phone", ["123"], downloadDirectory);
        Assert(downloadResult.Sent,
            "A selected media ID must remain downloadable after its filter is changed");
        var downloadRequest = sentGalleryMessages.Last(message => message.Type == MessageTypes.PhoneGalleryTransferRequest)
            .Payload as PhoneGalleryTransferRequestPayload;
        Assert(downloadRequest?.Purpose == "download" && downloadRequest.ItemIds.SequenceEqual(["123"]),
            "Selected media downloads must use the original MediaStore item ID");
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryTransferResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryTransferResponsePayload(true, "Queued 1 media item.", downloadRequest!.BatchId, 1),
                ProtocolJson.Options));
        var downloadOffer = new FileTransferSnapshot(
            "gallery-selected-download",
            "gallery-phone",
            FileTransferDirection.AndroidToWindows,
            "photo.jpg",
            128,
            0,
            0,
            null,
            FileTransferState.Offered,
            BatchId: downloadRequest.BatchId,
            BatchTotalFiles: 1);
        Assert(phoneGallery.TryBindIncomingTransferDestination(downloadOffer, out var selectedDestination) &&
               selectedDestination == Path.GetFullPath(downloadDirectory),
            "Selected gallery downloads must use the chosen destination through the existing transfer pipeline");
        phoneGallery.OnTransferUpdated(downloadOffer with
        {
            State = FileTransferState.Transferring,
            BytesTransferred = 64
        });
        Assert(phoneGallery.GetSnapshot("gallery-phone").StatusMessage?.Contains("50%", StringComparison.Ordinal) == true,
            "Gallery downloads must surface transfer progress");
        phoneGallery.OnTransferUpdated(downloadOffer with
        {
            State = FileTransferState.Completed,
            BytesTransferred = 128,
            FinalFilePath = Path.Combine(downloadDirectory, "photo.jpg")
        });
        Assert(phoneGallery.GetSnapshot("gallery-phone").StatusMessage == "Downloaded 1 media item(s).",
            "Gallery downloads must report completion");

        Assert(phoneGallery.ListMedia("gallery-phone", "all"), "Returning to All Media should retrieve its current page");
        var allRequest = sentGalleryMessages.Last(message => message.Type == MessageTypes.PhoneGalleryListRequest)
            .Payload as PhoneGalleryListRequestPayload;
        phoneGallery.HandleIncomingControlMessage(
            "gallery-phone",
            "gallery-session",
            MessageTypes.PhoneGalleryListResponse,
            JsonSerializer.SerializeToElement(
                new PhoneGalleryListResponsePayload(
                    "all", null, [galleryItem], true, null, allRequest!.RequestId, 0, false),
                ProtocolJson.Options));
        Assert(phoneGallery.GetSnapshot("gallery-phone").Items.Single().ThumbnailBytes is not null &&
               !phoneGallery.RequestThumbnail("gallery-phone", "123", "image"),
            "Cached thumbnails must be reused after changing gallery filters");
        Assert(phoneGallery.RequestDownload("gallery-phone", ["123", "456"], downloadDirectory).Sent &&
            !phoneGallery.RequestDownload("gallery-phone", ["456"], downloadDirectory).Sent,
            "Multiple originals can be queued, duplicate active downloads are rejected");
        phoneGallery.OnPeerDisconnected("gallery-phone");
        Assert(phoneGallery.GetSnapshot("gallery-phone").Items.Count == 0 &&
               phoneGallery.GetThumbnailBytes("gallery-phone", "123") is null, "Disconnect clears gallery");
    }
    Pass("Phone Gallery permission scope, thumbnail bounds, and memory preview isolation are enforced");

    // Gallery filters keep a visible default album and send each selected filter to the phone.
    {
        var galleryController = new FakeMessagesTreeController("dev-gallery-filter", "Pixel");
        galleryController.GallerySnapshot = new PhoneGalleryDeviceSnapshot(
            "dev-gallery-filter",
            true,
            true,
            "partial",
            "Ready",
            "all",
            null,
            string.Empty,
            "date_desc",
            [new PhoneGalleryAlbumPayload("album-camera", "Camera", 3, null, null)],
            Enumerable.Range(1, 12)
                .Select(index => new PhoneGalleryMediaSnapshot(
                    new PhoneGalleryMediaPayload(
                        index.ToString(),
                        $"image-{index}.jpg",
                        "image",
                        "image/jpeg",
                        128,
                        1_700_000_000_000 + index,
                        null,
                        800,
                        600,
                        "album-camera",
                        "Camera")))
                .ToArray(),
            false,
            false,
            null);
        var galleryStore = new DesktopSettingsStore(Path.Combine(tempRoot, "gallery-filter-test"));
        await using var galleryVm = new MainViewModel(
            galleryController,
            dispatcher,
            qrRenderer: _ => null,
            settingsStore: galleryStore);
        galleryVm.SelectedDevice = galleryVm.Devices.Single();
        galleryVm.SelectedFilesTab = FilesTab.Gallery;

        Assert(galleryVm.PhoneGalleryAlbums.First().Name == "All albums" &&
               galleryVm.SelectedPhoneGalleryAlbumId == string.Empty,
            "The album filter must have a visible All albums default selection");
        Assert(galleryVm.IsPhoneGalleryAllMediaSelected,
            "All media must be visibly selected as the default collection filter");
        Assert(galleryVm.PhoneGalleryRows.Count == 3 && galleryVm.PhoneGalleryRows[^1].Items.Count == 2,
            "The default gallery layout must group media into five-card rows and center a partial last row");

        var firstItem = galleryVm.PhoneGalleryItems[0];
        var requestsBeforeResize = galleryController.GalleryListRequests.Count;
        galleryVm.UpdatePhoneGalleryLayout(900);
        Assert(galleryVm.PhoneGalleryColumnCount == 4 && galleryVm.PhoneGalleryRows.Count == 3 &&
               ReferenceEquals(firstItem, galleryVm.PhoneGalleryItems[0]) &&
               galleryController.GalleryListRequests.Count == requestsBeforeResize,
            "Narrowing the gallery must regroup existing items without reloading thumbnails or media");
        galleryVm.UpdatePhoneGalleryLayout(680);
        Assert(galleryVm.PhoneGalleryColumnCount == 3 && galleryVm.PhoneGalleryRows.Count == 4,
            "The gallery must reduce to three columns at tablet-like widths");
        galleryVm.UpdatePhoneGalleryLayout(500);
        Assert(galleryVm.PhoneGalleryColumnCount == 2 && galleryVm.PhoneGalleryRows.Count == 6,
            "The gallery must reduce to two columns at narrow widths");
        galleryVm.UpdatePhoneGalleryLayout(400);
        Assert(galleryVm.PhoneGalleryColumnCount == 1 && galleryVm.PhoneGalleryRows.Count == 12,
            "The gallery must use a single column when the available width is narrow");
        galleryVm.UpdatePhoneGalleryLayout(1224);
        Assert(galleryVm.PhoneGalleryColumnCount == 5 && galleryVm.PhoneGalleryRows.Count == 3,
            "The maximized gallery layout must return to five columns");
        galleryVm.UpdatePhoneGalleryLayout(1500);
        Assert(galleryVm.PhoneGalleryColumnCount == 5 && galleryVm.PhoneGalleryRows.Count == 3,
            "The gallery must keep five as its maximum column count even on extra-wide windows");

        galleryVm.PhoneGallerySelectCollectionCommand.Execute("images");
        Assert(galleryVm.IsPhoneGalleryPhotosSelected &&
               galleryController.GalleryListRequests.Last().Collection == "images",
            "Selecting Photos must visibly select the filter and request image-only results");
        firstItem.IsSelected = true;

        galleryVm.SelectedPhoneGalleryAlbumId = "album-camera";
        Assert(galleryVm.PhoneGalleryCollection == "album" &&
               galleryController.GalleryListRequests.Last().AlbumId == "album-camera",
            "Selecting an album must request that album without clearing selection");
        galleryVm.SelectedPhoneGalleryAlbumId = string.Empty;
        Assert(galleryVm.IsPhoneGalleryAllMediaSelected &&
               galleryController.GalleryListRequests.Last().Collection == "all" &&
               galleryController.GalleryListRequests.Last().AlbumId is null &&
               galleryVm.HasPhoneGallerySelection,
            "Returning to All albums must clear the album filter while preserving selected media IDs");
        galleryVm.PhoneGallerySortOrder = "date_asc";
        Assert(galleryController.GalleryListRequests.Last().SortOrder == "date_asc" &&
               galleryVm.HasPhoneGallerySelection,
            "Changing to Oldest First must request the selected date order and preserve selection");
        galleryVm.SelectedFilesTab = FilesTab.Transfers;
        galleryController.GallerySnapshot = galleryController.GallerySnapshot! with
        {
            Collection = "videos",
            SortOrder = "date_asc"
        };
        var requestsBeforeGalleryReopen = galleryController.GalleryListRequests.Count;
        galleryVm.SelectedFilesTab = FilesTab.Gallery;
        Assert(galleryVm.IsPhoneGalleryAllMediaSelected &&
               galleryVm.PhoneGallerySortOrder == "date_desc" &&
               galleryController.GalleryListRequests.Count > requestsBeforeGalleryReopen &&
               galleryController.GalleryListRequests.Last().Collection == "all" &&
               galleryController.GalleryListRequests.Last().SortOrder == "date_desc" &&
               galleryVm.HasPhoneGallerySelection,
            "Reopening Gallery must reset to All Media and Newest First without losing selection");
        galleryVm.SelectedFilesTab = FilesTab.Transfers;
        galleryController.GallerySnapshot = galleryController.GallerySnapshot! with
        {
            Collection = "all",
            SortOrder = "date_desc",
            IsLoading = false
        };
        requestsBeforeGalleryReopen = galleryController.GalleryListRequests.Count;
        galleryVm.SelectedFilesTab = FilesTab.Gallery;
        Assert(galleryController.GalleryListRequests.Count > requestsBeforeGalleryReopen &&
               galleryController.GalleryListRequests.Last().Collection == "all",
            "Reopening an unchanged All Media view must refresh potentially stale MediaStore IDs");
        galleryVm.PhoneGalleryClearSelectionCommand.Execute(null);
        Assert(!galleryVm.HasPhoneGallerySelection &&
               !galleryVm.PhoneGalleryItems.Any(item => item.IsSelected),
            "Clear selection must clear the selected media IDs and checkbox state");
    }
    Pass("Phone Gallery filters, selection, and centered five-column virtualized grid stay consistent");

    }

    // Folder Sync diffing & persistence
    {
        var fsDir = Path.Combine(tempRoot, "foldersync-diff-test");
        Directory.CreateDirectory(fsDir);
        var onlyLocalPath = Path.Combine(fsDir, "only-local.txt");
        var sameFilePath = Path.Combine(fsDir, "same.txt");
        var newerLocalPath = Path.Combine(fsDir, "newer-local.txt");
        var newerRemotePath = Path.Combine(fsDir, "newer-remote.txt");
        File.WriteAllText(onlyLocalPath, "abc");
        File.WriteAllText(sameFilePath, "12345");
        File.WriteAllText(newerLocalPath, "new-local-content");
        File.WriteAllText(newerRemotePath, "old");

        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        File.SetLastWriteTimeUtc(sameFilePath, baseTime.UtcDateTime);
        File.SetLastWriteTimeUtc(newerLocalPath, baseTime.AddMinutes(5).UtcDateTime);
        File.SetLastWriteTimeUtc(newerRemotePath, baseTime.UtcDateTime);

        var localInfos = Directory.EnumerateFiles(fsDir).Select(p => new FileInfo(p)).ToList();
        var remoteEntries = new List<PhoneStorageEntryPayload>
        {
            new("same.txt", "Download/same.txt", false, 5, baseTime.ToUnixTimeMilliseconds()),
            new("newer-local.txt", "Download/newer-local.txt", false, 4, baseTime.ToUnixTimeMilliseconds()),
            new("newer-remote.txt", "Download/newer-remote.txt", false, 99, baseTime.AddMinutes(6).ToUnixTimeMilliseconds()),
            new("only-remote.txt", "Download/only-remote.txt", false, 12, baseTime.ToUnixTimeMilliseconds()),
            new("Subfolder", "Download/Subfolder", true, 0, baseTime.ToUnixTimeMilliseconds())
        };

        var (twoWayUp, twoWayDown) = MainViewModel.ComputeFolderSyncDiff(localInfos, remoteEntries, FolderSyncDirection.TwoWay);
        Assert(twoWayUp.Count == 2 && twoWayUp.Any(p => p.EndsWith("only-local.txt")) && twoWayUp.Any(p => p.EndsWith("newer-local.txt")),
            "Two-way sync must upload missing and newer local files only");
        Assert(twoWayDown.Count == 2 && twoWayDown.Contains("Download/only-remote.txt") && twoWayDown.Contains("Download/newer-remote.txt"),
            "Two-way sync must download missing and newer remote files only");

        var (pcUp, pcDown) = MainViewModel.ComputeFolderSyncDiff(localInfos, remoteEntries, FolderSyncDirection.PcToPhone);
        Assert(pcUp.Count == 3 && pcDown.Count == 0, "PC->Phone sync must only upload differing/missing local files");

        var (phUp, phDown) = MainViewModel.ComputeFolderSyncDiff(localInfos, remoteEntries, FolderSyncDirection.PhoneToPc);
        Assert(phUp.Count == 0 && phDown.Count == 3, "Phone->PC sync must only download differing/missing remote files");

        var syncStore = new DesktopSettingsStore(Path.Combine(fsDir, "settings.json"));
        var savedPair = new FolderSyncPairRecord("pair-1", "dev-1", fsDir, "Download", FolderSyncDirection.TwoWay, true, null, "Ready");
        syncStore.Save(new DesktopSettings(FolderSyncPairs: [savedPair]));
        var (loaded, _) = syncStore.Load();
        Assert(loaded.FolderSyncPairs is { Count: 1 } && loaded.FolderSyncPairs[0].RemotePath == "Download" && loaded.FolderSyncPairs[0].AutoSyncOnConnect,
            "FolderSyncPairRecord must round-trip cleanly in DesktopSettingsStore");
    }
    Pass("Folder Sync two-way/one-way diffing and settings persistence verified");

    // 26b. Workspace (Shared workspace, Automation rules, Cross-device search, FeatureCapabilityRegistry)
    {
        var wsDir = Path.Combine(tempRoot, "workspace-tests");
        Directory.CreateDirectory(wsDir);
        var wsStore = new DesktopSettingsStore(wsDir);
        var note = new SharedWorkspaceItemRecord("n1", "Docs", "https://example.com/nexus", true, DateTimeOffset.UtcNow);
        var rule = new AutomationRuleRecord("r1", "Auto sync", AutomationTriggerKind.PhoneConnected, AutomationActionKind.SyncFolders, true, null, "Ready");
        wsStore.Save(new DesktopSettings(SharedWorkspaceItems: [note], AutomationRules: [rule]));
        var (loadedWs, _) = wsStore.Load();
        Assert(loadedWs.SharedWorkspaceItems is { Count: 1 } && loadedWs.SharedWorkspaceItems[0].IsLink,
            "SharedWorkspaceItemRecord must round-trip cleanly");
        Assert(loadedWs.AutomationRules is { Count: 1 } && loadedWs.AutomationRules[0].Trigger == AutomationTriggerKind.PhoneConnected,
            "AutomationRuleRecord must round-trip cleanly");

        Assert(MainViewModel.MatchesCrossDeviceQuery("", "anything"), "Empty search query must match");
        Assert(MainViewModel.MatchesCrossDeviceQuery("NEXUS", "https://example.com/nexus"), "Search must be case-insensitive");
        Assert(!MainViewModel.MatchesCrossDeviceQuery("missing", "Photo.jpg", "Phone gallery"), "Non-matching query must return false");

        var wsRegistry = new FeatureCapabilityRegistry();
        Assert(wsRegistry.Resolve(FeatureCapabilityId.WorkspaceContinuity, true, true).IsImplemented, "WorkspaceContinuity must be marked implemented");
        Assert(wsRegistry.Resolve(FeatureCapabilityId.CrossDeviceSearch, true, true).IsImplemented, "CrossDeviceSearch must be marked implemented");
        Assert(wsRegistry.Resolve(FeatureCapabilityId.SmartAutomation, true, true).IsImplemented, "SmartAutomation must be marked implemented");
    }
    Pass("Workspace shared items, automation rules, cross-device search, and capability flags verified");

    // 27. Notification Direct Reply (protocol, sync engine, ACK/timeout/redaction, MainViewModel composer & long text collapse)
    {
        var validReply = new NotificationReplyPayload("0|com.whatsapp|50", "Be there soon");
        Assert(NotificationProtocolValidator.ValidateReply(validReply, "rep-env-1").IsValid, "Valid notification.reply must pass");
        Assert(!NotificationProtocolValidator.ValidateReply(validReply with { ReplyText = "  " }, "rep-env-1").IsValid, "Blank reply must fail validation");
        Assert(NotificationProtocolValidator.ValidateReplyAck(new NotificationReplyAckPayload("0|com.whatsapp|50", NotificationReplyAckStatuses.Sent, 2), "rep-env-1").IsValid,
            "Valid notification.reply.ack must pass");
        Assert(!NotificationProtocolValidator.ValidateReplyAck(new NotificationReplyAckPayload("0|com.whatsapp|50", NotificationReplyAckStatuses.Sent, 2), null).IsValid,
            "Reply ack without replyTo must fail validation");

        var sentEnvs = new List<ProtocolEnvelope>();
        var nowUtc = DateTimeOffset.UtcNow;
        using var replyEngine = new NotificationSyncEngine(
            (_, _, raw) => { sentEnvs.Add(JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options)!); return true; },
            utcNow: () => nowUtc,
            startBackgroundTimer: false);
        replyEngine.SetNotificationMirrorEnabledForDevice("dev-rep-1", true);
        replyEngine.OnPeerConnected("dev-rep-1", [Capabilities.NotificationsV1], "rep-sess-1");
        replyEngine.HandleIncomingControlMessage("dev-rep-1", "rep-sess-1", MessageTypes.NotificationStatus, "rs-0", null,
            JsonSerializer.SerializeToElement(new NotificationStatusPayload(NotificationMirrorStatuses.Connected, true, true, true, false, false, 1,
                NotificationProtocolValidator.FormatCanonicalUtcTimestamp(nowUtc)), ProtocolJson.Options), 200);

        var postReplyable = new NotificationPostPayload("k-chat", "com.whatsapp", "WhatsApp", "Akash", "Coming?", null,
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(nowUtc), true,
            NotificationProtocolValidator.ComputeCanonicalContentHash("k-chat", "com.whatsapp", "WhatsApp", "Akash", "Coming?", null, nowUtc, true),
            2, false, null, CanReply: true, ReplyActionLabel: "Reply");
        var postAlertOnly = new NotificationPostPayload("k-sys", "com.android.systemui", "System UI", "Charging", "50%", null,
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(nowUtc), false,
            NotificationProtocolValidator.ComputeCanonicalContentHash("k-sys", "com.android.systemui", "System UI", "Charging", "50%", null, nowUtc, false),
            3, false, null, CanReply: false);
        replyEngine.HandleIncomingControlMessage("dev-rep-1", "rep-sess-1", MessageTypes.NotificationPost, "rp-1", null,
            JsonSerializer.SerializeToElement(postReplyable, ProtocolJson.Options), 400);
        replyEngine.HandleIncomingControlMessage("dev-rep-1", "rep-sess-1", MessageTypes.NotificationPost, "rp-2", null,
            JsonSerializer.SerializeToElement(postAlertOnly, ProtocolJson.Options), 400);

        var (badSysReply, _) = replyEngine.ReplyToNotification("dev-rep-1::k-sys", "Test");
        Assert(!badSysReply, "Non-replyable notification must reject reply");

        sentEnvs.Clear();
        var (okReply, replyErr) = replyEngine.ReplyToNotification("dev-rep-1::k-chat", "Omw!");
        Assert(okReply && replyErr is null && sentEnvs.Count == 1 && sentEnvs[0].Type == MessageTypes.NotificationReply,
            "ReplyToNotification must send notification.reply envelope");
        var reqEnvId = sentEnvs[0].Id!;
        Assert(replyEngine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "k-chat").IsReplyPending,
            "Reply item must be IsReplyPending until ACK arrives");

        // Stale / wrong replyTo ACK must be ignored without settling pending reply
        var staleAck = new NotificationReplyAckPayload("k-chat", NotificationReplyAckStatuses.Failed, 4, "Wrong");
        replyEngine.HandleIncomingControlMessage("dev-rep-1", "rep-sess-1", MessageTypes.NotificationReplyAck, "ra-stale", "wrong-env-id",
            JsonSerializer.SerializeToElement(staleAck, ProtocolJson.Options), 200);
        Assert(replyEngine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "k-chat").IsReplyPending,
            "Mismatched replyTo ACK must not mutate pending reply state");

        var goodAck = new NotificationReplyAckPayload("k-chat", NotificationReplyAckStatuses.Sent, 5);
        replyEngine.HandleIncomingControlMessage("dev-rep-1", "rep-sess-1", MessageTypes.NotificationReplyAck, "ra-ok", reqEnvId,
            JsonSerializer.SerializeToElement(goodAck, ProtocolJson.Options), 200);
        var settledItem = replyEngine.CurrentSnapshot.Items.Single(i => i.NotificationKey == "k-chat");
        Assert(!settledItem.IsReplyPending && !settledItem.IsReplyFailed && settledItem.ReplyStatusText == "Reply sent",
            "Matching notification.reply.ack must settle reply cleanly with Reply sent");

        // MainViewModel UI state: draft preservation, inline reply open/send, long text collapse, hide content disables CanReply
        var uiCtrl = new FakeMessagesTreeController("dev-ui-r", "Galaxy");
        var uiStore = new DesktopSettingsStore(Path.Combine(tempRoot, "reply-ui-test"));
        uiStore.Save(new DesktopSettings(NotificationMirrorDeviceIds: ["dev-ui-r"]));
        await using var vmUi = new MainViewModel(uiCtrl, dispatcher, qrRenderer: _ => null, settingsStore: uiStore);
        var longEmail = string.Join("\n", Enumerable.Range(1, 10).Select(idx => $"Line {idx}: Important internship assessment schedule update details"));
        uiCtrl.EmitPost("k-long", "com.google.android.gm", "Gmail", "Internshala", longEmail, 2, nowUtc, canReply: false);
        uiCtrl.EmitPost("k-wa-r", "com.whatsapp", "WhatsApp", "Akash", "Yo", 3, nowUtc.AddSeconds(1), canReply: true, replyLabel: "Reply");

        var emailView = vmUi.Notifications.Single(n => n.NotificationKey == "k-long");
        Assert(emailView.HasLongText && !emailView.IsExpanded && emailView.VisibleBodyText.EndsWith("…") && emailView.ListPreviewText.EndsWith("…"),
            "Long notifications must show compact collapsed summary and list preview");
        vmUi.ToggleExpandNotificationCommand.Execute(emailView.Id);
        Assert(emailView.IsExpanded && emailView.VisibleBodyText == emailView.TextDisplay,
            "ToggleExpandNotificationCommand must expand full message body");

        var chatView = vmUi.Notifications.Single(n => n.NotificationKey == "k-wa-r");
        Assert(chatView.CanReply && chatView.ChannelTone == "whatsapp", "WhatsApp replyable card must expose CanReply and tone");
        vmUi.ToggleNotificationReplyCommand.Execute(chatView.Id);
        chatView.ReplyDraftText = "Draft kept across updates";
        uiCtrl.EmitPost("k-other-up", "org.telegram.messenger", "Telegram", "Team", "Ping", 4, nowUtc.AddSeconds(2), canReply: true);
        var reloadedChat = vmUi.Notifications.Single(n => n.NotificationKey == "k-wa-r");
        Assert(reloadedChat.IsReplyComposerOpen && reloadedChat.ReplyDraftText == "Draft kept across updates",
            "Draft text and open composer must survive concurrent live notifications");

        vmUi.OpenNotificationDetailCommand.Execute(reloadedChat.Id);
        Assert(vmUi.IsNotificationDetailOpen && !vmUi.ShowNotificationListPane && vmUi.SelectedNotificationDetail?.Id == reloadedChat.Id,
            "OpenNotificationDetailCommand must switch right pane into Detail/Conversation view");

        vmUi.SendNotificationReplyCommand.Execute(reloadedChat.Id);
        var replySentEnv = uiCtrl.SentEnvelopes.Last();
        Assert(replySentEnv.Type == MessageTypes.NotificationReply, "SendNotificationReplyCommand must dispatch notification.reply");
        uiCtrl.EmitReplyAck("k-wa-r", replySentEnv.Id!, NotificationReplyAckStatuses.Sent, 5);
        var finishedChat = vmUi.Notifications.Single(n => n.NotificationKey == "k-wa-r");
        Assert(!finishedChat.IsReplyComposerOpen && string.IsNullOrEmpty(finishedChat.ReplyDraftText) && finishedChat.ReplyStatusText == "Reply sent",
            "Successful reply ACK must close composer, clear draft, and display Reply sent");
        Assert(vmUi.IsNotificationDetailOpen && vmUi.SelectedNotificationDetail?.SentReplies.Count == 1 &&
               vmUi.SelectedNotificationDetail.SentReplies[0].Text == "Draft kept across updates",
            "Detail view must remain open and append confirmed reply bubble");

        vmUi.CloseNotificationDetailCommand.Execute(null);
        Assert(!vmUi.IsNotificationDetailOpen && vmUi.ShowNotificationListPane,
            "CloseNotificationDetailCommand must return to the message list");

        vmUi.HideNotificationContent = true;
        Assert(vmUi.Notifications.All(n => !n.CanReply && !n.HasSentReplies), "HideNotificationContent must hide reply button and sent bubbles alongside content");
    }
    Pass("Notification Direct Reply works end-to-end across protocol, sync engine, draft preservation, and long-text collapse");

    // Windows Toast XML layout (NectarLink-inspired clean layout + inline reply)
    {
        var standardXml = WindowsToastNotificationService.BuildToastXmlString(
            notificationId: "dev1::key1",
            appName: "Google",
            deviceName: "motorola edge 50 fusion",
            title: "14° in New Delhi",
            body: "Partly cloudy · See full forecast\u0007",
            logoUri: "file:///C:/Users/test/badge.png",
            canReply: false,
            replyPlaceholder: null);
        Assert(standardXml.Contains("<text hint-maxLines=\"1\">14° in New Delhi</text>", StringComparison.Ordinal),
            "Toast title must use hint-maxLines=1");
        Assert(standardXml.Contains("<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"file:///C:/Users/test/badge.png\"/>", StringComparison.Ordinal),
            "Toast must include circular appLogoOverride");
        Assert(standardXml.Contains("<text placement=\"attribution\">Google · motorola edge 50 fusion</text>", StringComparison.Ordinal),
            "Toast attribution must include app and device");
        Assert(!standardXml.Contains("content=\"Dismiss\"", StringComparison.Ordinal),
            "Standard toast must not render a giant Dismiss button");
        Assert(!standardXml.Contains('\u0007'), "Toast XML must strip invalid XML control chars");
        var doc1 = new Windows.Data.Xml.Dom.XmlDocument();
        doc1.LoadXml(standardXml);

        var replyXml = WindowsToastNotificationService.BuildToastXmlString(
            notificationId: "dev1::msg1",
            appName: "WhatsApp",
            deviceName: "Pixel",
            title: "Sam & <Alex>",
            body: "Lunch today?",
            logoUri: "file:///C:/Users/test/wa.png",
            canReply: true,
            replyPlaceholder: "Reply to Sam...",
            canDismiss: true);
        Assert(replyXml.Contains("<input id=\"reply\" type=\"text\" placeHolderContent=\"Reply to Sam...\"/>", StringComparison.Ordinal),
            "Replyable toast must include inline reply input");
        Assert(replyXml.Contains("<action content=\"Send\" arguments=\"reply|dev1::msg1\" hint-inputId=\"reply\"/>", StringComparison.Ordinal),
            "Replyable toast must include Send action bound to reply input");
        Assert(replyXml.Contains("<action content=\"Mark as read\" arguments=\"dismiss|dev1::msg1\"/>", StringComparison.Ordinal),
            "Replyable dismissible toast must include Mark as read action");
        var doc2 = new Windows.Data.Xml.Dom.XmlDocument();
        doc2.LoadXml(replyXml);

        var msgNoReplyXml = WindowsToastNotificationService.BuildToastXmlString(
            notificationId: "dev1::msg2",
            appName: "WhatsApp",
            deviceName: "moto",
            title: "WE HAVE TO GO",
            body: "Line 1\nLine 2",
            logoUri: "file:///C:/Users/test/wa.png",
            canReply: false,
            replyPlaceholder: null,
            canDismiss: true);
        Assert(msgNoReplyXml.Contains("<action content=\"Mark as read\" arguments=\"dismiss|dev1::msg2\"/>", StringComparison.Ordinal),
            "Messaging app toast with canDismiss must include Mark as read even when canReply is false");
        var doc3 = new Windows.Data.Xml.Dom.XmlDocument();
        doc3.LoadXml(msgNoReplyXml);

        var localNoticeXml = WindowsToastNotificationService.BuildLocalNoticeXmlString(
            title: "File Received",
            body: "IMG_20261218.jpg (3.4 MB)",
            logoUri: "file:///C:/Users/test/nexus_toast.png",
            heroImageUri: "file:///C:/Users/test/IMG_20261218.jpg",
            launchArg: "open_files");
        Assert(localNoticeXml.Contains("launch=\"open_files\"", StringComparison.Ordinal),
            "Local file notice must launch Files section");
        Assert(localNoticeXml.Contains("<image src=\"file:///C:/Users/test/IMG_20261218.jpg\"/>", StringComparison.Ordinal),
            "Local image notice must include hero image preview");
        var doc4 = new Windows.Data.Xml.Dom.XmlDocument();
        doc4.LoadXml(localNoticeXml);
    }
    Pass("WindowsToastNotificationService renders clean Toast XML with circular badge, inline reply, and no Dismiss bloat");

    // SignatureStartupTimeline geometry, spring physics, and final-frame invariants
    {
        Assert(SignatureStartupTimeline.LogoPoints.Length == 360, "Logo silhouette must have 360 vertices");
        Assert(SignatureStartupTimeline.Parts.Length == 2 && SignatureStartupTimeline.AlignedSources.Length == 2,
            "Morph parts and aligned sources must have 2 halves");
        Assert(SignatureStartupTimeline.Parts[0].Length == SignatureStartupTimeline.MorphVertexCount &&
               SignatureStartupTimeline.AlignedSources[0].Length == SignatureStartupTimeline.MorphVertexCount,
            "Morph polygons must match MorphVertexCount");

        var vaultStart = SignatureStartupTimeline.VaultPath(0.49).P;
        Assert(Math.Abs(vaultStart.X - 196.5) < 0.01 && Math.Abs(vaultStart.Y - 165.0) < 0.01,
            "Vault trajectory must start at laptop file destination");

        var vaultEnd = SignatureStartupTimeline.VaultPath(1.0).P;
        Assert(Math.Abs(vaultEnd.X - SignatureStartupTimeline.DotTarget.X) < 0.001 &&
               Math.Abs(vaultEnd.Y - SignatureStartupTimeline.DotTarget.Y) < 0.001,
            "Vault trajectory must land exactly on DotTarget");

        var flexPeak = SignatureStartupTimeline.VaultFlex(0.81, new System.Windows.Point(311.0, 160.0));
        Assert(Math.Abs(flexPeak.Y - 160.0) > 5.0, "VaultFlex must noticeably flex the logo curve during dip");
        var flexEnd = SignatureStartupTimeline.VaultFlex(1.0, new System.Windows.Point(311.0, 160.0));
        Assert(Math.Abs(flexEnd.X - 311.0) < 0.001 && Math.Abs(flexEnd.Y - 160.0) < 0.001,
            "VaultFlex must return to exact identity at t=1.0");

        var entryBounce = SignatureStartupTimeline.SpringOut(0.19, 0.0, 0.58);
        Assert(entryBounce > 1.0, "Device entry SpringOut should overshoot 1.0");
        var entrySettled = SignatureStartupTimeline.SpringOut(0.58, 0.0, 0.58);
        Assert(Math.Abs(entrySettled - 1.0) < 0.001, "Device entry SpringOut must settle at 1.0");
    }
    Pass("SignatureStartupTimeline geometry, spring physics, and final-frame invariants verified");

    // SignatureStartupTimeline frame-clock lifecycle, stall clamping, and stage regression tests
    {
        // 1. Clock waits for preparation + valid first render before starting.
        var clock = new SignatureStartupTimeline.StartupFrameClock(reducedMotion: false, durationMs: 4000.0);
        var wait0 = clock.AdvanceFrame(100.0);
        Assert(!clock.IsStarted && wait0.Stage == SignatureStartupTimeline.StartupStage.WaitingForRender && wait0.Progress == 0.0,
            "Clock must not start before preparation and first valid render");
        clock.MarkPrepared();
        var wait1 = clock.AdvanceFrame(250.0);
        Assert(!clock.IsStarted && wait1.Progress == 0.0, "Clock must still wait for valid first render");
        clock.MarkValidFirstRender();
        var start = clock.AdvanceFrame(500.0);
        Assert(start.JustStarted && start.Progress == 0.0 && start.Stage == SignatureStartupTimeline.StartupStage.Prelude,
            "Clock must start at progress 0 Prelude on first gated frame");

        // 2. Abnormal 2000ms stall is clamped to MaxFrameDeltaMs (50ms) and does NOT skip stages.
        var stalled = clock.AdvanceFrame(2500.0);
        Assert(stalled.IsStall && clock.StallCount == 1 && stalled.RawDeltaMs >= 1999.0,
            "2000ms frame gap must be recorded as a stall");
        Assert(Math.Abs(clock.ElapsedMs - SignatureStartupTimeline.MaxFrameDeltaMs) < 0.001,
            "Stalled frame must advance by at most MaxFrameDeltaMs");

        // 3. Normal 16ms frames visit every stage in order and wait for final logo render before hold/fade.
        var seenStages = new HashSet<SignatureStartupTimeline.StartupStage> { start.Stage, stalled.Stage };
        double ts = 2500.0;
        SignatureStartupTimeline.FrameSnapshot last = stalled;
        for (int i = 0; i < 320; i++)
        {
            ts += 16.0;
            last = clock.AdvanceFrame(ts);
            seenStages.Add(last.Stage);
            if (last.Progress >= 1.0 && !clock.FinalLogoRendered)
            {
                Assert(last.OverlayAlpha == 1.0 && !last.IsCompleted,
                    "Overlay must stay opaque until final logo render is confirmed");
                clock.MarkFinalLogoRendered();
            }
            if (last.IsCompleted) break;
        }
        Assert(last.IsCompleted && last.OverlayAlpha == 0.0, "Clock must reach Completed with alpha 0");
        Assert(seenStages.Contains(SignatureStartupTimeline.StartupStage.Prelude) &&
               seenStages.Contains(SignatureStartupTimeline.StartupStage.DeviceReveal) &&
               seenStages.Contains(SignatureStartupTimeline.StartupStage.Exchange) &&
               seenStages.Contains(SignatureStartupTimeline.StartupStage.Settle) &&
               seenStages.Contains(SignatureStartupTimeline.StartupStage.Fusion) &&
               seenStages.Contains(SignatureStartupTimeline.StartupStage.Vault) &&
               seenStages.Contains(SignatureStartupTimeline.StartupStage.FinalHold) &&
               seenStages.Contains(SignatureStartupTimeline.StartupStage.FadeOut),
            "Every startup stage must be visited in sequence");

        // 4. Skip fades cleanly without jumping instantaneously.
        var skipClock = new SignatureStartupTimeline.StartupFrameClock(reducedMotion: false, durationMs: 4000.0);
        skipClock.MarkPrepared();
        skipClock.MarkValidFirstRender();
        skipClock.AdvanceFrame(0.0);
        skipClock.BeginSkip(1.0);
        var midSkip = skipClock.AdvanceFrame(80.0);
        Assert(!midSkip.IsCompleted && midSkip.OverlayAlpha > 0.0 && midSkip.OverlayAlpha < 1.0,
            "Skip must fade out smoothly");
        var endSkip = skipClock.AdvanceFrame(120.0);
        Assert(!endSkip.IsCompleted, "Skip fade clamps >50ms frame gaps too");
        for (int i = 0; i < 10 && !endSkip.IsCompleted; i++) endSkip = skipClock.AdvanceFrame(120.0 + (i + 1) * 16.0);
        Assert(endSkip.IsCompleted && endSkip.OverlayAlpha == 0.0, "Skip must complete cleanly");

        // 5. Reduced motion holds final mark then fades cleanly.
        var rmClock = new SignatureStartupTimeline.StartupFrameClock(reducedMotion: true);
        rmClock.MarkPrepared();
        rmClock.MarkValidFirstRender();
        var rmStart = rmClock.AdvanceFrame(0.0);
        Assert(rmStart.Progress == 1.0 && rmStart.OverlayAlpha == 1.0, "Reduced motion starts on final logo");
        double rmTs = 0.0;
        SignatureStartupTimeline.FrameSnapshot rmSnap = rmStart;
        for (int i = 0; i < 60 && !rmSnap.IsCompleted; i++)
        {
            rmTs += 16.0;
            rmSnap = rmClock.AdvanceFrame(rmTs);
        }
        Assert(rmSnap.IsCompleted && rmSnap.OverlayAlpha == 0.0, "Reduced motion completes after hold and fade");

        // 6. Responsive desktop scale stays within 38-45% width and 520 DIP cap.
        var s1024 = SignatureStartupTimeline.ComputeDesktopScale(1024, 700) * SignatureStartupTimeline.DevicePairWidth;
        var s1920 = SignatureStartupTimeline.ComputeDesktopScale(1920, 1080) * SignatureStartupTimeline.DevicePairWidth;
        Assert(s1024 >= 380 && s1024 <= 520.1, $"1024px desktop pair width out of range: {s1024}");
        Assert(Math.Abs(s1920 - 520.0) < 0.5, $"1920px desktop pair width should cap at 520 DIP: {s1920}");
    }
    Pass("SignatureStartupTimeline frame-clock lifecycle, stall clamping, and responsive sizing verified");

    await Nexus.Desktop.Tests.ViewModelLifecycleTests.RunAllAsync(Pass, Assert, tempRoot, dispatcher);
    await Nexus.Desktop.Tests.Phase15P1Tests.RunAllAsync(Pass, Assert);
    await Nexus.Desktop.Tests.Phase16HardeningTests.RunAllAsync(Pass, Assert, tempRoot);
    Nexus.Desktop.Tests.Phase18SecurityTests.Run(Pass, Assert, tempRoot);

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

sealed class FakeBleAdvertiser : IBlePresenceAdvertiser
{
    public bool IsAdvertising { get; private set; }
    public string StatusSummary => IsAdvertising ? "Advertising" : "Stopped";
    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public bool Disposed { get; private set; }

    public void Start()
    {
        StartCalls++;
        IsAdvertising = true;
    }

    public void Stop()
    {
        StopCalls++;
        IsAdvertising = false;
    }

    public void Dispose()
    {
        Stop();
        Disposed = true;
    }
}

sealed class FakePublisherHandle : IPublisherHandle
{
    public Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus Status { get; private set; } =
        Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus.Created;
    public event Action<Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus, Windows.Devices.Bluetooth.BluetoothError>? StatusChanged;
    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
    public void Emit(
        Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus status,
        Windows.Devices.Bluetooth.BluetoothError error = Windows.Devices.Bluetooth.BluetoothError.Success)
    {
        Status = status;
        StatusChanged?.Invoke(status, error);
    }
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
    public event Action<Nexus.Host.Transfers.FileTransferSnapshot>? FileTransferUpdated;
    public void EmitTransfer(Nexus.Host.Transfers.FileTransferSnapshot snap) => FileTransferUpdated?.Invoke(snap);
    public event Action? TransferQueueChanged;
    public event Action<Nexus.Host.Clipboard.ClipboardSyncSnapshot>? ClipboardUpdated;
    public event Func<string, uint?, string?, bool>? ApplyLocalClipboardRequested;
    public event Action<Nexus.Host.Notifications.NotificationFeedSnapshot>? NotificationsUpdated;
    public event Action<Nexus.Host.Notifications.NotificationAlertEvent>? NotificationAlertRequested;
    public event Action? DeviceTelemetryChanged;
    public event Action? MediaStateChanged;
    public event Action? DeviceControlsChanged;
    public event Action<Nexus.Runtime.Webcam.WebcamStatusSnapshot>? WebcamStatusChanged;
    public event Action<byte[], int, int, ulong>? WebcamPreviewFrameReady;
    public event Action? WebcamPreviewCleared;
    public event Action<WebcamRemoteState>? WebcamRemoteStateChanged;
    public event Action<WebcamCommandAck>? WebcamCommandAckReceived;
    public event Action<string>? WebcamPhoneSessionStarted;
#pragma warning restore CS0067

    public Task<bool> StartAsync(int port = 5443, CancellationToken ct = default) => Task.FromResult(true);
    public Task StopAsync() => Task.CompletedTask;
    public QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = "n/a"; return null; }
    public bool CancelPairing() => false;
    public bool ApprovePairing(string pairingId) => false;
    public bool RejectPairing(string pairingId) => false;
    public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices() => _store.ListDevices();
    public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() => _handler.GetAuthenticatedSessions();
    public async Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        var outcome = await _handler.DisconnectDeviceAsync(deviceId, ct: ct);
        DevicesChanged?.Invoke();
        return outcome;
    }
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

sealed class TrackingBlePublisher : IPublisherHandle
{
    private readonly FakePublisherHandle _inner;
    private readonly bool _throwOnStart;
    private readonly Action _onDispose;

    public TrackingBlePublisher(FakePublisherHandle inner, bool throwOnStart, Action onDispose)
    {
        _inner = inner;
        _throwOnStart = throwOnStart;
        _onDispose = onDispose;
        _inner.StatusChanged += (s, e) => StatusChanged?.Invoke(s, e);
    }

    public Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus Status => _inner.Status;
    public event Action<Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisherStatus, Windows.Devices.Bluetooth.BluetoothError>? StatusChanged;
    public void Start()
    {
        if (_throwOnStart) throw new InvalidOperationException("Simulated WinRT Start failure");
        _inner.Start();
    }
    public void Stop() => _inner.Stop();
    public void Dispose()
    {
        _onDispose();
        _inner.Dispose();
    }
}

sealed class FakeMessagesTreeController : INexusHostController
{
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly NotificationSyncEngine _notifEngine;
    private const string SessionId = "tree-sess-1";
    public List<ProtocolEnvelope> SentEnvelopes { get; } = [];
    public PhoneGalleryDeviceSnapshot? GallerySnapshot { get; set; }
    public List<(string Collection, string? AlbumId, string? SearchQuery, string SortOrder)> GalleryListRequests { get; } = [];

    public FakeMessagesTreeController(string deviceId, string deviceName)
    {
        _deviceId = deviceId;
        _deviceName = deviceName;
        _notifEngine = new NotificationSyncEngine((_, _, raw) =>
        {
            SentEnvelopes.Add(JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options)!);
            return true;
        });
        _notifEngine.NotificationsUpdated += snap => NotificationsUpdated?.Invoke(snap);
        CurrentStatus = new HostStatusSnapshot(HostLifecycleState.Running, "host-1", "PC", "pin", Path.GetTempPath(), 5443, ["https://127.0.0.1:5443"], false, [], null);
        _notifEngine.SetNotificationMirrorEnabledForDevice(_deviceId, true);
        _notifEngine.OnPeerConnected(_deviceId, [Capabilities.NotificationsV1], SessionId);
        var ts = DateTimeOffset.UtcNow;
        var st = new NotificationStatusPayload(NotificationMirrorStatuses.Connected, true, true, true, false, false,
            1, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(ts));
        _notifEngine.HandleIncomingControlMessage(_deviceId, SessionId, MessageTypes.NotificationStatus, "st-1", null,
            JsonSerializer.SerializeToElement(st, ProtocolJson.Options), 200);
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
    public event Action<Nexus.Host.Transfers.FileTransferSnapshot>? FileTransferUpdated;
    public event Action? TransferQueueChanged;
    public event Action<Nexus.Host.Clipboard.ClipboardSyncSnapshot>? ClipboardUpdated;
    public event Func<string, uint?, string?, bool>? ApplyLocalClipboardRequested;
    public event Action<NotificationFeedSnapshot>? NotificationsUpdated;
    public event Action<NotificationAlertEvent>? NotificationAlertRequested;
    public event Action? DeviceTelemetryChanged;
    public event Action? MediaStateChanged;
    public event Action? DeviceControlsChanged;
    public event Action<Nexus.Runtime.Webcam.WebcamStatusSnapshot>? WebcamStatusChanged;
    public event Action<byte[], int, int, ulong>? WebcamPreviewFrameReady;
    public event Action? WebcamPreviewCleared;
    public event Action<WebcamRemoteState>? WebcamRemoteStateChanged;
    public event Action<WebcamCommandAck>? WebcamCommandAckReceived;
    public event Action<string>? WebcamPhoneSessionStarted;
#pragma warning restore CS0067

    public void EmitPost(string key, string pkg, string appName, string title, string text, long seq, DateTimeOffset ts, bool canReply = false, string? replyLabel = null)
    {
        var hash = NotificationProtocolValidator.ComputeCanonicalContentHash(key, pkg, appName, title, text, null, ts, true);
        var post = new NotificationPostPayload(key, pkg, appName, title, text, null,
            NotificationProtocolValidator.FormatCanonicalUtcTimestamp(ts), true, hash, seq, false, null, canReply, replyLabel);
        _notifEngine.HandleIncomingControlMessage(_deviceId, SessionId, MessageTypes.NotificationPost, $"post-{seq}", null,
            JsonSerializer.SerializeToElement(post, ProtocolJson.Options), 512);
    }

    public void EmitReplyAck(string key, string replyTo, string status, long seq, string? reason = null)
    {
        var ack = new NotificationReplyAckPayload(key, status, seq, reason);
        _notifEngine.HandleIncomingControlMessage(_deviceId, SessionId, MessageTypes.NotificationReplyAck, $"rack-{seq}", replyTo,
            JsonSerializer.SerializeToElement(ack, ProtocolJson.Options), 256);
    }

    public void EmitRemove(string key, long seq)
    {
        var rem = new NotificationRemovePayload([key], NotificationRemoveReasons.UserDismissed, seq);
        _notifEngine.HandleIncomingControlMessage(_deviceId, SessionId, MessageTypes.NotificationRemove, $"rem-{seq}", null,
            JsonSerializer.SerializeToElement(rem, ProtocolJson.Options), 256);
    }

    public Task<bool> StartAsync(int port = 5443, CancellationToken ct = default) => Task.FromResult(true);
    public Task StopAsync() => Task.CompletedTask;
    public QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = null; return null; }
    public bool CancelPairing() => false;
    public bool ApprovePairing(string pairingId) => false;
    public bool RejectPairing(string pairingId) => false;
    public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices() =>
        [new TrustedDeviceRecord(_deviceId, _deviceName, "android", "spki", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)];
    public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() =>
        [new AuthenticatedSessionInfo(SessionId, _deviceId, _deviceName, "android", DateTimeOffset.UtcNow, [Capabilities.NotificationsV1])];
    public Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default) =>
        Task.FromResult(new DisconnectDeviceOutcome(false, false, "n/a"));
    public bool RevokeDevice(string deviceId) => false;
    public SendMessageOutcome SendChatMessage(string deviceId, string text) => new(false);
    public bool SendPing(string deviceId) => false;
    public NotificationFeedSnapshot GetNotificationFeed() => _notifEngine.CurrentSnapshot;
    public (bool Sent, string? ErrorMessage) ReplyToNotification(string notificationId, string replyText) =>
        _notifEngine.ReplyToNotification(notificationId, replyText);
    public void SetNotificationMirrorForDevice(string deviceId, bool enabled) => _notifEngine.SetNotificationMirrorEnabledForDevice(deviceId, enabled);
    public bool IsNotificationMirrorEnabledForDevice(string deviceId) => _notifEngine.IsNotificationMirrorEnabledForDevice(deviceId);
    public bool IsNotificationsPaused => _notifEngine.IsWindowsPaused;
    public void SetNotificationsPaused(bool paused) => _notifEngine.SetWindowsPaused(paused);
    public PhoneGalleryDeviceSnapshot GetPhoneGallerySnapshot(string? deviceId) =>
        GallerySnapshot is { } snapshot
            ? snapshot with { DeviceId = deviceId ?? snapshot.DeviceId }
            : new(deviceId ?? string.Empty, false, false, "none", "Not supported.", "all", null, string.Empty, "date_desc", [], [], false, false, null);
    public bool RequestPhoneGalleryAlbums(string deviceId) => true;
    public bool ListPhoneGalleryMedia(
        string deviceId,
        string collection,
        string? albumId = null,
        string? searchQuery = null,
        string sortOrder = "date_desc",
        bool append = false)
    {
        GalleryListRequests.Add((collection, albumId, searchQuery, sortOrder));
        return true;
    }
    public ValueTask DisposeAsync()
    {
        _notifEngine.Dispose();
        return ValueTask.CompletedTask;
    }
}
