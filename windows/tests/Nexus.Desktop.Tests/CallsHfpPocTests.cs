using Nexus.Runtime.Calls;
using Nexus.Core.Protocol;
using System.Text.Json;

namespace Nexus.Desktop.Tests;

internal static class CallsHfpPocTests
{
    public static async Task RunAllAsync(Action<string> pass, Action<bool, string> assert, bool testHardwareMute = true)
    {
        var samples = new float[] { 0, -0.25f, 0.125f, float.NaN, float.PositiveInfinity };
        assert(WindowsAudioEndpointService.MeasureFloatPeak(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan())) == 0.25f,
            "Read a negative mic peak and ignore non-finite samples");
        assert(WindowsAudioEndpointService.MeasureFloatPeak(new byte[640]) == 0,
            "A full packet of zeroes is silent even without the WASAPI silent flag");
        pass("Microphone signal detection");

        const CallAudioTarget pc = CallAudioTarget.Pc, handset = CallAudioTarget.Phone;
        var routing = new CallAudioSwitchPolicy(preferPc: false);
        CallAudioTarget? Next(double seconds, CallAudioTarget current, CallAudioTarget? request = null) =>
            routing.Next(TimeSpan.FromSeconds(seconds), current, request);
        assert(Next(0, handset) == null && Next(14, handset) == null, "Respect handset answers");
        assert(Next(30, handset, pc) == pc && Next(31, pc, pc) == null, "Move to PC once on request");
        assert(Next(35, pc, handset) == handset && Next(36, handset) == null &&
            Next(40, handset, pc) == pc, "Repeated handovers in one call");
        routing = new(preferPc: true);
        assert(Next(0, handset) == pc && Next(2, handset) == null &&
            Next(3, handset) == null && Next(6, handset) == null && Next(7, handset, pc) == pc,
            "Never auto-retry against a multipoint headset, allow an explicit transfer");
        routing = new(preferPc: true);
        assert(Next(0, handset) == pc && Next(1, pc) == null && Next(5, handset) == null,
            "Do not undo a switch back to phone");
        routing = new(preferPc: true);
        assert(Next(0, handset, handset) == null && Next(4, handset) == null, "Manual choice cancels automatic routing");
        pass("Handset, headset and desktop routing with manual transfers");

        assert(!RelayHealth.HasRecentFrames(-1, -1, 500) && !RelayHealth.HasRecentFrames(10, 1500, 1600)
            && RelayHealth.HasRecentFrames(1500, 1500, 1600), "Require recent data in both directions");
        var health = new RelayHealth();
        health.Started(0);
        assert(!health.CanStart && !health.ShouldReopen(false, 1500) && health.ShouldReopen(false, 1700),
            "Wait for Bluetooth startup before reopening");
        health.Started(1800);
        assert(!health.ShouldReopen(false, 3500) && health.IsStalled && !health.CanStart, "Bound zero-frame recovery");
        health.Reset();
        assert(health.CanStart && !health.IsStalled, "Fresh handles on next transfer");
        health.Started(4000);
        assert(!health.ShouldReopen(true, 6000) && !health.ShouldReopen(false, 6500) &&
            health.ShouldReopen(false, 8200), "Recover a mid-call stall");
        pass("HFP frame health and recovery across route changes");

        var phone = new PhoneLineTransportCandidate("line", "My Phone");
        assert(CallTransportService.IsUniquePhone([phone], "my phone", "line"), "Matching native line");
        assert(!CallTransportService.IsUniquePhone([phone], "My", "line"), "No partial match for native answer");
        assert(!CallTransportService.IsUniquePhone([phone], "My Phone", "other"), "Wrong registered line");
        assert(!CallTransportService.IsUniquePhone([phone, phone with { DeviceId = "other" }], "My Phone", "line"),
            "Ambiguous phones must use the paired Android channel");
        pass("Native Bluetooth answer selection");
        var recovery = new CallLineRecovery();
        assert(!recovery.ShouldReconnect(true, true, true), "Never reconnect a valid line");
        for (var i = 0; i < 5; i++)
            assert(!recovery.ShouldReconnect(false, false, true), "Wait through short line changes");
        assert(recovery.ShouldReconnect(false, false, true) && !recovery.ShouldReconnect(false, false, true),
            "Reconnect a stale Windows line only once automatically");
        assert(recovery.ShouldReconnect(false, true, true), "Permit deliberate retry after failure");
        recovery = new();
        for (int i = 0; i < 18; i++)
            assert(!recovery.ShouldReconnect(false, false, false), "No takeover after an earbud answer");
        assert(recovery.ShouldReconnect(false, true, false), "Allow manual takeover of a headset call");
        pass("Recovery after a Bluetooth service restart");

