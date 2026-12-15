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

internal static class DeviceTelemetryEngineTests
{
    public static async Task RunAllAsync(
        string tempRoot,
        IUiDispatcher dispatcher,
        Action<string> pass,
        Action<bool, string> assert)
    {
        // 1. DeviceTelemetryEngine unit tests: isolation, replay/session guards, rate limit, opt-out, disconnect, revoke
        {
            var now = DateTimeOffset.Parse("2026-12-11T08:00:00Z");
            var sent = new List<(string DeviceId, string SessionId, string RawJson)>();
            var logs = new List<string>();
            var engine = new DeviceTelemetryEngine(
                sendRawEnvelope: (dev, sess, json) =>
                {
                    sent.Add((dev, sess, json));
                    return true;
                },
                utcNow: () => now,
                log: logs.Add);

            const string devA = "android-a";
            const string devB = "android-b";
            engine.OnPeerConnected(devA, [Capabilities.DeviceInfoV1], "sess-a1");
            engine.OnPeerConnected(devB, [Capabilities.DeviceInfoV1], "sess-b1");

            void SendSnapshot(string devId, string sid, long seq, int percent, string model)
            {
                var p = new DeviceInfoPayload(
                    SequenceNumber: seq,
                    CapturedAtUtc: NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now),
                    DeviceName: model,
                    Manufacturer: "samsung",
                    Model: model,
                    AndroidVersion: "15",
                    SdkInt: 35,
                    BatteryPresent: true,
                    BatteryPercent: percent,
                    ChargingState: DeviceChargingStates.Charging,
                    PowerSource: DevicePowerSources.Usb,
                    BatteryHealth: DeviceBatteryHealthStates.Good,
                    BatteryTemperatureCelsius: 30.2,
                    PowerSaveMode: false,
                    NetworkTransport: DeviceNetworkTransports.Wifi);
                var elem = JsonSerializer.SerializeToElement(p, ProtocolJson.Options);
                engine.HandleIncomingControlMessage(devId, sid, MessageTypes.DeviceInfoSnapshot, elem, 512);
            }

            SendSnapshot(devA, "sess-a1", 1, 75, "SM-A166P");
            SendSnapshot(devB, "sess-b1", 1, 41, "Pixel-9");

            var stateA = engine.GetSnapshot(devA);
            var stateB = engine.GetSnapshot(devB);
            assert(stateA?.LatestTelemetry?.BatteryPercent == 75 && stateA.LatestTelemetry.Model == "SM-A166P",
                "Phone A telemetry must match Phone A only");
            assert(stateB?.LatestTelemetry?.BatteryPercent == 41 && stateB.LatestTelemetry.Model == "Pixel-9",
                "Phone B telemetry must remain completely isolated from Phone A");

            // Stale session and replayed sequence must be rejected
            SendSnapshot(devA, "wrong-session", 2, 10, "Spoof");
            assert(engine.GetSnapshot(devA)!.LatestTelemetry!.BatteryPercent == 75,
                "Wrong sessionId telemetry frame must be ignored");
            SendSnapshot(devA, "sess-a1", 1, 10, "Replay");
            assert(engine.GetSnapshot(devA)!.LatestTelemetry!.BatteryPercent == 75,
                "Replayed sequenceNumber <= LastSequence must be rejected");

            // Burst rate limiter (max 15 inbound frames per 10s) drops excessive flood frames cleanly
            for (var i = 2; i <= 20; i++)
            {
                SendSnapshot(devA, "sess-a1", i, 60 + (i % 10), "SM-A166P");
            }
            var afterBurst = engine.GetSnapshot(devA)!;
            assert(afterBurst.LatestTelemetry!.SequenceNumber <= 15,
                $"Burst beyond 15 frames in 10s must be rate-limited (got seq={afterBurst.LatestTelemetry.SequenceNumber})");

            // Remote opt-out clears cached telemetry without disconnecting peer
            var statusElem = JsonSerializer.SerializeToElement(
                new DeviceInfoStatusPayload(99, NotificationProtocolValidator.FormatCanonicalUtcTimestamp(now), DeviceInfoStatuses.Disabled, DeviceInfoStatusReasons.UserDisabled),
                ProtocolJson.Options);
            now += TimeSpan.FromSeconds(11);
            engine.HandleIncomingControlMessage(devA, "sess-a1", MessageTypes.DeviceInfoStatus, statusElem, 256);
            var afterRemoteDisable = engine.GetSnapshot(devA)!;
            assert(afterRemoteDisable.RemoteSharingDisabled && afterRemoteDisable.LatestTelemetry is null,
                "device.info.status=disabled must clear RAM telemetry and refuse refresh");
            var (blockedReq, _) = engine.RequestRefresh(devA);
            assert(!blockedReq, "Refresh request must be refused when remote sharing is disabled");

            // Re-enable on Phone A + Windows manual refresh + 3s cooldown
            SendSnapshot(devA, "sess-a1", 100, 79, "SM-A166P");
            var (okReq, _) = engine.RequestRefresh(devA);
            assert(okReq && sent.Count == 1, "Manual refresh must enqueue device.info.request");
            var (coolReq, _) = engine.RequestRefresh(devA);
            assert(!coolReq && sent.Count == 1, "Second manual refresh within 3s must be debounced");

            // Windows opt-out suppresses display & clears Phone A RAM cache without touching Phone B
            engine.SetDeviceTelemetryEnabledForDevice(devA, false);
            assert(engine.GetSnapshot(devA)!.LatestTelemetry is null && !engine.GetSnapshot(devA)!.WindowsEnabled,
                "Windows opt-out must clear Phone A cached telemetry");
            assert(engine.GetSnapshot(devB)!.LatestTelemetry?.BatteryPercent == 41,
                "Phone B telemetry must remain active when Phone A opts out");

            // Disconnect transitions Phone B to offline stale while preserving last-known reading in RAM
            engine.OnPeerDisconnected(devB);
            var offlineB = engine.GetSnapshot(devB)!;
            assert(!offlineB.IsConnected && offlineB.IsStale && offlineB.LatestTelemetry?.BatteryPercent == 41,
                "Disconnect must mark telemetry stale while retaining last-known reading in RAM");

            // RevokePeer wipes Phone B state completely
            engine.RevokePeer(devB);
            assert(engine.GetSnapshot(devB) is null, "RevokePeer must purge all Phone B telemetry state");
            assert(logs.All(l => !l.Contains('\n')), "Diagnostic logs must remain single-line sanitized");
        }
        pass("DeviceTelemetryEngine isolation, rate-limiting, privacy opt-out, stale disconnect, and revocation cleanup");

