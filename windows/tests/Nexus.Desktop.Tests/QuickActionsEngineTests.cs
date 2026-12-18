using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Desktop.ViewModels;
using Nexus.Desktop.Views;
using Nexus.Host.Pairing;
using Nexus.Host.Storage;
using Nexus.Runtime;
using Nexus.Runtime.FindPhone;
using Nexus.Runtime.PcDisplay;
using Nexus.Runtime.Remote;
using Nexus.Runtime.ScreenMirror;

static class QuickActionsEngineTests
{
    public static async Task RunAllAsync(string tempRoot, IUiDispatcher dispatcher, Action<string> pass, Action<bool, string> assert)
    {
        if (Environment.Is64BitProcess)
        {
            var structSize = Marshal.SizeOf<WindowsPcInputExecutor.NativeInput>();
            assert(structSize == 40, $"NativeInput x64 struct size must be 40 bytes for Win32 SendInput (got {structSize})");
        }
        pass("Win32 SendInput NativeInput struct layout size matches native ABI");

        // FindPhoneEngine lifecycle & opt-out
        {
            var sent = new List<(string DevId, string Json)>();
            using var engine = new FindPhoneEngine((devId, _, json) =>
            {
                sent.Add((devId, json));
                return true;
            });

            engine.OnDeviceSessionConnected("dev-fp-1", "sess-1", [Capabilities.DeviceFindV1]);
            var snap = engine.GetSnapshot("dev-fp-1");
            assert(snap.IsSupported && snap.EnabledForHost && !snap.IsRinging, "Connected FindPhone device must start idle & ready");

            var (ok, _) = engine.RingOrStop("dev-fp-1", startRinging: true, durationSeconds: 45, flashTorch: true);
            assert(ok && sent.Count == 1, "RingOrStop must transmit device.find.command");

            var status = new FindPhoneStatusPayload(1, DateTimeOffset.UtcNow.ToString("O"), FindPhoneStates.Ringing, true, 40, "ring_started");
            engine.HandleIncomingControlMessage("dev-fp-1", "sess-1", MessageTypes.DeviceFindStatus, "e1", null,
                JsonSerializer.SerializeToElement(status, ProtocolJson.Options), 256);
            assert(engine.GetSnapshot("dev-fp-1").IsRinging && engine.GetSnapshot("dev-fp-1").RemainingSeconds == 40,
                "Status must update ringing & remainingSeconds");

            var optOutAck = new FindPhoneCommandAckPayload("sess-1", "c1", FindPhoneActions.Ring, FindPhoneAckStatuses.Disabled, false, "Disabled on phone");
            engine.HandleIncomingControlMessage("dev-fp-1", "sess-1", MessageTypes.DeviceFindCommandAck, "e2", null,
                JsonSerializer.SerializeToElement(optOutAck, ProtocolJson.Options), 256);
            assert(!engine.GetSnapshot("dev-fp-1").EnabledForHost && !engine.GetSnapshot("dev-fp-1").IsRinging,
                "Disabled ack must update EnabledForHost=false");

            engine.OnDeviceDisconnected("dev-fp-1");
            assert(!engine.GetSnapshot("dev-fp-1").IsSupported, "Disconnect must clear FindPhone snapshot");
        }
        pass("FindPhoneEngine command, status, opt-out ack, and disconnect cleanup");

        // PcRemoteEngine security boundaries: default-off, confirmed-lock, whitelisted keys, revoke cleanup
        {
            var sent = new List<ProtocolEnvelope>();
            var executedActions = new List<string>();
            using var engine = new PcRemoteEngine(
                sendRawEnvelope: (_, _, raw) =>
                {
                    sent.Add(JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options)!);
                    return true;
                },
                hostName: "TEST-PC",
                executor: (_, cmd) =>
                {
                    executedActions.Add(cmd.Action);
                    return (true, PcRemoteAckStatuses.Executed, 72, false, "OK");
                },
                readVolumeState: () => (55, false, true));

            engine.OnDeviceSessionConnected("dev-pr-1", "sess-pr", [Capabilities.PcRemoteV1]);
            assert(!engine.IsEnabledForDevice("dev-pr-1"), "PC Remote must default to false for security");

            void SendCmd(PcRemoteCommandPayload cmd) => engine.HandleIncomingControlMessage(
                "dev-pr-1", "sess-pr", MessageTypes.PcRemoteCommand, Guid.NewGuid().ToString(), null,
                JsonSerializer.SerializeToElement(cmd, ProtocolJson.Options), 256);

            SendCmd(new PcRemoteCommandPayload("sess-pr", PcRemoteActions.KeyTap, Key: "f5"));
            var ack1 = sent.Last().Payload!.Value.Deserialize<PcRemoteCommandAckPayload>(ProtocolJson.Options)!;
            assert(ack1.Status == PcRemoteAckStatuses.Disabled && executedActions.Count == 0,
                "Commands must be blocked while PC Remote is disabled");

            engine.SetEnabledForDevice("dev-pr-1", true);
            SendCmd(new PcRemoteCommandPayload("sess-pr", PcRemoteActions.LockPc, Confirmed: false));
            var ackLockUnconfirmed = sent.Last().Payload!.Value.Deserialize<PcRemoteCommandAckPayload>(ProtocolJson.Options)!;
            assert(ackLockUnconfirmed.Status == PcRemoteAckStatuses.ConfirmationRequired && executedActions.Count == 0,
                "Lock PC without Confirmed=true must require confirmation");

            SendCmd(new PcRemoteCommandPayload("sess-pr", PcRemoteActions.KeyTap, Key: "f5"));
            assert(executedActions.Count == 1 && executedActions[0] == PcRemoteActions.KeyTap,
                "Whitelisted key must execute when PC Remote is enabled");

            engine.RevokePeer("dev-pr-1");
            assert(!engine.IsEnabledForDevice("dev-pr-1"), "Revoking peer must clear PC Remote permission");
        }
        pass("PcRemoteEngine enforces default-off opt-in, lock confirmation, key whitelist, and revocation");

