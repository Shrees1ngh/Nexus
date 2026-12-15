using System.IO;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Desktop.Controls;
using Nexus.Desktop.Services;
using Nexus.Desktop.ViewModels;
using Nexus.Host.Notifications;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Host.Telemetry;
using Nexus.Host.Transport;
using Nexus.Runtime;
using Nexus.Runtime.Controls;
using Nexus.Runtime.Media;
using Nexus.Runtime.Webcam;

internal static class DeviceControlsEngineTests
{
    public static async Task RunAllAsync(
        string tempRoot,
        IUiDispatcher dispatcher,
        Action<string> pass,
        Action<bool, string> assert)
    {
        // 1. DeviceControlsEngine unit tests: default opt-out, peer isolation, pending cap, ack race, 5s timeout, rate limit, disconnect, revoke
        {
            var now = DateTimeOffset.Parse("2026-12-15T08:30:00Z");
            var sent = new List<(string DeviceId, string SessionId, string RawJson)>();
            using var engine = new DeviceControlsEngine(
                sendRawEnvelope: (dev, sess, json) =>
                {
                    sent.Add((dev, sess, json));
                    return true;
                },
                utcNow: () => now,
                enableBackgroundTimeoutTimer: false);

            const string devA = "android-ctrl-a";
            const string devB = "android-ctrl-b";
            engine.OnPeerConnected(devA, [Capabilities.DeviceControlsV1], "sess-c-a1");
            engine.OnPeerConnected(devB, [Capabilities.DeviceControlsV1], "sess-c-b1");

            assert(!engine.IsDeviceControlsEnabledForDevice(devA), "Phone controls must default to opt-in false");
            var disabledCmd = engine.SendCommand(devA, DeviceControlTargets.Torch, DeviceControlActions.Toggle);
            assert(!disabledCmd.Sent && disabledCmd.ErrorMessage!.Contains("Enable Phone controls", StringComparison.Ordinal),
                "Command while Windows setting disabled must be blocked");

            engine.SetDeviceControlsEnabledForDevice(devA, true);
            assert(sent.Any(s => s.DeviceId == devA && s.RawJson.Contains(DeviceControlsRequestReasons.UserEnabled, StringComparison.Ordinal)),
                "Enabling Phone controls while connected must request initial state");

            void DeliverStatus(string dev, string sess, long seq, string status = DeviceControlsSharingStatuses.Enabled, bool writeSettings = true, bool dndAccess = true)
            {
                var p = new DeviceControlsStatusPayload(seq, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now), status, writeSettings, dndAccess, DeviceControlsStatusReasons.SessionStart);
                engine.HandleIncomingControlMessage(dev, sess, MessageTypes.DeviceControlsStatus, $"st-{seq}", null, JsonSerializer.SerializeToElement(p, ProtocolJson.Options), 256);
            }

            void DeliverState(string dev, string sess, long seq, int vol, int bright, bool torchOn, string ring = DeviceRingModes.Normal)
            {
                var p = new DeviceControlsStatePayload(seq, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now), vol, 15, false, bright, false, true, DeviceAudioRoutes.Speaker, false, false, true, true, true, torchOn, ring);
                engine.HandleIncomingControlMessage(dev, sess, MessageTypes.DeviceControlsState, $"state-{seq}", null, JsonSerializer.SerializeToElement(p, ProtocolJson.Options), 512);
            }

            DeliverStatus(devA, "sess-c-a1", 1);
            DeliverState(devA, "sess-c-a1", 2, vol: 9, bright: 65, torchOn: false);
            assert(engine.GetSnapshot(devA)?.LatestState?.MediaVolume == 9, "Device A volume captured");
            assert(engine.GetSnapshot(devB)?.LatestState is null, "Device B remains isolated");

            // Replay / stale session guard
            DeliverState(devA, "sess-c-a1", 1, vol: 1, bright: 10, torchOn: true);
            assert(engine.GetSnapshot(devA)?.LatestState?.MediaVolume == 9, "Stale sequence must be ignored");
            DeliverState(devA, "sess-wrong", 3, vol: 1, bright: 10, torchOn: true);
            assert(engine.GetSnapshot(devA)?.LatestState?.MediaVolume == 9, "Wrong sessionId state must be ignored");

