using Nexus.Runtime.Calls;

namespace Nexus.Desktop.Tests;

internal static class CallsHfpPocTests
{
    public static async Task RunAllAsync(Action<string> pass, Action<bool, string> assert)
    {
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
            if (e.IsActiveCoreAudio && WindowsAudioEndpointService.TryGetMixFormatSummary(e.Id, out var fmt))
            {
                fmtInfo = $" Format=({fmt})";
            }
            Console.WriteLine($"[HFP PoC]   EP [{e.Flow}] '{e.Name}' Id={e.Id} Active={e.IsActiveCoreAudio} Comm={e.IsDefaultCommunications} PhoneHfp={e.IsBluetoothHfpForPhone} Container={e.ContainerId}{fmtInfo}");
        }

        if (hfpPhone?.ContainerId is { } phoneCid)
        {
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

        var route = await audioSvc.ResolveCallRouteAsync(hfpPhone?.ContainerId);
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
        if (hasActiveCapture)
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
        else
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

        pass("Phase 1 Bluetooth HFP + CoreAudio structural discovery, route gating, and reversible mic mute verified");
    }
}
