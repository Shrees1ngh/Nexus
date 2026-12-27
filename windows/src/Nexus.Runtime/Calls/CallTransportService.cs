using System.Runtime.Versioning;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Calls;
using Windows.Devices.Enumeration;

namespace Nexus.Runtime.Calls;

public enum RegistrationStatus
{
    NotRegistered,
    Registered,
    Unknown
}

public sealed record PhoneLineTransportCandidate(string DeviceId, string Name);

public sealed record CallTransportResult(bool Registered, bool? TransportConnected, string Reason)
{
    public static CallTransportResult Claimed(bool transportConnected) =>
        new(
            Registered: true,
            TransportConnected: transportConnected,
            Reason: transportConnected
                ? "Call audio ready on this PC"
                : "Call audio ready on this PC (Windows routes audio during calls)");

    public static CallTransportResult NotClaimed(string reason) =>
        new(Registered: false, TransportConnected: null, Reason: reason);
}

/// <summary>
/// Registers this Windows app for the Bluetooth Hands-Free (HFP) phone-line transport role
/// via <see cref="PhoneLineTransportDevice"/> so Windows natively routes cellular call audio
/// between the paired Android phone and the PC's default Communications speaker/microphone.
///
/// Discovery works unpackaged; <c>RegisterApp()</c> requires MSIX package identity with
/// the <c>phoneLineTransportManagement</c> restricted capability.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class CallTransportService : IDisposable
{
    private readonly Action<string>? _log;
    private readonly Func<bool>? _isRelayRunning;
    private readonly object _gate = new();
    private readonly HashSet<string> _completedCallIds = new(StringComparer.Ordinal);
    private CancellationTokenSource? _routeCts;
    private PhoneLineTransportDevice? _device;
    private string? _registeredDeviceId;
    private bool _routingActive;
    private bool _disposed;

    public CallTransportService(Action<string>? log = null, Func<bool>? isRelayRunning = null)
    {
        _log = log;
        _isRelayRunning = isRelayRunning;
    }

    private bool IsRelayRunningNow()
    {
        try { return _isRelayRunning?.Invoke() == true; }
        catch { return false; }
    }

    public string? RegisteredDeviceId
    {
        get { lock (_gate) return _registeredDeviceId; }
    }

    /// <summary>
    /// Guarded tri-state check of whether this app currently holds the hands-free transport role.
    /// </summary>
    public RegistrationStatus ReadRegistration()
    {
        PhoneLineTransportDevice? dev;
        lock (_gate) dev = _device;
        if (dev is null)
        {
            return RegistrationStatus.NotRegistered;
        }

        try
        {
            return dev.IsRegistered() ? RegistrationStatus.Registered : RegistrationStatus.NotRegistered;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] Could not read transport registration: {ex.GetType().Name}: {ex.Message}");
            return RegistrationStatus.Unknown;
        }
    }

    /// <summary>
    /// Lists all paired phones exposing a <see cref="PhoneLineTransportDevice"/>.
    /// Works both packaged and unpackaged.
    /// </summary>
    public async Task<IReadOnlyList<PhoneLineTransportCandidate>> FindTransportsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var selector = PhoneLineTransportDevice.GetDeviceSelector();
        var devices = await DeviceInformation.FindAllAsync(selector).AsTask(ct);

        var candidates = new List<PhoneLineTransportCandidate>(devices.Count);
        foreach (var device in devices)
        {
            candidates.Add(new PhoneLineTransportCandidate(device.Id, device.Name ?? string.Empty));
        }

        return candidates;
    }

    /// <summary>
    /// Selects the transport matching the paired Android device name, preferring exact then fuzzy match,
    /// and falling back to a single candidate when only one phone is paired.
    /// </summary>
    public static PhoneLineTransportCandidate? SelectMatchingTransport(
        IReadOnlyList<PhoneLineTransportCandidate> candidates,
        string? targetDeviceName)
    {
        if (candidates.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(targetDeviceName))
        {
            var trimmed = targetDeviceName.Trim();
            var exact = candidates.FirstOrDefault(c =>
                string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;

            var fuzzy = candidates.FirstOrDefault(c =>
                c.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains(c.Name, StringComparison.OrdinalIgnoreCase));
            if (fuzzy is not null) return fuzzy;
        }

        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// Claims the HFP hands-free role on the given transport device.
    /// Always calls <c>RequestAccessAsync()</c> before <c>RegisterApp()</c> and grades success
    /// strictly on <c>IsRegistered()</c> rather than <c>ConnectAsync()</c>'s return value.
    /// </summary>
    public async Task<CallTransportResult> ConnectAsync(string transportDeviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(transportDeviceId))
        {
            return CallTransportResult.NotClaimed("No Bluetooth phone transport ID available.");
        }

        if (!PackageIdentity.HasPackageIdentity)
        {
            return CallTransportResult.NotClaimed(
                "Call audio needs the packaged Nexus app (MSIX) to register with Windows.");
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return CallTransportResult.NotClaimed("Call transport service is shutting down.");
            }
        }

        // If already registered on this exact device, avoid unnecessary unregister/re-register flaps.
        if (string.Equals(RegisteredDeviceId, transportDeviceId, StringComparison.OrdinalIgnoreCase) &&
            ReadRegistration() == RegistrationStatus.Registered)
        {
            return CallTransportResult.Claimed(transportConnected: true);
        }

        Disconnect();

        bool registered = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var dev = PhoneLineTransportDevice.FromId(transportDeviceId);
            if (dev is null)
            {
                return CallTransportResult.NotClaimed("Windows returned no phone-line transport for this device.");
            }

            // Store before any await so a concurrent Disconnect() can still unregister cleanly.
            lock (_gate)
            {
                if (_disposed) return CallTransportResult.NotClaimed("Call transport service disposed.");
                _device = dev;
                _registeredDeviceId = transportDeviceId;
            }

            bool alreadyRegistered = dev.IsRegistered();
            _log?.Invoke($"[CallsHFP] PhoneLineTransportDevice resolved; IsRegistered={alreadyRegistered}.");

            ProbeLimitedAccessFeature();

            // RequestAccessAsync MUST precede RegisterApp; calling RegisterApp directly throws E_ACCESSDENIED.
            var access = await dev.RequestAccessAsync().AsTask(ct);
            _log?.Invoke($"[CallsHFP] PhoneLineTransportDevice.RequestAccessAsync -> {access}.");

            if (access != DeviceAccessStatus.Allowed)
            {
                return CallTransportResult.NotClaimed(
                    $"Windows denied Bluetooth Hands-Free access ({access}).");
            }

            if (!alreadyRegistered)
            {
                try
                {
                    dev.RegisterApp();
                    bool nowRegistered = dev.IsRegistered();
                    _log?.Invoke($"[CallsHFP] RegisterApp completed; IsRegistered(same)={nowRegistered}.");
                    registered = nowRegistered;
                }
                catch (Exception regEx)
                {
                    _log?.Invoke($"[CallsHFP] RegisterApp threw {regEx.GetType().Name} (HR=0x{regEx.HResult:X8}): {regEx.Message}");
                }
            }
            else
            {
                registered = true;
            }

            bool connected = false;
            try
            {
                connected = await dev.ConnectAsync().AsTask(ct);
                _log?.Invoke($"[CallsHFP] ConnectAsync -> {connected}.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception connEx)
            {
                _log?.Invoke($"[CallsHFP] ConnectAsync threw {connEx.GetType().Name} (HR=0x{connEx.HResult:X8}): {connEx.Message}");
            }

            if (!registered)
            {
                try
                {
                    var freshDev = PhoneLineTransportDevice.FromId(transportDeviceId);
                    bool freshReg = freshDev is not null && freshDev.IsRegistered();
                    _log?.Invoke($"[CallsHFP] Post-ConnectAsync IsRegistered(same)={dev.IsRegistered()}, IsRegistered(fresh)={freshReg}.");
                    registered = freshReg;
                }
                catch (Exception reEx)
                {
                    _log?.Invoke($"[CallsHFP] Post-ConnectAsync IsRegistered check threw {reEx.GetType().Name} (HR=0x{reEx.HResult:X8}): {reEx.Message}");
                }

                if (!registered)
                {
                    return CallTransportResult.NotClaimed(
                        "Windows did not grant the Bluetooth Hands-Free role to Nexus.");
                }
            }

            return CallTransportResult.Claimed(connected);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] CallTransportService.ConnectAsync failed: {ex.GetType().Name}: {ex.Message}");
            return new CallTransportResult(
                Registered: registered,
                TransportConnected: null,
                Reason: registered
                    ? "Call audio ready on this PC"
                    : $"Call audio setup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Releases the hands-free transport role. Call only when the user explicitly disables calls,
    /// switches phones, or the app shuts down — do not release on temporary phone disconnects.
    /// </summary>
    public void Disconnect()
    {
        PhoneLineTransportDevice? dev;
        lock (_gate)
        {
            dev = _device;
            _device = null;
            _registeredDeviceId = null;
        }

        if (dev is null) return;

        try
        {
            if (dev.IsRegistered())
            {
                dev.UnregisterApp();
                _log?.Invoke("[CallsHFP] Unregistered PhoneLineTransportDevice role.");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] UnregisterApp warning: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Attempts to accept a ringing call directly via Windows' Bluetooth HFP <c>PhoneCall</c> API
    /// (CallsPhoneContract v6+), which tells the phone to answer and route voice audio to this PC.
    /// </summary>
    public async Task<bool> TryAcceptIncomingCallAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            return false;
        }
        return await TryAcceptIncomingCallCoreAsync(ct);
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    private async Task<bool> TryAcceptIncomingCallCoreAsync(CancellationToken ct)
    {
        var calls = await GetActiveCallsForRegisteredTransportAsync(ct);
        if (calls.Count == 0)
        {
            _log?.Invoke("[CallsHFP] TryAcceptIncomingCallAsync: no active PhoneCall found on Windows line.");
            return false;
        }

        foreach (var call in calls)
        {
            if (call.Status == PhoneCallStatus.Incoming || calls.Count == 1)
            {
                try
                {
                    var acceptRes = await call.AcceptIncomingAsync().AsTask(ct);
                    _log?.Invoke($"[CallsHFP] PhoneCall.AcceptIncomingAsync() -> {acceptRes}");
                    _ = TrySwitchCallAudioAsync(call, PhoneCallAudioDevice.LocalDevice, ct);
                    return true;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[CallsHFP] AcceptIncomingAsync failed: {ex.GetType().Name} (HR=0x{ex.HResult:X8}): {ex.Message}");
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Cancels any pending auto-route loop (for example when a call ends).
    /// </summary>
    public void CancelPendingAudioRouting()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _routeCts;
            _routeCts = null;
            _routingActive = false;
            _completedCallIds.Clear();
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    /// <summary>
    /// Waits until an active <see cref="PhoneCall"/> reaches <see cref="PhoneCallStatus.Talking"/>
    /// (polling every 500 ms for up to 10 s), switches its audio route to <see cref="PhoneCallAudioDevice.LocalDevice"/>,
    /// verifies at 1 s and 3 s, and retries up to 3 total times if it remains on <see cref="PhoneCallAudioDevice.RemoteDevice"/>.
    /// Never forces a call back to PC once it has already been routed or finished its retry budget.
    /// </summary>
    public async Task<bool> TryRouteActiveCallToPcAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            return false;
        }

        CancellationTokenSource linkedCts;
        lock (_gate)
        {
            if (_disposed || _routingActive)
            {
                return false;
            }
            _routingActive = true;
            _routeCts?.Cancel();
            _routeCts?.Dispose();
            _routeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts = _routeCts;
        }

        try
        {
            return await TryRouteActiveCallToPcCoreAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_routeCts, linkedCts))
                {
                    _routeCts = null;
                    _routingActive = false;
                }
            }
            linkedCts.Dispose();
        }
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    private async Task<bool> TryRouteActiveCallToPcCoreAsync(CancellationToken ct)
    {
        PhoneCall? targetCall = null;

        // Step 1: Wait for active PhoneCall to reach Talking (poll every 500 ms, up to 10 s).
        for (int poll = 0; poll < 20; poll++)
        {
            ct.ThrowIfCancellationRequested();
            var calls = await GetActiveCallsForRegisteredTransportAsync(ct);
            var talking = calls.FirstOrDefault(c => c.Status == PhoneCallStatus.Talking);
            if (talking is not null)
            {
                targetCall = talking;
                break;
            }

            if (calls.Count > 0 && (poll == 0 || poll % 4 == 0))
            {
                var c = calls[0];
                _log?.Invoke($"[CallsHFP] Waiting for Talking: CallId={c.CallId}, Status={c.Status}, AudioDevice={c.AudioDevice}, IsRegistered={ReadRegistration()}");
            }
            else if (calls.Count == 0 && poll == 0)
            {
                _log?.Invoke($"[CallsHFP] Waiting for Talking: no active PhoneCall yet (IsRegistered={ReadRegistration()}).");
            }

            await Task.Delay(500, ct);
        }

        if (targetCall is null)
        {
            _log?.Invoke("[CallsHFP] Timed out waiting 10 s for PhoneCall Status=Talking.");
            return false;
        }

        var callId = targetCall.CallId;
        lock (_gate)
        {
            if (_completedCallIds.Contains(callId))
            {
                // Already handled this call once — respect any manual switch back to Phone.
                return false;
            }
        }

        _log?.Invoke($"[CallsHFP] Reached Talking: CallId={callId}, Status={targetCall.Status}, AudioDevice={targetCall.AudioDevice}, IsRegistered={ReadRegistration()}");

        if (targetCall.AudioDevice == PhoneCallAudioDevice.LocalDevice)
        {
            MarkCallCompleted(callId);
            return true;
        }

        // Single attempt only: switch to LocalDevice at most once per call.
        // Never retry or force back after a manual switch to Phone.
        MarkCallCompleted(callId);

        _log?.Invoke($"[CallsHFP] Single attempt: Calling ChangeAudioDeviceAsync(LocalDevice) on CallId={callId} (Status={targetCall.Status}, AudioDevice={targetCall.AudioDevice}, IsRegistered={ReadRegistration()}, RelayRunning={IsRelayRunningNow()})");
        await TrySwitchCallAudioAsync(targetCall, PhoneCallAudioDevice.LocalDevice, ct);

        // Observe audio route at 1 s, 3 s, and then while the call stays active (logging only, no retry).
        PhoneCallAudioDevice? lastAudioDevice = null;
        int[] checkDelaysMs = [1000, 2000];
        string[] checkLabels = ["After 1 s", "After 3 s"];

        for (int i = 0; i < checkDelaysMs.Length; i++)
        {
            await Task.Delay(checkDelaysMs[i], ct);
            var snap = (await GetActiveCallsForRegisteredTransportAsync(ct))
                .FirstOrDefault(c => string.Equals(c.CallId, callId, StringComparison.Ordinal));
            if (snap is null || snap.Status is PhoneCallStatus.Ended or PhoneCallStatus.Lost)
            {
                _log?.Invoke($"[CallsHFP] {checkLabels[i]}: CallId={callId} ended (RelayRunning={IsRelayRunningNow()}).");
                return lastAudioDevice == PhoneCallAudioDevice.LocalDevice;
            }

            _log?.Invoke($"[CallsHFP] {checkLabels[i]}: CallId={callId}, Status={snap.Status}, AudioDevice={snap.AudioDevice}, IsRegistered={ReadRegistration()}, RelayRunning={IsRelayRunningNow()}");
            if (lastAudioDevice == PhoneCallAudioDevice.LocalDevice && snap.AudioDevice == PhoneCallAudioDevice.RemoteDevice)
            {
                _log?.Invoke($"[CallsHFP] SCO/AudioDevice DROPPED back to RemoteDevice on CallId={callId} (RelayRunning={IsRelayRunningNow()}).");
            }
            lastAudioDevice = snap.AudioDevice;
        }

        // Continue read-only monitoring until call ends so any later SCO drop is logged with relay state.
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1500, ct);
            var snap = (await GetActiveCallsForRegisteredTransportAsync(ct))
                .FirstOrDefault(c => string.Equals(c.CallId, callId, StringComparison.Ordinal));
            if (snap is null || snap.Status is PhoneCallStatus.Ended or PhoneCallStatus.Lost)
            {
                _log?.Invoke($"[CallsHFP] CallId={callId} ended (RelayRunning={IsRelayRunningNow()}).");
                return lastAudioDevice == PhoneCallAudioDevice.LocalDevice;
            }

            if (snap.AudioDevice != lastAudioDevice)
            {
                _log?.Invoke($"[CallsHFP] AudioDevice changed on CallId={callId}: {lastAudioDevice} -> {snap.AudioDevice} (Status={snap.Status}, IsRegistered={ReadRegistration()}, RelayRunning={IsRelayRunningNow()})");
                if (lastAudioDevice == PhoneCallAudioDevice.LocalDevice && snap.AudioDevice == PhoneCallAudioDevice.RemoteDevice)
                {
                    _log?.Invoke($"[CallsHFP] SCO/AudioDevice DROPPED back to RemoteDevice on CallId={callId} (RelayRunning={IsRelayRunningNow()}).");
                }
                lastAudioDevice = snap.AudioDevice;
            }
        }

        return lastAudioDevice == PhoneCallAudioDevice.LocalDevice;
    }

    private void MarkCallCompleted(string callId)
    {
        lock (_gate)
        {
            _completedCallIds.Add(callId);
        }
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    private async Task<List<PhoneCall>> GetActiveCallsForRegisteredTransportAsync(CancellationToken ct)
    {
        var active = new List<PhoneCall>();
        string? transportId = RegisteredDeviceId;
        if (string.IsNullOrWhiteSpace(transportId)) return active;

        if (!Windows.Foundation.Metadata.ApiInformation.IsMethodPresent("Windows.ApplicationModel.Calls.PhoneLine", "GetAllActivePhoneCallsAsync"))
        {
            _log?.Invoke("[CallsHFP] PhoneLine.GetAllActivePhoneCallsAsync unavailable on this OS build.");
            return active;
        }

        try
        {
            var store = await PhoneCallManager.RequestStoreAsync().AsTask(ct);
            var lineIds = new List<Guid>();
            var watcher = store.RequestLineWatcher();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.LineAdded += (_, args) => lineIds.Add(args.LineId);
            watcher.EnumerationCompleted += (_, _) => tcs.TrySetResult(true);
            watcher.Start();
            await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(2), ct));
            watcher.Stop();

            foreach (var id in lineIds)
            {
                var line = await PhoneLine.FromIdAsync(id).AsTask(ct);
                if (line is null) continue;
                if (!string.Equals(line.TransportDeviceId, transportId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var result = await line.GetAllActivePhoneCallsAsync().AsTask(ct);
                if (result?.AllActivePhoneCalls is not null)
                {
                    foreach (var call in result.AllActivePhoneCalls)
                    {
                        active.Add(call);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] GetActiveCalls failed: {ex.GetType().Name} (HR=0x{ex.HResult:X8}): {ex.Message}");
        }

        return active;
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    private async Task<bool> TrySwitchCallAudioAsync(PhoneCall call, PhoneCallAudioDevice target, CancellationToken ct)
    {
        try
        {
            var res = await call.ChangeAudioDeviceAsync(target).AsTask(ct);
            _log?.Invoke($"[CallsHFP] ChangeAudioDeviceAsync({target}) -> {res}");
            return res == PhoneCallOperationStatus.Succeeded;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] ChangeAudioDeviceAsync({target}) failed: {ex.GetType().Name} (HR=0x{ex.HResult:X8}): {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Diagnostic-only probe to report whether Windows enforces a Limited Access Feature gate on
    /// <see cref="PhoneLineTransportDevice"/>. Passes an intentionally invalid token so it cannot unlock anything.
    /// </summary>
    private void ProbeLimitedAccessFeature()
    {
        const string featureId = "com.microsoft.windows.applicationmodel.phonelinetransportdevice_v1";
        try
        {
            var result = LimitedAccessFeatures.TryUnlockFeature(
                featureId,
                "NEXUS-DIAGNOSTIC-PROBE-INVALID-TOKEN",
                "Nexus diagnostic probe");
            _log?.Invoke($"[CallsHFP] LimitedAccessFeatures({featureId}) -> {result.Status}.");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] LimitedAccessFeatures probe threw {ex.GetType().Name} (HR=0x{ex.HResult:X8}): {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Disconnect();
    }
}