        // 2. DesktopSettingsStore v3 -> v4 non-destructive migration & telemetry opt-out persistence
        {
            var cfgDir = Path.Combine(tempRoot, "settings-v3-migr");
            Directory.CreateDirectory(cfgDir);
            var settingsFile = Path.Combine(cfgDir, "desktop-settings.json");
            File.WriteAllText(settingsFile, """
                {
                  "hasSeenTrayNotice": true,
                  "minimizeToTray": false,
                  "notificationMirrorDeviceIds": ["dev-1"],
                  "settingsVersion": 3
                }
                """);

            var store = new DesktopSettingsStore(cfgDir);
            var (loaded, warn) = store.Load();
            assert(warn is null && loaded.SettingsVersion == DesktopSettings.CurrentSettingsVersion,
                "v3 settings must migrate cleanly to CurrentSettingsVersion");
            assert(loaded.HasSeenTrayNotice, "v3->v4 migration must preserve HasSeenTrayNotice");
            assert(loaded.NotificationMirrorDeviceIds?.Contains("dev-1") == true,
                "v3->v4 migration must preserve Feature 9 NotificationMirrorDeviceIds");

            store.Save(loaded with { DisabledDeviceTelemetryIds = ["dev-1"] });
            var (reloaded, _) = store.Load();
            assert(reloaded.DisabledDeviceTelemetryIds?.Contains("dev-1") == true,
                "DisabledDeviceTelemetryIds must persist cleanly across store reloads");
        }
        pass("DesktopSettingsStore v3->v4 migration preserves Feature 9 prefs and persists telemetry opt-out");