        var sent = new List<string>();
        using (var engine = new CallsEngine((_, _, json) => { sent.Add(json); return true; }))
        {
            engine.SetEnabledForDevice("phone", true);
            engine.OnPeerConnected("phone", [Capabilities.CallsV1], "session");
            var now = DateTimeOffset.UtcNow.ToString("O");
            void Receive<T>(string type, T body) => engine.HandleIncomingControlMessage(
                "phone", "session", type, null, null, JsonSerializer.SerializeToElement(body, ProtocolJson.Options), 256);
            Receive(MessageTypes.CallsStatus, new CallsStatusPayload(1, now, true, true, true, true, true, true, true));
            Receive(MessageTypes.CallsLiveState, new CallsLiveStatePayload(1, now, CallsLiveStates.Ringing, CanAnswer: true));
            sent.Clear();
            assert((await engine.SendAnswerAsync("phone")).Sent && sent.Count == 1 &&
                sent[0].Contains(MessageTypes.CallsCommand), "Android fallback should send one answer");
            Receive(MessageTypes.CallsLiveState, new CallsLiveStatePayload(2, now, CallsLiveStates.Idle));
            assert(!(await engine.SendAnswerAsync("phone")).Sent && sent.Count == 1, "Do not answer a finished call");
        }
        pass("Android answer fallback and stale call protection");

        var btId = Guid.NewGuid();
        var audioId = Guid.NewGuid();
        WindowsAudioEndpointInfo Endpoint(string id, Guid group, AudioEndpointFlow flow) =>
            new(id, "Audio (Test Phone Hands-Free HF Audio)", flow, group, "", @"BTHHFENUM\BthHFPAudio",
                true, true, false, false);
        var speaker = Endpoint("speaker", audioId, AudioEndpointFlow.Render);
        var mic = Endpoint("mic", audioId, AudioEndpointFlow.Capture);
        int Matches(params WindowsAudioEndpointInfo[] devices) =>
            WindowsAudioEndpointService.MatchPhoneEndpoints(devices, btId, "Test Phone")
                .Count(e => e.IsBluetoothHfpForPhone);
        assert(Matches(speaker, mic) == 2, "A separate audio container must resolve both phone endpoints");
        assert(Matches(speaker, mic with { ContainerId = Guid.NewGuid() }) == 0, "Never mix two devices");
        var other = Guid.NewGuid();
        assert(Matches(speaker, mic, speaker with { ContainerId = other }, mic with { ContainerId = other }) == 0,
            "Ambiguous phone names must not select another device");
        assert(Matches(speaker, mic, speaker with { ContainerId = btId }) == 1, "Exact identity takes priority");
        assert(Matches(speaker, mic with { ParentDeviceId = "USB" }) == 0, "Ignore non-HFP devices");
        pass("Phone audio container matching");

        var laptop = speaker with { Id = "laptop", IsActiveCoreAudio = true, IsBluetoothHfpForPhone = false };
        var buds = laptop with { Id = "buds", IsDefaultCommunications = true };
        var handsetEndpoint = buds with { Id = "phone", IsBluetoothHfpForPhone = true };
        assert(WindowsAudioEndpointService.SelectLocalEndpoint([handsetEndpoint, laptop, buds], null) == buds,
            "Use the Windows communications headset, never the phone itself");
        assert(WindowsAudioEndpointService.SelectLocalEndpoint([laptop, buds], laptop.Id) == laptop,
            "An explicit laptop choice wins over the default headset");
        assert(WindowsAudioEndpointService.SelectLocalEndpoint([laptop, buds with { IsActiveCoreAudio = false }], buds.Id) == laptop,
            "Fall back if the preferred headset disconnects");
        assert(WindowsAudioEndpointService.SelectLocalEndpoint([laptop, buds], buds.Id) == buds,
            "Restore an explicit headset when it reconnects");
        pass("Multipoint headset preferences and device fallback");

        using var btMonitor = new WindowsBluetoothHfpMonitor(msg => Console.WriteLine(msg));
        using var audioSvc = new WindowsAudioEndpointService(msg => Console.WriteLine(msg));

        btMonitor.StartWatching();
        audioSvc.StartWatching();

        var btDevices = await btMonitor.QueryPairedDevicesAsync(probeRfcommServices: true);
        var hfpPhone = btDevices
            .Where(d => d.SupportsHfpAudioGateway && d.ContainerId.HasValue)
            .OrderByDescending(d => d.IsConnected)
            .FirstOrDefault();

        Console.WriteLine($"[HFP PoC] Paired BT devices={btDevices.Count}, HFP-AG devices={btDevices.Count(d => d.SupportsHfpAudioGateway)}");
        foreach (var d in btDevices)
        {
            Console.WriteLine($"[HFP PoC]   BT Name='{d.Name}' Connected={d.IsConnected} AG(0x111F)={d.SupportsHfpAudioGateway} Container={d.ContainerId}");
        }