            // Pending cap (8 max) + replyTo ack correlation
            sent.Clear();
            var ids = new List<string>();
            for (int i = 0; i < DeviceControlsEngine.MaxPendingCommandsPerDevice; i++)
            {
                var res = engine.SendCommand(devA, DeviceControlTargets.Torch, DeviceControlActions.Toggle);
                assert(res.Sent, $"Pending command {i + 1} within cap must succeed");
                var env = JsonSerializer.Deserialize<ProtocolEnvelope>(sent.Last().RawJson, ProtocolJson.Options)!;
                ids.Add(env.Id);
            }
            var ninth = engine.SendCommand(devA, DeviceControlTargets.Torch, DeviceControlActions.Toggle);
            assert(!ninth.Sent && engine.GetSnapshot(devA)?.PendingCommandCount == DeviceControlsEngine.MaxPendingCommandsPerDevice,
                "9th concurrent command beyond cap 8 must be rejected");

            // Unrelated replyTo does not clear pending command
            var ackWrong = new DeviceControlsCommandAckPayload(3, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now), DeviceControlTargets.Torch, DeviceControlAckStatuses.Executed);
            engine.HandleIncomingControlMessage(devA, "sess-c-a1", MessageTypes.DeviceControlsCommandAck, "ack-wrong", "unknown-id", JsonSerializer.SerializeToElement(ackWrong, ProtocolJson.Options), 256);
            assert(engine.GetSnapshot(devA)?.PendingCommandCount == DeviceControlsEngine.MaxPendingCommandsPerDevice, "Unknown replyTo ack must be ignored");

            // Ack for ids[0] clears only ids[0] (strictly monotonic next sequence = 4)
            var ack0 = ackWrong with { SequenceNumber = 4 };
            engine.HandleIncomingControlMessage(devA, "sess-c-a1", MessageTypes.DeviceControlsCommandAck, "ack-0", ids[0], JsonSerializer.SerializeToElement(ack0, ProtocolJson.Options), 256);
            assert(engine.GetSnapshot(devA)?.PendingCommandCount == DeviceControlsEngine.MaxPendingCommandsPerDevice - 1, "Matching replyTo ack must clear pending slot");

            // Timeout sweep after +6s expires remaining pending commands & surfaces timeout feedback
            now = now.AddSeconds(6);
            engine.SweepExpiredPendingCommands();
            var afterTimeout = engine.GetSnapshot(devA)!;
            assert(afterTimeout.PendingCommandCount == 0 && afterTimeout.LastCommandFeedback is { IsError: true, Target: DeviceControlTargets.Torch },
                "Expired pending commands must clear and report timeout error");

            // Remote disable clears state immediately
            DeliverStatus(devA, "sess-c-a1", 5, DeviceControlsSharingStatuses.Disabled);
            assert(engine.GetSnapshot(devA)?.LatestState is null, "Remote sharing disable must clear phone control state");

            // Revocation disables opt-in and wipes peer state
            engine.RevokePeer(devA);
            assert(!engine.IsDeviceControlsEnabledForDevice(devA) && engine.GetSnapshot(devA) is null, "RevokePeer must disable opt-in and wipe RAM state");
        }
        pass("DeviceControlsEngine opt-out, isolation, ack correlation, pending cap, timeout, and revocation");

        // 2. MainViewModel + DesktopSettingsStore Phone Controls binding, 120ms slider debounce, and persistence
        {
            var settingsDir = Path.Combine(tempRoot, "devctrl-vm-dir");
            var store = new DesktopSettingsStore(settingsDir);
            var ctrl = new FakeDeviceControlsController("android-ctrl-vm", "Pixel 9 Pro");
            await using var vm = new MainViewModel(ctrl, dispatcher, qrRenderer: _ => null, settingsStore: store);

            assert(!vm.DeviceControlsForSelectedDevice, "DesktopSettings phone controls must default to false");
            assert(!vm.CanAdjustPhoneVolume && vm.HomeMediaVolumeLabel == "—", "Volume controls disabled while opt-in false");

            vm.DeviceControlsForSelectedDevice = true;
            assert(vm.DeviceControlsForSelectedDevice && ctrl.IsDeviceControlsEnabledForDevice("android-ctrl-vm"),
                "Enabling DeviceControlsForSelectedDevice updates engine and settings");
            assert(store.Load().Settings.DeviceControlsDeviceIds?.Contains("android-ctrl-vm") == true,
                "Enabled device ID must persist in DesktopSettingsStore");

            // Inject live state + remote enabled status
            ctrl.EmitStatusAndState(volume: 6, maxVol: 15, brightness: 45, dnd: false, torch: true, ring: DeviceRingModes.Vibrate, inCallAudio: false);
            assert(vm.CanAdjustPhoneVolume && vm.HomeMediaVolumePercent == 40, "Volume 6/15 renders cleanly as 40%");
            assert(vm.CanAdjustPhoneBrightness && vm.HomeBrightnessPercent == 45, "Brightness 45% renders live");
            assert(vm.HomeTorchEnabled && vm.HomeTorchLabel == "On", "Torch enabled label synced");
            assert(vm.HomeRingModeLabel == "Vibrate", "Ring mode Vibrate mapped cleanly");
            assert(!vm.CanTogglePhoneAudioRoute && vm.HomeAudioRouteLabel == "Phone speaker", "Audio routing read-only outside call");

            // Slider drag + release dispatches debounced command cleanly
            vm.SetVolumeDragging(true);
            vm.HomeMediaVolumePercent = 80;
            assert(ctrl.SentCommands.Count == 0, "Slider dragging must defer network dispatch until release/debounce");
            vm.SetVolumeDragging(false);
            assert(ctrl.SentCommands.Count == 1 && ctrl.SentCommands[0].Target == DeviceControlTargets.MediaVolume && ctrl.SentCommands[0].IntValue == 80,
                "Releasing slider dispatches media_volume set_percent=80");

            // Quick commands (Torch + Ring mode)
            vm.TogglePhoneTorchCommand.Execute(null);
            vm.CyclePhoneRingModeCommand.Execute(null);
            assert(ctrl.SentCommands.Any(c => c.Target == DeviceControlTargets.Torch && c.Action == DeviceControlActions.Toggle), "Torch toggle dispatched");
            assert(ctrl.SentCommands.Any(c => c.Target == DeviceControlTargets.RingMode && c.Action == DeviceControlActions.CycleRing), "Ring cycle dispatched");

            // Reloading VM restores DeviceControlsDeviceIds opt-in
            await using var vmReloaded = new MainViewModel(new FakeDeviceControlsController("android-ctrl-vm", "Pixel 9 Pro"), dispatcher, qrRenderer: _ => null, settingsStore: store);
            assert(vmReloaded.DeviceControlsForSelectedDevice, "DesktopSettingsStore preserves per-device phone controls opt-in");
        }
        pass("MainViewModel Phone controls live bindings, slider debounce, and settings persistence");

        // 3. Live Kestrel TLS/WSS round-trip: device.controls.status -> device.controls.state -> command -> command.ack + regression coexistence
        {
            var rtDir = Path.Combine(tempRoot, "devctrl-wss-rt");
            using var cert = CertificateManager.LoadOrCreateCertificate(rtDir);
            var pin = CertificateManager.ComputeSha256Fingerprint(cert);
            using var hostId = HostIdentityManager.LoadOrCreate(rtDir);
            var db = new TrustedDeviceStore(Path.Combine(rtDir, "nexus.db"));

            using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var phoneSpki = phoneKey.ExportSubjectPublicKeyInfo();
            var phoneSpkiB64 = Convert.ToBase64String(phoneSpki);
            var phoneDevId = DeviceIdentity.DeriveDeviceId(phoneSpki);
            db.CommitPairingTransactionally("pair-ctrl-live", DateTimeOffset.UtcNow.AddMinutes(5), new TrustedDeviceRecord(
                phoneDevId, "Galaxy A16", "android", phoneSpkiB64, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

            var pm = new PairingManager(hostId, "LiveCtrlHost", pin, db, (_, _) => Task.FromResult(false));
            var wsHandler = new SecureWebSocketHandler(hostId.DeviceId, "LiveCtrlHost", pin, db, pm);
            using var ctrlEngine = new DeviceControlsEngine(
                (dev, sess, json) => wsHandler.WithCurrentDeviceControlsSession(dev, sess, () => wsHandler.SendDeviceControlsEnvelopeToDevice(dev, json, sess)),
                enableBackgroundTimeoutTimer: false);
            using var mediaEngine = new MediaControlsEngine(
                (dev, sess, json) => wsHandler.WithCurrentMediaSession(dev, sess, () => wsHandler.SendMediaEnvelopeToDevice(dev, json, sess)),
                enableBackgroundTimeoutTimer: false);
            var telemetryEngine = new DeviceTelemetryEngine(
                (dev, sess, json) => wsHandler.WithCurrentTelemetrySession(dev, sess, () => wsHandler.SendTelemetryEnvelopeToDevice(dev, json, sess)));
            using var notifEngine = new NotificationSyncEngine(
                (dev, sess, json) => wsHandler.WithCurrentNotificationSession(dev, sess, () => wsHandler.SendRawEnvelopeToDevice(dev, json, sess)),
                startBackgroundTimer: false);

            ctrlEngine.SetDeviceControlsEnabledForDevice(phoneDevId, true);

            wsHandler.SessionsChanged += () =>
            {
                var sessions = wsHandler.GetAuthenticatedSessions();
                var activeIds = sessions.Select(s => s.DeviceId).ToHashSet(StringComparer.Ordinal);
                foreach (var s in sessions)
                {
                    ctrlEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                    mediaEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                    telemetryEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                    notifEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                }
                foreach (var id in ctrlEngine.GetSnapshots().Keys)
                {
                    if (!activeIds.Contains(id)) ctrlEngine.OnPeerDisconnected(id);
                }
            };
            wsHandler.DeviceControlsMessageReceived += (d, s, t, eid, rto, p, b) =>
                ctrlEngine.HandleIncomingControlMessage(d, s, t, eid, rto, p, b);
            wsHandler.DeviceTelemetryMessageReceived += (d, s, t, p, b) =>
                telemetryEngine.HandleIncomingControlMessage(d, s, t, p, b);
            wsHandler.DeviceRevoked += d =>
            {
                ctrlEngine.RevokePeer(d);
                mediaEngine.RevokePeer(d);
                telemetryEngine.RevokePeer(d);
                notifEngine.RevokePeer(d);
            };

            const int livePort = 5869;
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"https://127.0.0.1:{livePort}");
            builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
            {
                h.ServerCertificate = cert;
                h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            }));
            var app = builder.Build();
            app.UseWebSockets();
            app.Map("/ws", ctx => wsHandler.HandleAsync(ctx, app.Lifetime.ApplicationStopping));
            await app.StartAsync();

            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.Proxy = null;
                ws.Options.RemoteCertificateValidationCallback = (_, srvCert, _, errors) => PinnedCertificateValidator.Validate(srvCert, errors, pin);
                await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{livePort}/ws"), CancellationToken.None);

                async Task<ProtocolEnvelope> RecvAsync()
                {
                    var buf = new byte[16 * 1024];
                    var res = await ws.ReceiveAsync(buf, CancellationToken.None);
                    return JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, res.Count), ProtocolJson.Options)!;
                }

                async Task SendAsync(string type, object payloadObj, string? replyTo = null)
                {
                    var env = new ProtocolEnvelope(
                        1,
                        type,
                        Guid.NewGuid().ToString("N"),
                        DateTimeOffset.UtcNow,
                        JsonSerializer.SerializeToElement(payloadObj, ProtocolJson.Options),
                        ReplyTo: replyTo);
                    await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(env, ProtocolJson.Options)), WebSocketMessageType.Text, true, CancellationToken.None);
                }

                await SendAsync(MessageTypes.Hello, new HelloPayload(
                    1, 1, phoneDevId, "Galaxy A16", "android", "16",
                    ["heartbeat.v1", Capabilities.NotificationsV1, Capabilities.DeviceInfoV1, Capabilities.MediaControlsV1, Capabilities.DeviceControlsV1]));
                var welcome = await RecvAsync();
                var wPayload = welcome.Payload!.Value.Deserialize<WelcomePayload>(ProtocolJson.Options)!;
                assert(wPayload.Capabilities.Contains(Capabilities.DeviceControlsV1),
                    "Server Welcome must advertise device.controls.v1");

                var ch = (await RecvAsync()).Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;
                var tsStr = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                var transcript = DeviceIdentity.BuildAuthResponseTranscript(
                    ch.SessionId!, ch.NonceBase64, ch.ServerDeviceId, phoneDevId, pin, ch.ExpiresAtUtc.ToString("O"), tsStr);
                var sig = DeviceIdentity.SignDerBase64(phoneKey, transcript);
                await SendAsync(MessageTypes.AuthResponse, new { deviceId = phoneDevId, signatureBase64 = sig, timestampUtc = tsStr });
                var authOk = await RecvAsync();
                assert(authOk.Type == MessageTypes.AuthOk, "Client must reach AuthOk");

                // Push live device.controls.status + device.controls.state + interleaved telemetry
                await SendAsync(MessageTypes.DeviceControlsStatus, new DeviceControlsStatusPayload(
                    1, tsStr, DeviceControlsSharingStatuses.Enabled, true, true, DeviceControlsStatusReasons.SessionStart));
                await SendAsync(MessageTypes.DeviceControlsState, new DeviceControlsStatePayload(
                    2, tsStr, 10, 15, false, 72, false, true, DeviceAudioRoutes.Bluetooth, false, true, true, true, true, true, DeviceRingModes.Normal));
                await SendAsync(MessageTypes.DeviceInfoSnapshot, new DeviceInfoPayload(
                    1, tsStr, "Galaxy A16", "samsung", "SM-A166P", "16", 36, true, 88,
                    DeviceChargingStates.Discharging, DevicePowerSources.None, DeviceBatteryHealthStates.Good, 30.1, false, DeviceNetworkTransports.Wifi));

                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline &&
                       (ctrlEngine.GetSnapshot(phoneDevId)?.LatestState is null ||
                        telemetryEngine.GetSnapshot(phoneDevId)?.LatestTelemetry?.BatteryPercent != 88))
                {
                    await Task.Delay(20);
                }
                var liveSnap = ctrlEngine.GetSnapshot(phoneDevId);
                assert(liveSnap?.IsConnected == true &&
                       liveSnap.LatestState?.BrightnessPercent == 72 &&
                       liveSnap.LatestState.DndEnabled &&
                       liveSnap.LatestState.TorchEnabled &&
                       liveSnap.LatestState.AudioRoute == DeviceAudioRoutes.Bluetooth,
                    "WSS device.controls.state round-trip must populate DeviceControlsEngine");
                assert(telemetryEngine.GetSnapshot(phoneDevId)?.LatestTelemetry?.BatteryPercent == 88,
                    "Feature 10 live telemetry must coexist cleanly with device.controls.v1");

                // Windows sends torch toggle command -> phone receives envelope -> phone sends command.ack -> engine clears pending
                var (cmdSent, cmdErr) = ctrlEngine.SendCommand(phoneDevId, DeviceControlTargets.Torch, DeviceControlActions.Toggle);
                assert(cmdSent, $"Live control command send failed: {cmdErr}");
                var receivedCmd = await RecvAsync();
                assert(receivedCmd.Type == MessageTypes.DeviceControlsCommand, "Phone WebSocket must receive device.controls.command");
                var parsedCmd = receivedCmd.Payload!.Value.Deserialize<DeviceControlsCommandPayload>(ProtocolJson.Options)!;
                assert(parsedCmd.Target == DeviceControlTargets.Torch && parsedCmd.Action == DeviceControlActions.Toggle,
                    "Phone must receive exact torch toggle command");

                await SendAsync(MessageTypes.DeviceControlsCommandAck, new DeviceControlsCommandAckPayload(
                    3, tsStr, DeviceControlTargets.Torch, DeviceControlAckStatuses.Executed, null), replyTo: receivedCmd.Id);

                deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline && ctrlEngine.GetSnapshot(phoneDevId)?.PendingCommandCount > 0)
                {
                    await Task.Delay(20);
                }
                assert(ctrlEngine.GetSnapshot(phoneDevId)?.PendingCommandCount == 0 &&
                       ctrlEngine.GetSnapshot(phoneDevId)?.LastCommandFeedback?.Status == DeviceControlAckStatuses.Executed,
                    "Phone command.ack must retire live pending command");

                // Revocation clears all engines cleanly
                assert(wsHandler.RevokeDeviceAndDisconnect(phoneDevId), "RevokeDeviceAndDisconnect must succeed");
                assert(ctrlEngine.GetSnapshot(phoneDevId) is null && telemetryEngine.GetSnapshot(phoneDevId) is null,
                    "Revocation must wipe control and telemetry engines");
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        pass("Live Kestrel TLS/WSS capability negotiation, command/ack round-trip, and revocation purge");
    }

    private sealed class FakeDeviceControlsController : INexusHostController
    {
        private readonly string _deviceId;
        private readonly string _deviceName;
        private readonly DeviceControlsEngine _engine;
        private const string SessionId = "ctrl-vm-sess-1";
        private long _seq = 1;

        public List<(string Target, string Action, int? IntValue)> SentCommands { get; } = [];

        public FakeDeviceControlsController(string deviceId, string deviceName)
        {
            _deviceId = deviceId;
            _deviceName = deviceName;
            _engine = new DeviceControlsEngine(
                sendRawEnvelope: (_, _, raw) =>
                {
                    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options);
                    if (env?.Type == MessageTypes.DeviceControlsCommand && env.Payload is { } p)
                    {
                        var cmd = p.Deserialize<DeviceControlsCommandPayload>(ProtocolJson.Options);
                        if (cmd is not null) SentCommands.Add((cmd.Target, cmd.Action, cmd.IntValue));
                    }
                    return true;
                },
                enableBackgroundTimeoutTimer: false);
            _engine.DeviceControlsChanged += () => DeviceControlsChanged?.Invoke();
            _engine.OnPeerConnected(_deviceId, [Capabilities.DeviceControlsV1], SessionId);
            CurrentStatus = new HostStatusSnapshot(HostLifecycleState.Running, "host-1", "Desktop", "pin", Path.GetTempPath(), 5443, ["https://127.0.0.1:5443"], false, [], null);
        }

        public void EmitStatusAndState(int volume, int maxVol, int brightness, bool dnd, bool torch, string ring, bool inCallAudio)
        {
            var ts = NotificationProtocolValidator.FormatCanonicalUtcTimestamp(DateTimeOffset.UtcNow);
            _engine.HandleIncomingControlMessage(_deviceId, SessionId, MessageTypes.DeviceControlsStatus, "s-1", null,
                JsonSerializer.SerializeToElement(new DeviceControlsStatusPayload(_seq++, ts, DeviceControlsSharingStatuses.Enabled, true, true, DeviceControlsStatusReasons.SessionStart), ProtocolJson.Options), 256);
            _engine.HandleIncomingControlMessage(_deviceId, SessionId, MessageTypes.DeviceControlsState, "s-2", null,
                JsonSerializer.SerializeToElement(new DeviceControlsStatePayload(_seq++, ts, volume, maxVol, false, brightness, false, true, DeviceAudioRoutes.Speaker, inCallAudio, dnd, true, true, true, torch, ring), ProtocolJson.Options), 512);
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
        public event Action<WebcamStatusSnapshot>? WebcamStatusChanged;
        public event Action<byte[], int, int, ulong>? WebcamPreviewFrameReady;
        public event Action? WebcamPreviewCleared;
        public event Action<WebcamRemoteState>? WebcamRemoteStateChanged;
        public event Action<WebcamCommandAck>? WebcamCommandAckReceived;
        public event Action<string>? WebcamPhoneSessionStarted;
#pragma warning restore CS0067

        public Task<bool> StartAsync(int port = 5443, CancellationToken ct = default) => Task.FromResult(true);
        public Task StopAsync() => Task.CompletedTask;
        public QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = null; return null; }
        public bool CancelPairing() => false;
        public bool ApprovePairing(string pairingId) => false;
        public bool RejectPairing(string pairingId) => false;
        public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices() =>
            [new TrustedDeviceRecord(_deviceId, _deviceName, "android", "spki", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)];
        public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() =>
            [new AuthenticatedSessionInfo(SessionId, _deviceId, _deviceName, "android", DateTimeOffset.UtcNow, [Capabilities.DeviceControlsV1])];
        public Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default) =>
            Task.FromResult(new DisconnectDeviceOutcome(false, false, "n/a"));
        public bool RevokeDevice(string deviceId)
        {
            _engine.RevokePeer(deviceId);
            DevicesChanged?.Invoke();
            return true;
        }
        public SendMessageOutcome SendChatMessage(string deviceId, string text) => new(false);
        public bool SendPing(string deviceId) => false;

        public IReadOnlyDictionary<string, DeviceControlsSnapshot> GetDeviceControlSnapshots() => _engine.GetSnapshots();
        public DeviceControlsSnapshot? GetDeviceControlSnapshot(string? deviceId) => _engine.GetSnapshot(deviceId);
        public bool IsDeviceControlsEnabledForDevice(string deviceId) => _engine.IsDeviceControlsEnabledForDevice(deviceId);
        public void SetDeviceControlsEnabledForDevice(string deviceId, bool enabled) => _engine.SetDeviceControlsEnabledForDevice(deviceId, enabled);
        public (bool Sent, string? ErrorMessage) SendDeviceControlCommand(
            string deviceId, string target, string action, int? intValue = null, bool? boolValue = null, string? modeValue = null) =>
            _engine.SendCommand(deviceId, target, action, intValue, boolValue, modeValue);
        public (bool Sent, string? Message) RequestDeviceControlsRefresh(string deviceId) => _engine.RequestRefresh(deviceId);

        public ValueTask DisposeAsync()
        {
            _engine.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