        // 3. Live TLS + WSS end-to-end SecureWebSocketHandler coexistence & Feature 9 regression
        {
            var dirLive = Path.Combine(tempRoot, "rt-telemetry-f9");
            using var cert = CertificateManager.LoadOrCreateCertificate(dirLive);
            var pin = CertificateManager.ComputeSha256Fingerprint(cert);
            using var id = HostIdentityManager.LoadOrCreate(dirLive);
            var store = new TrustedDeviceStore(Path.Combine(dirLive, "nexus.db"));

            using var cliKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var cliSpki = cliKey.ExportSubjectPublicKeyInfo();
            var cliSpkiB64 = Convert.ToBase64String(cliSpki);
            var cliId = DeviceIdentity.DeriveDeviceId(cliSpki);
            store.CommitPairingTransactionally("p-live", DateTimeOffset.UtcNow.AddMinutes(2), new TrustedDeviceRecord(
                cliId, "SM-A166P", "android", cliSpkiB64, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

            var pm = new PairingManager(id, "DesktopHost", pin, store, (_, _) => Task.FromResult(false));
            var wsHandler = new SecureWebSocketHandler(id.DeviceId, "DesktopHost", pin, store, pm);
            var telemetryEngine = new DeviceTelemetryEngine((dev, sess, json) =>
                wsHandler.WithCurrentTelemetrySession(dev, sess, () => wsHandler.SendTelemetryEnvelopeToDevice(dev, json, sess)));
            var notifEngine = new NotificationSyncEngine(
                (dev, sess, json) => wsHandler.WithCurrentNotificationSession(dev, sess, () => wsHandler.SendRawEnvelopeToDevice(dev, json, sess)),
                startBackgroundTimer: false);
            notifEngine.SetNotificationMirrorEnabledForDevice(cliId, true);

            wsHandler.SessionsChanged += () =>
            {
                foreach (var s in wsHandler.GetAuthenticatedSessions())
                {
                    telemetryEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                    notifEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                }
            };
            wsHandler.DeviceTelemetryMessageReceived += (d, s, t, p, b) =>
                telemetryEngine.HandleIncomingControlMessage(d, s, t, p, b);
            wsHandler.NotificationMessageReceived += (d, s, t, eid, rto, p, b) =>
                notifEngine.HandleIncomingControlMessage(d, s, t, eid, rto, p, b);
            wsHandler.DeviceRevoked += d =>
            {
                telemetryEngine.RevokePeer(d);
                notifEngine.RevokePeer(d);
            };

            const int port = 5861;
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"https://127.0.0.1:{port}");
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
                ws.Options.RemoteCertificateValidationCallback = (_, c, _, e) => PinnedCertificateValidator.Validate(c, e, pin);
                await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/ws"), CancellationToken.None);

                async Task<ProtocolEnvelope> RecvAsync()
                {
                    var buf = new byte[16384];
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    return JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, r.Count), ProtocolJson.Options)!;
                }

                async Task SendAsync(string type, object payloadObj, string? idOverride = null)
                {
                    var env = new ProtocolEnvelope(
                        1,
                        type,
                        idOverride ?? Guid.NewGuid().ToString("N"),
                        DateTimeOffset.UtcNow,
                        JsonSerializer.SerializeToElement(payloadObj, ProtocolJson.Options));
                    var json = JsonSerializer.Serialize(env, ProtocolJson.Options);
                    await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
                }

                await SendAsync(
                    MessageTypes.Hello,
                    new HelloPayload(
                        1, 1, cliId, "SM-A166P", "android", "15",
                        ["heartbeat.v1", Capabilities.NotificationsV1, Capabilities.DeviceInfoV1]));

                var welcomeEnv = await RecvAsync();
                var welcome = welcomeEnv.Payload!.Value.Deserialize<WelcomePayload>(ProtocolJson.Options)!;
                assert(welcome.Capabilities.Contains(Capabilities.DeviceInfoV1) &&
                       welcome.Capabilities.Contains(Capabilities.NotificationsV1),
                    "Server Welcome must advertise both device.info.v1 and notifications.v1");

                var ch = (await RecvAsync()).Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;
                var ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                var sig = DeviceIdentity.SignDerBase64(cliKey, DeviceIdentity.BuildAuthResponseTranscript(
                    ch.SessionId!, ch.NonceBase64, ch.ServerDeviceId, cliId, pin, ch.ExpiresAtUtc.ToString("O"), ts));
                await SendAsync(MessageTypes.AuthResponse, new { deviceId = cliId, signatureBase64 = sig, timestampUtc = ts });
                var authOk = await RecvAsync();
                assert(authOk.Type == MessageTypes.AuthOk, "Client must reach AuthOk / PairedReady");