        var endpoints = await audioSvc.EnumerateEndpointsAsync(hfpPhone?.ContainerId);
        Console.WriteLine($"[HFP PoC] CoreAudio endpoints={endpoints.Count}, HFP-matched={endpoints.Count(e => e.IsBluetoothHfpForPhone)}");
        foreach (var e in endpoints)
        {
            var expectedFlow = e.Id.StartsWith("{0.0.1.", StringComparison.OrdinalIgnoreCase)
                ? AudioEndpointFlow.Capture
                : AudioEndpointFlow.Render;
            assert(e.Flow == expectedFlow,
                $"CoreAudio IMMEndpoint flow mismatch for '{e.Name}' ({e.Id}): got {e.Flow}, expected {expectedFlow}");
            var fmtInfo = string.Empty;
            if (e.IsActiveCoreAudio)
            {
                assert(WindowsAudioEndpointService.TryGetMixFormatSummary(e.Id, out var fmt),
                    $"Could not configure communications audio on {e.Name}");
                fmtInfo = $" Format=({fmt})";
                if (WindowsAudioEndpointService.TryReadEndpointLevel(e.Id, out var mute, out var level))
                    Console.WriteLine($"[Audio level] {e.Name} muted={mute} level={level:P0}");
            }
            Console.WriteLine($"[HFP PoC]   EP [{e.Flow}] '{e.Name}' Id={e.Id} Active={e.IsActiveCoreAudio} Comm={e.IsDefaultCommunications} PhoneHfp={e.IsBluetoothHfpForPhone} Container={e.ContainerId}{fmtInfo}");
        }