        // PcRemoteEngine System & Power + Find/Ring + AudioBridgeService Mic/ClientRequest (strictly mocked!)
        {
            var sent = new List<ProtocolEnvelope>();
            var powerExecuted = new List<string>();
            bool ringActive = false;
            bool hibernateSupported = false;
            string? findTriggeredFor = null;
            using var sysEngine = new PcRemoteEngine(
                sendRawEnvelope: (_, _, raw) =>
                {
                    sent.Add(JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options)!);
                    return true;
                },
                hostName: "PWR-TEST-PC",
                readVolumeState: () => (60, false, true),
                isSleepSupported: () => true,
                isHibernateSupported: () => hibernateSupported,
                ringExecutor: start =>
                {
                    ringActive = start;
                    return (true, start ? "Ringing" : "Stopped");
                },
                powerActionExecutor: action => powerExecuted.Add(action),
                endpointHintProvider: () => "192.168.1.44:5443");
            sysEngine.FindPcRequested += dev => findTriggeredFor = dev;

            void SendSysCmd(PcRemoteCommandPayload cmd) => sysEngine.HandleIncomingControlMessage(
                "dev-sys-1", "sess-sys", MessageTypes.PcRemoteCommand, Guid.NewGuid().ToString(), null,
                JsonSerializer.SerializeToElement(cmd, ProtocolJson.Options), 256);

            sysEngine.OnDeviceSessionConnected("dev-sys-1", "sess-sys", [Capabilities.PcRemoteV1]);
            sysEngine.SetEnabledForDevice("dev-sys-1", true);