                // Interleave Feature 10 telemetry snapshot + updates with Feature 9 status + notification post
                await SendAsync(MessageTypes.DeviceInfoSnapshot, new DeviceInfoPayload(
                    1, ts, "SM-A166P", "samsung", "SM-A166P", "15", 35, true, 91,
                    DeviceChargingStates.Full, DevicePowerSources.Ac, DeviceBatteryHealthStates.Good, 29.8, false, DeviceNetworkTransports.Wifi));

                await SendAsync(MessageTypes.NotificationStatus, new NotificationStatusPayload(
                    NotificationMirrorStatuses.Connected, true, true, true, false, false, 1, ts));

                // Expect server's automatic notification request_snapshot
                var notifReq = await RecvAsync();
                assert(notifReq.Type == MessageTypes.NotificationSync, "Feature 9 must still request snapshot automatically");

                // Send empty Feature 9 snapshot + live post + concurrent Feature 10 update
                await SendAsync(MessageTypes.NotificationSync, new NotificationSyncPayload(
                    NotificationSyncActions.Snapshot, NotificationSyncStages.Begin, "s-live", 0, null, 0, null, 0, null, null, false, null, 2));
                await SendAsync(MessageTypes.NotificationSync, new NotificationSyncPayload(
                    NotificationSyncActions.Snapshot, NotificationSyncStages.End, "s-live", 0, 0, 0, null, 0, null, true, false, null, 3));

                await SendAsync(MessageTypes.DeviceInfoUpdate, new DeviceInfoPayload(
                    2, ts, "SM-A166P", "samsung", "SM-A166P", "15", 35, true, 90,
                    DeviceChargingStates.Discharging, DevicePowerSources.None, DeviceBatteryHealthStates.Good, 29.9, true, DeviceNetworkTransports.Wifi));

                var postedAt = DateTimeOffset.Parse(ts);
                var hash = NotificationProtocolValidator.ComputeCanonicalContentHash(
                    "0|com.demo|1|0", "com.demo", "DemoApp", "Hello", "Regression ok", null, postedAt, true);
                await SendAsync(MessageTypes.NotificationPost, new NotificationPostPayload(
                    "0|com.demo|1|0", "com.demo", "DemoApp", "Hello", "Regression ok", null, ts, true, hash, 4));