        if (hfpPhone?.ContainerId is { } phoneCid)
        {
            var ids = await audioSvc.FindHfpEndpointIdsByContainerAsync(phoneCid, hfpPhone.Name);
            Console.WriteLine($"[HFP PoC] Phone render={ids.RenderId}, capture={ids.CaptureId}");
            var pnpAudio = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                "System.Devices.ClassGuid:=\"{c166523c-fe0c-4a94-a586-f1a80cfbbf3e}\"",
                ["System.Devices.ContainerId", "{4340A6C5-93FA-4706-972C-7B648008A5A7} 8"],
                Windows.Devices.Enumeration.DeviceInformationKind.Device);
            foreach (var p in pnpAudio)
            {
                if (p.Properties.TryGetValue("System.Devices.ContainerId", out var c) && c is Guid g && g == phoneCid)
                {
                    var mmId = p.Id.Contains("MMDEVAPI\\", StringComparison.OrdinalIgnoreCase)
                        ? p.Id[(p.Id.IndexOf("MMDEVAPI\\", StringComparison.OrdinalIgnoreCase) + 9)..]
                        : p.Id;
                    var gotState = WindowsAudioEndpointService.TryGetEndpointStateDirect(mmId, out var st);
                    Console.WriteLine($"[HFP PoC]   Matched PnP HFP EP '{p.Name}' mmId={mmId} DirectGetState={gotState} state=0x{st:X}");
                }
            }
        }

        var route = await audioSvc.ResolveCallRouteAsync(hfpPhone?.ContainerId, phoneName: hfpPhone?.Name);
        assert(!route.AvailableSpeakers.Any(e => e.Id == route.PhoneHfpRenderEndpoint?.Id) &&
               !route.AvailableMicrophones.Any(e => e.Id == route.PhoneHfpCaptureEndpoint?.Id),
            "Phone audio cannot be used as its own local speaker or microphone");
        Console.WriteLine($"[HFP PoC] Resolved route: HfpReady={route.IsBluetoothHfpAudioReady} CanMute={route.CanMuteMicrophone} Muted={route.IsMicrophoneMuted} Summary='{route.StatusSummary}'");

        // Unverified / nonexistent capture endpoint MUST be rejected safely
        assert(!audioSvc.TrySetMicrophoneMute(null, true, out _), "Null microphone endpoint must fail mute");
        assert(!audioSvc.TrySetMicrophoneMute("invalid-endpoint-id", true, out _), "Unknown microphone endpoint must fail mute");

        var inactiveHfpCap = endpoints.FirstOrDefault(e => e.Flow == AudioEndpointFlow.Capture && e.IsBluetoothHfpForPhone && !e.IsActiveCoreAudio);
        if (inactiveHfpCap is not null)
        {
            assert(!audioSvc.TrySetMicrophoneMute(inactiveHfpCap.Id, true, out _),
                "Unplugged/inactive HFP microphone endpoint must reject mute");
        }

        // If an active capture endpoint exists on this PC, route resolution MUST surface it and reversible mute MUST run
        var hasActiveCapture = endpoints.Any(e => e.Flow == AudioEndpointFlow.Capture && e.IsActiveCoreAudio && !e.IsBluetoothHfpForPhone);
        if (testHardwareMute && hasActiveCapture)
        {
            assert(route.TargetMicrophoneEndpoint is { IsActiveCoreAudio: true },
                "Active local microphone endpoint must be resolved as TargetMicrophoneEndpoint");
            var activeMic = route.TargetMicrophoneEndpoint!;
            assert(WindowsAudioEndpointService.TryGetEndpointMute(activeMic.Id, out var originalMute),
                "Must be able to read initial hardware mute state of active microphone");
            try
            {
                assert(audioSvc.TrySetMicrophoneMute(activeMic.Id, !originalMute, out var err) && err is null,
                    $"Verified active microphone mute toggle must succeed: {err}");
                assert(WindowsAudioEndpointService.TryGetEndpointMute(activeMic.Id, out var toggledMute) &&
                       toggledMute == !originalMute,
                    "Hardware mute state must match requested toggle");
                Console.WriteLine($"[HFP PoC] Reversible hardware mute verified on '{activeMic.Name}' (restoring original={originalMute})");
            }
            finally
            {
                audioSvc.TrySetMicrophoneMute(activeMic.Id, originalMute, out _);
                audioSvc.StopHfpAudioRelay();
            }
        }
        else if (testHardwareMute)
        {
            Console.WriteLine("[HFP PoC] SKIPPED reversible mic mute: no active local capture endpoint on this PC.");
        }

        // Verify StartHfpAudioRelay safely rejects inactive endpoints and self-looping endpoints
        assert(!audioSvc.StartHfpAudioRelay("missing-1", "missing-2", "missing-3", "missing-4", out var relayErr) &&
               !string.IsNullOrWhiteSpace(relayErr),
            "StartHfpAudioRelay must reject inactive or missing endpoints");
        assert(!audioSvc.StartHfpAudioRelay("same-cap", "spk", "same-cap", "hfp-ren", out var selfLoopErr) &&
               !string.IsNullOrWhiteSpace(selfLoopErr),
            "StartHfpAudioRelay must reject self-looping capture/mic endpoints");

        // Verify multi-paired-device selection prefers connected matching phone over disconnected first entry
        var fakeDevices = new[]
        {
            new BluetoothHfpDeviceInfo("id-1", "Redmi 11 Prime 5G", "AA", Guid.NewGuid(), false, true, false),
            new BluetoothHfpDeviceInfo("id-2", "Galaxy A16 5G", "BB", Guid.NewGuid(), true, true, false)
        };
        assert(CallsAudioCoordinator.SelectMatchingHfpDevice(fakeDevices, "Galaxy A16 5G")?.DeviceId == "id-2",
            "SelectMatchingHfpDevice must pick connected matching phone");
        assert(CallsAudioCoordinator.SelectMatchingHfpDevice(fakeDevices, null)?.DeviceId == "id-2",
            "SelectMatchingHfpDevice must prefer connected HFP-AG device when name is absent");

        // Verify PackageIdentity probe returns a valid Win32 status (15700 unpackaged or 122 packaged)
        var rawPkgStatus = PackageIdentity.ProbeRawStatus();
        assert(rawPkgStatus == 15700 || rawPkgStatus == 122,
            $"Unexpected GetCurrentPackageFullName status: {rawPkgStatus}");
        Console.WriteLine($"[HFP PoC] PackageIdentity: HasPackageIdentity={PackageIdentity.HasPackageIdentity} (raw={rawPkgStatus})");

        // Verify PhoneLineTransportDevice discovery works without package identity
        using var transportSvc = new CallTransportService(msg => Console.WriteLine(msg));
        var transports = await transportSvc.FindTransportsAsync();
        Console.WriteLine($"[HFP PoC] PhoneLineTransportDevice candidates={transports.Count}");
        foreach (var t in transports)
        {
            Console.WriteLine($"[HFP PoC]   Transport Name='{t.Name}' Id={t.DeviceId}");
        }

        // Verify transport matching logic
        var fakeTransports = new[]
        {
            new PhoneLineTransportCandidate("t-1", "Pixel 8"),
            new PhoneLineTransportCandidate("t-2", "Galaxy S24")
        };
        assert(CallTransportService.SelectMatchingTransport(fakeTransports, "Galaxy S24")?.DeviceId == "t-2",
            "SelectMatchingTransport must prefer exact name match");
        assert(CallTransportService.SelectMatchingTransport(fakeTransports, "Pixel")?.DeviceId == "t-1",
            "SelectMatchingTransport must fall back to fuzzy name match");

        pass("Bluetooth HFP discovery and call audio routing checks");
    }
}