            // Find PC & Ring PC
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.FindPc));
            assert(findTriggeredFor == "dev-sys-1" && sysEngine.GetSnapshot("dev-sys-1").IsFindAlertActive,
                "FindPc must raise FindPcRequested and activate Find alert");

            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.RingPc));
            assert(ringActive && sysEngine.GetSnapshot("dev-sys-1").IsRinging,
                "RingPc must activate ringing state");

            sysEngine.StopRingingFromPc();
            assert(!ringActive && !sysEngine.GetSnapshot("dev-sys-1").IsRinging,
                "StopRingingFromPc must stop ring and clear IsRinging");

            // Unconfirmed power actions must require confirmation and NEVER execute
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.SleepPc, Confirmed: false));
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.RestartPc, Confirmed: false));
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.ShutdownPc, Confirmed: false));
            assert(powerExecuted.Count == 0, "Unconfirmed power commands must never invoke power executor");

            // Disabled power toggle must block Sleep/Restart/Shutdown while keeping Lock/Find working
            sysEngine.SetPowerActionsEnabledForDevice("dev-sys-1", false);
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.SleepPc, Confirmed: true));
            var ackPowerDisabled = sent.Last().Payload!.Value.Deserialize<PcRemoteCommandAckPayload>(ProtocolJson.Options)!;
            assert(ackPowerDisabled.Status == PcRemoteAckStatuses.Disabled && powerExecuted.Count == 0,
                "Disabled power setting must block SleepPc");

            sysEngine.SetPowerActionsEnabledForDevice("dev-sys-1", true);

            // Unsupported hibernate returns Unsupported
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.HibernatePc, Confirmed: true));
            var ackHibUnsupported = sent.Last().Payload!.Value.Deserialize<PcRemoteCommandAckPayload>(ProtocolJson.Options)!;
            assert(ackHibUnsupported.Status == PcRemoteAckStatuses.Unsupported && powerExecuted.Count == 0,
                "HibernatePc must report Unsupported when IsHibernateSupported is false");

            hibernateSupported = true;
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.SleepPc, Confirmed: true));
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.HibernatePc, Confirmed: true));
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.RestartPc, Confirmed: true));
            SendSysCmd(new PcRemoteCommandPayload("sess-sys", PcRemoteActions.ShutdownPc, Confirmed: true));
            assert(powerExecuted.SequenceEqual([PcRemoteActions.SleepPc, PcRemoteActions.HibernatePc, PcRemoteActions.RestartPc, PcRemoteActions.ShutdownPc]),
                "Confirmed power actions must send Executed ack and invoke mocked power executor in order");

            // AudioBridgeService phone-initiated MicToPc + client stop
            var audioSent = new List<(string Type, string? Mode)>();
            using var audioSvc = new Nexus.Runtime.Audio.AudioBridgeService(
                sendControlMessage: (_, type, payload, _) =>
                {
                    var el = JsonSerializer.SerializeToElement(payload, ProtocolJson.Options);
                    var mode = el.TryGetProperty("mode", out var m) ? m.GetString() : null;
                    audioSent.Add((type, mode));
                    return true;
                },
                isDeviceAuthorized: id => id == "dev-aud-1");

            audioSvc.HandleControlMessage(
                "dev-aud-1",
                AudioBridgeProtocolConstants.MsgClientRequest,
                JsonSerializer.SerializeToElement(new { action = "start", mode = AudioBridgeProtocolConstants.ModeMicToPc }, ProtocolJson.Options));
            assert(audioSvc.GetStatusSnapshot().IsActive &&
                   audioSvc.GetStatusSnapshot().Mode == AudioBridgeProtocolConstants.ModeMicToPc &&
                   audioSent.Any(a => a.Type == AudioBridgeProtocolConstants.MsgSessionRequest && a.Mode == AudioBridgeProtocolConstants.ModeMicToPc),
                "Client audio start request for mic_to_pc must initiate session");

            audioSvc.HandleControlMessage(
                "dev-aud-1",
                AudioBridgeProtocolConstants.MsgClientRequest,
                JsonSerializer.SerializeToElement(new { action = "stop", mode = AudioBridgeProtocolConstants.ModeMicToPc }, ProtocolJson.Options));
            assert(!audioSvc.GetStatusSnapshot().IsActive &&
                   audioSvc.GetStatusSnapshot().Mode == AudioBridgeProtocolConstants.ModeMicToPc == false &&
                   audioSent.Any(a => a.Type == AudioBridgeProtocolConstants.MsgSessionStop),
                "Client audio stop request must stop session and notify peer");

            // CallsEngine chunked snapshot assembly, live call state, dial command ack, and revocation purge
            var callsSent = new List<ProtocolEnvelope>();
            using var callsEngine = new Nexus.Runtime.Calls.CallsEngine(
                sendRawEnvelope: (_, _, raw) =>
                {
                    callsSent.Add(JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options)!);
                    return true;
                });

            callsEngine.OnPeerConnected("dev-call-1", [Capabilities.CallsV1], "sess-call-1");
            assert(!callsEngine.IsEnabledForDevice("dev-call-1"), "Calls must default to disabled opt-in");

            var (dialBlocked, _) = callsEngine.SendDial("dev-call-1", "+15551234567");
            assert(!dialBlocked, "Dial must be blocked when Calls opt-in is disabled");

            callsEngine.SetEnabledForDevice("dev-call-1", true);
            assert(callsSent.Any(e => e.Type == MessageTypes.CallsRequest), "Enabling Calls must request snapshot");

            var statusJson = JsonSerializer.SerializeToElement(
                new CallsStatusPayload(
                    1, DateTimeOffset.UtcNow.ToString("O"), true, true, true, true, true, true, true, "session_start",
                    SimAccounts: [new CallSimAccountDto("sim-1", "SIM 1 · Jio", "Jio", 1)],
                    HasWhatsApp: true),
                ProtocolJson.Options);
            callsEngine.HandleIncomingControlMessage("dev-call-1", "sess-call-1", MessageTypes.CallsStatus, "s1", null, statusJson, 512);
            assert(callsEngine.GetSnapshot("dev-call-1").AndroidStatus?.SimAccounts?.Count == 1 &&
                   callsEngine.GetSnapshot("dev-call-1").AndroidStatus?.HasWhatsApp == true,
                "SIM accounts and WhatsApp capability must persist on CallsStatus");

            // Chunk 0 of 2 contacts must NOT commit partially before chunk 1 arrives
            var cChunk0 = JsonSerializer.SerializeToElement(
                new CallsSnapshotPayload(2, "sync-c1", CallsSnapshotKinds.Contacts, 0, 2, 2,
                    Contacts: [new ContactEntryDto("ct1", "Asha", "+919800011122", "Mobile")]),
                ProtocolJson.Options);
            callsEngine.HandleIncomingControlMessage("dev-call-1", "sess-call-1", MessageTypes.CallsSnapshot, "s2", null, cChunk0, 300);
            assert(callsEngine.GetSnapshot("dev-call-1").Contacts.Count == 0, "Partial chunked contacts snapshot must not commit early");

            var cChunk1 = JsonSerializer.SerializeToElement(
                new CallsSnapshotPayload(3, "sync-c1", CallsSnapshotKinds.Contacts, 1, 2, 2,
                    Contacts: [new ContactEntryDto("ct2", "Ravi", "+919800033344", "Work")]),
                ProtocolJson.Options);
            callsEngine.HandleIncomingControlMessage("dev-call-1", "sess-call-1", MessageTypes.CallsSnapshot, "s3", null, cChunk1, 300);
            assert(callsEngine.GetSnapshot("dev-call-1").Contacts.Count == 2, "Complete multi-chunk contacts snapshot must commit atomically");

            var liveRinging = JsonSerializer.SerializeToElement(
                new CallsLiveStatePayload(4, DateTimeOffset.UtcNow.ToString("O"), CallsLiveStates.Ringing, "+919800011122", "Asha", DateTimeOffset.UtcNow.ToString("O"), true, true),
                ProtocolJson.Options);
            callsEngine.HandleIncomingControlMessage("dev-call-1", "sess-call-1", MessageTypes.CallsLiveState, "s4", null, liveRinging, 256);
            assert(callsEngine.GetSnapshot("dev-call-1").LiveCall?.CallState == CallsLiveStates.Ringing, "Live ringing call state must reflect");

            var (dialSent, dialErr) = callsEngine.SendDial("dev-call-1", "+919800011122", CallsProviders.Sim, "sim-1");
            assert(dialSent && dialErr is null, "Enabled Dial with valid number and SIM slot must send");
            var dialEnv = callsSent.Last();
            var dialCmd = dialEnv.Payload!.Value.Deserialize<CallsCommandPayload>(ProtocolJson.Options)!;
            assert(dialCmd.Provider == CallsProviders.Sim && dialCmd.SimId == "sim-1", "SIM provider and slot ID must propagate");
            var ackEl = JsonSerializer.SerializeToElement(
                new CallsCommandAckPayload(dialCmd.CommandId, CallsActions.Dial, CallsAckStatuses.Executed, "Calling +919800011122..."),
                ProtocolJson.Options);
            callsEngine.HandleIncomingControlMessage("dev-call-1", "sess-call-1", MessageTypes.CallsCommandAck, "ack1", dialEnv.Id, ackEl, 200);
            assert(!callsEngine.GetSnapshot("dev-call-1").IsCommandPending &&
                   callsEngine.GetSnapshot("dev-call-1").LastFeedback == "Calling +919800011122...",
                "Command ack correlated by ReplyTo must clear pending flag");

            var (smsSent, smsErr) = callsEngine.SendText("dev-call-1", "+919800011122", CallsProviders.WhatsApp);
            assert(smsSent && smsErr is null, "SendText with WhatsApp provider must send open_sms command");
            var smsCmd = callsSent.Last().Payload!.Value.Deserialize<CallsCommandPayload>(ProtocolJson.Options)!;
            assert(smsCmd.Action == CallsActions.OpenSms && smsCmd.Provider == CallsProviders.WhatsApp, "open_sms action and provider must match");
            var smsAckEl = JsonSerializer.SerializeToElement(
                new CallsCommandAckPayload(smsCmd.CommandId, CallsActions.OpenSms, CallsAckStatuses.Executed, "Opened chat"),
                ProtocolJson.Options);
            callsEngine.HandleIncomingControlMessage("dev-call-1", "sess-call-1", MessageTypes.CallsCommandAck, "ack2", callsSent.Last().Id, smsAckEl, 200);

            callsEngine.RevokePeer("dev-call-1");
            assert(!callsEngine.IsEnabledForDevice("dev-call-1") && callsEngine.GetSnapshot("dev-call-1").Contacts.Count == 0,
                "Revoking peer must purge opt-in, contacts, and live call data");
        }
        pass("PcRemoteEngine System/Power safety + AudioBridgeService phone-initiated mic_to_pc verified");

        // ScreenMirrorService + PcDisplayCastService control & session isolation
        {
            var sentTypes = new List<string>();
            using var screenSvc = new ScreenMirrorService(
                sendControlMessage: (_, type, _, _) => { sentTypes.Add(type); return true; },
                isDeviceAuthorized: devId => devId == "dev-sm-1");

            assert(screenSvc.RequestStartFromWindows("dev-sm-1") && sentTypes.Contains(MessageTypes.ScreenMirrorStartRequest),
                "RequestStartFromWindows must send screen.mirror.start.request");

            var acc = new ScreenMirrorSessionAcceptPayload("sm-sess-1", "tok123", "/ws/screen", 1080, 2336, 30, 1);
            screenSvc.HandleControlMessage("dev-sm-1", "s1", MessageTypes.ScreenMirrorSessionAccept,
                JsonSerializer.SerializeToElement(acc, ProtocolJson.Options));
            assert(screenSvc.CurrentSnapshot.State == ScreenMirrorState.Streaming && screenSvc.CurrentSnapshot.Width == 1080,
                "SessionAccept must transition ScreenMirrorService cleanly");

            screenSvc.SetAudioMuted(true);
            assert(screenSvc.CurrentSnapshot.IsAudioMuted,
                "SetAudioMuted(true) must reflect IsAudioMuted in ScreenMirrorStatusSnapshot");
            screenSvc.SetAudioMuted(false);
            assert(!screenSvc.CurrentSnapshot.IsAudioMuted,
                "SetAudioMuted(false) must unmute ScreenMirrorStatusSnapshot");

            screenSvc.OnDeviceRevoked("dev-sm-1");
            assert(screenSvc.CurrentSnapshot.State == ScreenMirrorState.Standby,
                "Device revocation must return ScreenMirrorService to Standby");

            var dispSent = new List<string>();
            var monitors = new[] { new PcDisplayMonitorDescriptor("DISPLAY1", "Display 1 (1920x1080)", 0, 0, 1920, 1080, true) };
            using var dispSvc = new PcDisplayCastService(
                sendControlMessage: (_, type, _, _) => { dispSent.Add(type); return true; },
                isDeviceAuthorized: devId => devId == "dev-disp-1",
                canInjectTouch: _ => false,
                enumerateMonitors: () => monitors);

            var (started, _) = dispSvc.StartSessionForDevice("dev-disp-1", "DISPLAY1");
            assert(started && dispSent.Contains(MessageTypes.PcDisplaySessionAccept) && dispSvc.CurrentSnapshot.IsStreaming,
                "StartSessionForDevice must send accept and mark streaming");
            dispSvc.StopSession("Done");
            assert(!dispSvc.CurrentSnapshot.IsStreaming && dispSent.Contains(MessageTypes.PcDisplaySessionStop),
                "StopSession must notify peer and reset state");
        }
        pass("ScreenMirrorService and PcDisplayCastService session lifecycle & revocation cleanup");

        // FeatureCapabilityRegistry + MainViewModel Quick Actions routing & settings persistence
        {
            var reg = new FeatureCapabilityRegistry();
            assert(reg.Resolve(FeatureCapabilityId.PhoneCalls, true, true).IsImplemented, "PhoneCalls must be implemented");
            assert(reg.Resolve(FeatureCapabilityId.FindMyDevice, true, true).IsImplemented, "FindMyDevice must be implemented");
            assert(reg.Resolve(FeatureCapabilityId.ScreenMirroring, true, true).IsImplemented, "ScreenMirroring must be implemented");
            assert(reg.Resolve(FeatureCapabilityId.SecondScreen, true, true).IsImplemented, "SecondScreen must be implemented");
            assert(reg.Resolve(FeatureCapabilityId.RemotePhoneControl, true, true).IsImplemented, "RemotePhoneControl must be implemented");
            assert(reg.Resolve(FeatureCapabilityId.WirelessInput, true, true).IsImplemented, "WirelessInput must be implemented");
            assert(reg.Resolve(FeatureCapabilityId.RemotePcControls, true, true).IsImplemented, "RemotePcControls must be implemented");

            var dir = Path.Combine(tempRoot, "qa-vm-test");
            var settingsStore = new DesktopSettingsStore(dir);
            var ctrl = new QuickActionsTestController("dev-qa-1", "Galaxy A16");
            await using var vm = new MainViewModel(ctrl, dispatcher, qrRenderer: _ => null, settingsStore: settingsStore);

            vm.OpenScreenMirrorWorkspaceCommand.Execute(null);
            assert(vm.IsToolsSelected && vm.ShowScreenMirrorWorkspace && !vm.ShowToolsList, "Mirror workspace must open inside Tools");

            vm.OpenPcDisplayWorkspaceCommand.Execute(null);
            assert(vm.IsToolsSelected && vm.ShowPcDisplayWorkspace && !vm.ShowScreenMirrorWorkspace, "Second screen workspace must open");

            vm.OpenPcRemoteWorkspaceCommand.Execute(null);
            assert(vm.IsToolsSelected && vm.ShowPcRemoteWorkspace, "PC Remote workspace must open");

            vm.PcRemoteEnabledForSelectedDevice = true;
            assert(settingsStore.Load().Settings.PcRemoteDeviceIds?.Contains("dev-qa-1", StringComparer.Ordinal) == true,
                "PcRemoteEnabledForSelectedDevice must persist cleanly");

            vm.PcRemotePowerActionsEnabledForSelectedDevice = false;
            assert(settingsStore.Load().Settings.PcRemotePowerDisabledDeviceIds?.Contains("dev-qa-1", StringComparer.Ordinal) == true,
                "PcRemotePowerActionsEnabledForSelectedDevice=false must persist cleanly");
            vm.PcRemotePowerActionsEnabledForSelectedDevice = true;

            vm.CallsEnabledForSelectedDevice = true;
            assert(settingsStore.Load().Settings.CallsDeviceIds?.Contains("dev-qa-1", StringComparer.Ordinal) == true,
                "CallsEnabledForSelectedDevice must persist cleanly");

            vm.OpenPhoneControlsCommand.Execute(null);
            assert(vm.IsHomeSelected && !vm.ShowPcRemoteWorkspace, "Control phone quick action must return to Home and highlight Phone controls");

            vm.CloseToolsWorkspaceCommand.Execute(null);
        }
        pass("FeatureCapabilityRegistry and MainViewModel Quick Actions routing & persistence");

        // Headless STA WPF XAML smoke check so missing StaticResource keys fail at test time
        {
            Exception? xamlEx = null;
            var sta = new Thread(() =>
            {
                try
                {
                    if (System.Windows.Application.Current is null)
                    {
                        var app = new Nexus.Desktop.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        app.InitializeComponent();
                    }
                    _ = new ScreenMirrorView();
                    _ = new PcDisplayView();
                    _ = new PcRemoteView();
                    var msgCtrl = new FakeMessagesTreeController("dev-msg-ui", "Pixel");
                    var msgStore = new DesktopSettingsStore(Path.Combine(tempRoot, "msg-xaml-test"));
                    msgStore.Save(new DesktopSettings(NotificationMirrorDeviceIds: ["dev-msg-ui"]));
                    var msgVm = new MainViewModel(msgCtrl, dispatcher, qrRenderer: _ => null, settingsStore: msgStore);
                    msgCtrl.EmitPost("k-ui-1", "com.whatsapp", "WhatsApp", "Akash", "Hello!", 2, DateTimeOffset.UtcNow, canReply: true, replyLabel: "Reply");
                    var msgView = new MessagesView { DataContext = msgVm };
                    msgView.Measure(new System.Windows.Size(1024, 720));
                    msgView.Arrange(new System.Windows.Rect(0, 0, 1024, 720));
                    msgView.UpdateLayout();
                    var listRoot = (UIElement)msgView.FindName("ListPaneRoot")!;
                    var detailRoot = (UIElement)msgView.FindName("DetailPaneRoot")!;
                    if (listRoot.Visibility != Visibility.Visible || detailRoot.Visibility != Visibility.Collapsed)
                    {
                        throw new InvalidOperationException($"MessagesView initial visibility wrong: list={listRoot.Visibility}, detail={detailRoot.Visibility}");
                    }
                    msgVm.OpenNotificationDetailCommand.Execute("dev-msg-ui::k-ui-1");
                    msgView.UpdateLayout();
                    if (listRoot.Visibility != Visibility.Collapsed || detailRoot.Visibility != Visibility.Visible)
                    {
                        throw new InvalidOperationException($"MessagesView detail-open visibility wrong: list={listRoot.Visibility}, detail={detailRoot.Visibility}");
                    }
                    msgVm.CloseNotificationDetailCommand.Execute(null);
                    msgView.UpdateLayout();
                    if (listRoot.Visibility != Visibility.Visible || detailRoot.Visibility != Visibility.Collapsed)
                    {
                        throw new InvalidOperationException($"MessagesView detail-close visibility wrong: list={listRoot.Visibility}, detail={detailRoot.Visibility}");
                    }
                    msgVm.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    _ = new HomeView();
                    _ = new ToolsView();
                    var callsView = new CallsView { DataContext = msgVm };
                    callsView.UpdateLayout();
                }
                catch (Exception ex)
                {
                    xamlEx = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            assert(xamlEx is null, $"WPF XAML views failed to instantiate: {xamlEx}");
        }
        pass("WPF XAML views instantiate cleanly against real NexusTheme resources");
    }

    private sealed class QuickActionsTestController : INexusHostController
    {
        private readonly string _deviceId;
        private readonly string _deviceName;
        private bool _pcRemoteEnabled;

        public QuickActionsTestController(string deviceId, string deviceName)
        {
            _deviceId = deviceId;
            _deviceName = deviceName;
            CurrentStatus = new HostStatusSnapshot(HostLifecycleState.Running, "host-qa", "TEST-PC", "PIN", "dir", 5443, ["https://127.0.0.1:5443"], false, [], null);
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
        public QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = null; return null; }
        public bool CancelPairing() => false;
        public bool ApprovePairing(string pairingId) => false;
        public bool RejectPairing(string pairingId) => false;
        public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices() =>
            [new TrustedDeviceRecord(_deviceId, _deviceName, "android", "spki", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)];
        public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() =>
            [new AuthenticatedSessionInfo("sess-qa", _deviceId, _deviceName, "android", DateTimeOffset.UtcNow, [Capabilities.DeviceFindV1, Capabilities.PcRemoteV1, Capabilities.ScreenMirrorV1, Capabilities.PcDisplayV1, Capabilities.DeviceControlsV1])];
        public Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default) =>
            Task.FromResult(new DisconnectDeviceOutcome(false, false, "n/a"));
        public bool RevokeDevice(string deviceId) => false;
        public SendMessageOutcome SendChatMessage(string deviceId, string text) => new(false);
        public bool SendPing(string deviceId) => false;
        public PcRemoteDeviceSnapshot GetPcRemoteSnapshot(string? deviceId) =>
            new(deviceId ?? _deviceId, true, _pcRemoteEnabled, 50, false, _pcRemoteEnabled ? "Active" : "Disabled");
        public bool IsPcRemoteEnabledForDevice(string deviceId) => _pcRemoteEnabled;
        public void SetPcRemoteEnabledForDevice(string deviceId, bool enabled) => _pcRemoteEnabled = enabled;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