                // Poll briefly for async receive handler completion
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline &&
                       (telemetryEngine.GetSnapshot(cliId)?.LatestTelemetry?.BatteryPercent != 90 ||
                        notifEngine.CurrentSnapshot.Items.Count != 1))
                {
                    await Task.Delay(25);
                }

                var liveTelemetry = telemetryEngine.GetSnapshot(cliId);
                assert(liveTelemetry?.LatestTelemetry?.BatteryPercent == 90 &&
                       liveTelemetry.LatestTelemetry.PowerSaveMode == true,
                    "Live WSS session must deliver Feature 10 telemetry updates");
                assert(notifEngine.CurrentSnapshot.Items.Single().Text == "Regression ok",
                    "Feature 9 live notification feed must continue working uninterrupted alongside telemetry");

                // Windows manual refresh over live WSS delivers device.info.request
                var (refSent, _) = telemetryEngine.RequestRefresh(cliId);
                assert(refSent, "Live manual telemetry refresh must succeed over WSS");
                var receivedReq = await RecvAsync();
                assert(receivedReq.Type == MessageTypes.DeviceInfoRequest, "Phone WebSocket must receive device.info.request");

                // Revocation clears both Feature 10 and Feature 9 engines cleanly
                assert(wsHandler.RevokeDeviceAndDisconnect(cliId), "RevokeDeviceAndDisconnect must succeed");
                assert(telemetryEngine.GetSnapshot(cliId) is null, "Revocation must clear Feature 10 telemetry");
                assert(notifEngine.CurrentSnapshot.Items.Count == 0, "Revocation must clear Feature 9 notification feed");
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        pass("Live TLS/WSS coexistence, Feature 9 regression, manual refresh, and revocation cleanup");

        // 4. MainViewModel UI telemetry bindings, honesty checks, persisted opt-out, and revocation cleanup
        {
            var uiDir = Path.Combine(tempRoot, "vm-telemetry-ui");
            Directory.CreateDirectory(uiDir);
            var settingsStore = new DesktopSettingsStore(uiDir);
            var fakeCtrl = new FakeTelemetryUiController("dev-phone-1", "Galaxy A16");
            await using (var vm1 = new MainViewModel(fakeCtrl, dispatcher, confirmRevoke: _ => true, qrRenderer: _ => null, settingsStore: settingsStore))
            {
                assert(vm1.DeviceTelemetryCapability.IsImplemented && vm1.DeviceTelemetryCapability.CanOperate,
                    "DeviceTelemetryCapability must be implemented and operable when connected");
                assert(vm1.DeviceHealthCapability.IsImplemented && vm1.DeviceHealthCapability.CanOperate,
                    "DeviceHealthCapability must be implemented and operable when connected");

                // Simulate WPF ListBox TwoWay SelectedItem clear when ActiveDevices replaces the updated DeviceViewItem
                vm1.ActiveDevices.CollectionChanged += (_, args) =>
                {
                    if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
                    {
                        vm1.SelectedDevice = null;
                    }
                };
                fakeCtrl.TelemetryEngine.OnPeerConnected("dev-phone-1", [Capabilities.DeviceInfoV1], "vm-sess-1");
                fakeCtrl.TelemetryEngine.HandleIncomingControlMessage(
                    "dev-phone-1",
                    "vm-sess-1",
                    MessageTypes.DeviceInfoSnapshot,
                    JsonSerializer.SerializeToElement(
                        new DeviceInfoPayload(
                            1,
                            "2026-12-11T08:30:00.000Z",
                            "SM-A166P",
                            "samsung",
                            "SM-A166P",
                            "15",
                            35,
                            true,
                            68,
                            DeviceChargingStates.Charging,
                            DevicePowerSources.Wireless,
                            DeviceBatteryHealthStates.Good,
                            33.2,
                            true,
                            DeviceNetworkTransports.Wifi),
                        ProtocolJson.Options),
                    512);

                assert(vm1.HeroBatteryLabel == "Battery: 68% · Saver", $"Unexpected HeroBatteryLabel: {vm1.HeroBatteryLabel}");
                assert(vm1.HeroBatteryPercent == 68 && vm1.HasHeroBatteryLevel && vm1.IsHeroBatteryCharging && !vm1.IsHeroBatteryStale,
                    "Liquid battery properties must reflect live charging telemetry");
                assert(vm1.HeroChargingLabel == "Charging (Wireless)", $"Unexpected HeroChargingLabel: {vm1.HeroChargingLabel}");
                assert(vm1.HeroDeviceContextLabel == "Android 15 · Wi-Fi", $"Unexpected HeroDeviceContextLabel: {vm1.HeroDeviceContextLabel}");
                assert(vm1.HealthBatteryValueText == "Good", $"Unexpected HealthBatteryValueText: {vm1.HealthBatteryValueText}");
                assert(vm1.HealthBatterySubtext.Contains("33.2 °C") && vm1.HealthBatterySubtext.Contains("wear % unavailable", StringComparison.OrdinalIgnoreCase),
                    "HealthBatterySubtext must report thermal reading and non-fabricated wear disclaimer");
                assert(vm1.HealthDeviceIdentityValueText == "samsung SM-A166P", $"Unexpected Identity: {vm1.HealthDeviceIdentityValueText}");
                assert(vm1.SelectedDevice?.TelemetrySummary?.Contains("68%") == true, "DeviceViewItem card summary must show battery %");

                // Compact liquid battery color thresholds & fill ratios across 100%, 75%, 50%, 20%, 5%, 0%, offline & unavailable
                assert(CompactLiquidBatteryIndicator.ResolveTone(100, true, false) == BatteryLiquidTone.Green &&
                       CompactLiquidBatteryIndicator.ResolveTone(75, true, false) == BatteryLiquidTone.Green &&
                       CompactLiquidBatteryIndicator.ResolveTone(50, true, false) == BatteryLiquidTone.Amber &&
                       CompactLiquidBatteryIndicator.ResolveTone(20, true, false) == BatteryLiquidTone.Red &&
                       CompactLiquidBatteryIndicator.ResolveTone(5, true, false) == BatteryLiquidTone.Red &&
                       CompactLiquidBatteryIndicator.ResolveTone(5, true, true) == BatteryLiquidTone.Offline &&
                       CompactLiquidBatteryIndicator.ResolveTone(null, false, false) == BatteryLiquidTone.Unavailable,
                    "Battery liquid tone thresholds must match 70-100 Green, 30-69 Amber, 0-29 Red, Offline, and Unavailable");
                assert(Math.Abs(CompactLiquidBatteryIndicator.ComputeFillRatio(100, true) - 1.0) < 0.001 &&
                       Math.Abs(CompactLiquidBatteryIndicator.ComputeFillRatio(75, true) - 0.75) < 0.001 &&
                       Math.Abs(CompactLiquidBatteryIndicator.ComputeFillRatio(50, true) - 0.50) < 0.001 &&
                       Math.Abs(CompactLiquidBatteryIndicator.ComputeFillRatio(20, true) - 0.20) < 0.001 &&
                       CompactLiquidBatteryIndicator.ComputeFillRatio(5, true) > 0.05 &&
                       Math.Abs(CompactLiquidBatteryIndicator.ComputeFillRatio(0, true)) < 0.001 &&
                       Math.Abs(CompactLiquidBatteryIndicator.ComputeFillRatio(null, false)) < 0.001,
                    "Battery liquid fill ratios must stay bounded and keep 5% visibly non-empty");

                void EmitBatterySample(string sessionId, long seq, int? pct, bool? present, string charging)
                {
                    fakeCtrl.TelemetryEngine.HandleIncomingControlMessage(
                        "dev-phone-1",
                        sessionId,
                        MessageTypes.DeviceInfoUpdate,
                        JsonSerializer.SerializeToElement(
                            new DeviceInfoPayload(
                                seq,
                                "2026-12-11T08:31:00.000Z",
                                "SM-A166P",
                                "samsung",
                                "SM-A166P",
                                "15",
                                35,
                                present,
                                pct,
                                charging,
                                DevicePowerSources.None,
                                DeviceBatteryHealthStates.Good,
                                present == false ? null : 31.0,
                                false,
                                DeviceNetworkTransports.Wifi),
                            ProtocolJson.Options),
                        512);
                }

                long seqNum = 2;
                foreach (var lvl in new[] { 100, 75, 50, 20, 5 })
                {
                    EmitBatterySample("vm-sess-1", seqNum++, lvl, true, DeviceChargingStates.Discharging);
                    assert(vm1.HeroBatteryPercent == lvl && vm1.HasHeroBatteryLevel && !vm1.IsHeroBatteryCharging && !vm1.IsHeroBatteryStale,
                        $"Discharging sample {lvl}% must update HeroBatteryPercent without charging bolt");
                }

                // Offline state marks HeroBatteryStale = true and suppresses charging indicator
                fakeCtrl.TelemetryEngine.OnPeerDisconnected("dev-phone-1");
                assert(vm1.HeroBatteryPercent == 5 && vm1.HasHeroBatteryLevel && vm1.IsHeroBatteryStale && !vm1.IsHeroBatteryCharging,
                    "Offline state must mark indicator stale and suppress charging bolt");

                // Reconnect with unavailable battery -> empty shell without fabricated level
                fakeCtrl.TelemetryEngine.OnPeerConnected("dev-phone-1", [Capabilities.DeviceInfoV1], "vm-sess-2");
                EmitBatterySample("vm-sess-2", 2, null, false, DeviceChargingStates.Unknown);
                assert(!vm1.HasHeroBatteryLevel && vm1.HeroBatteryPercent is null && !vm1.IsHeroBatteryCharging,
                    "BatteryPresent=false must clear liquid level honestly");
                EmitBatterySample("vm-sess-2", 3, 88, true, DeviceChargingStates.Charging);
                assert(vm1.HeroBatteryPercent == 88 && vm1.HasHeroBatteryLevel && vm1.IsHeroBatteryCharging && !vm1.IsHeroBatteryStale,
                    "Live charging reconnect sample must restore liquid indicator and bolt");

                // Windows opt-out clears display immediately and persists across ViewModel restarts
                vm1.DeviceTelemetryForSelectedDevice = false;
                assert(vm1.HeroBatteryLabel == "Battery: Off" && vm1.HeroDeviceContextLabel == "Hidden on this PC" &&
                       !vm1.HasHeroBatteryLevel && !vm1.IsHeroBatteryCharging,
                    "Opting out on Windows must immediately hide telemetry labels and clear liquid battery");
            }

            await using (var vm2 = new MainViewModel(fakeCtrl, dispatcher, confirmRevoke: _ => true, qrRenderer: _ => null, settingsStore: settingsStore))
            {
                assert(!vm2.DeviceTelemetryForSelectedDevice && vm2.HeroBatteryLabel == "Battery: Off",
                    "Windows telemetry opt-out must survive ViewModel restart");
                vm2.RevokeDeviceCommand.Execute(vm2.SelectedDevice);
                var (reloadedAfterRevoke, _) = settingsStore.Load();
                assert(reloadedAfterRevoke.DisabledDeviceTelemetryIds?.Contains("dev-phone-1") != true,
                    "RevokeDevice must purge DisabledDeviceTelemetryIds entry");
                assert(fakeCtrl.TelemetryEngine.GetSnapshot("dev-phone-1") is null,
                    "RevokeDevice must purge engine state");
            }
        }
        pass("MainViewModel telemetry pills, Health honesty checks, opt-out persistence, and revoke cleanup");
    }

    private sealed class FakeTelemetryUiController : INexusHostController
    {
        private readonly string _deviceId;
        private readonly string _deviceName;
        private bool _revoked;

        public FakeTelemetryUiController(string deviceId, string deviceName)
        {
            _deviceId = deviceId;
            _deviceName = deviceName;
            TelemetryEngine = new DeviceTelemetryEngine((_, _, _) => true);
            TelemetryEngine.DeviceTelemetryChanged += () => DeviceTelemetryChanged?.Invoke();
            CurrentStatus = new HostStatusSnapshot(HostLifecycleState.Running, "host-1", "PC", "pin", Path.GetTempPath(), 5443, ["https://127.0.0.1:5443"], false, [], null);
        }

        public DeviceTelemetryEngine TelemetryEngine { get; }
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

        public Task<bool> StartAsync(int port = 5443, CancellationToken ct = default) => Task.FromResult(true);
        public Task StopAsync() => Task.CompletedTask;
        public QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = null; return null; }
        public bool CancelPairing() => false;
        public bool ApprovePairing(string pairingId) => false;
        public bool RejectPairing(string pairingId) => false;
        public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices() =>
            [new TrustedDeviceRecord(_deviceId, _deviceName, "android", "spki", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, _revoked ? DateTimeOffset.UtcNow : null)];
        public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() =>
            _revoked ? [] : [new AuthenticatedSessionInfo("vm-sess-1", _deviceId, _deviceName, "android", DateTimeOffset.UtcNow, [Capabilities.DeviceInfoV1])];
        public Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default) =>
            Task.FromResult(new DisconnectDeviceOutcome(false, false, "n/a"));
        public bool RevokeDevice(string deviceId)
        {
            _revoked = true;
            TelemetryEngine.RevokePeer(deviceId);
            DevicesChanged?.Invoke();
            return true;
        }
        public SendMessageOutcome SendChatMessage(string deviceId, string text) => new(false);
        public bool SendPing(string deviceId) => false;
        public IReadOnlyDictionary<string, DeviceTelemetryState> GetDeviceTelemetrySnapshots() => TelemetryEngine.GetSnapshots();
        public DeviceTelemetryState? GetDeviceTelemetrySnapshot(string? deviceId) => TelemetryEngine.GetSnapshot(deviceId);
        public bool IsDeviceTelemetryEnabledForDevice(string deviceId) => TelemetryEngine.IsDeviceTelemetryEnabledForDevice(deviceId);
        public void SetDeviceTelemetryEnabledForDevice(string deviceId, bool enabled) => TelemetryEngine.SetDeviceTelemetryEnabledForDevice(deviceId, enabled);
        public (bool Sent, string? Message) RequestDeviceTelemetryRefresh(string deviceId) => TelemetryEngine.RequestRefresh(deviceId);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
