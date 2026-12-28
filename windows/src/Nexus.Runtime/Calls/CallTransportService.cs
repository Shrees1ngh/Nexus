using System.Runtime.Versioning;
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

// A Bluetooth service restart can leave Windows listing only a dead call
// while Android still reports off-hook. Reconnect once, not on each poll.
public sealed class CallLineRecovery
{
    private int _missing;
    private bool _attempted;

    public bool ShouldReconnect(bool hasLiveLine, bool requested)
    {
        _missing = hasLiveLine ? 0 : _missing + 1;
        if (hasLiveLine || (!requested && (_attempted || _missing < 6))) return false;
        _attempted = true;
        return true;
    }
}

public enum CallAudioTarget { Phone, Pc }

// Only desktop Answer/Dial opts into automatic routing. Once the user
// chooses a device or Windows reports PC audio, respect all later changes.
public sealed class CallAudioSwitchPolicy(bool preferPc)
{
    private TimeSpan? _firstRequest;
    private bool _automatic = preferPc;

    public CallAudioTarget? Next(TimeSpan elapsed, CallAudioTarget current, CallAudioTarget? requested)
    {
        if (requested.HasValue || current == CallAudioTarget.Pc)
        {
            _automatic = false;
            return requested == current ? null : requested;
        }
        if (!_automatic || elapsed >= TimeSpan.FromSeconds(18)) return null;
        if (_firstRequest is null)
        {
            _firstRequest = elapsed;
            return CallAudioTarget.Pc;
        }
        if (elapsed - _firstRequest.Value < TimeSpan.FromSeconds(3)) return null;
        _automatic = false;
        return CallAudioTarget.Pc;
    }
}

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
    private readonly object _gate = new();
    private readonly HashSet<string> _completedCallIds = new(StringComparer.Ordinal);
    private CancellationTokenSource? _routeCts;
    private PhoneLineTransportDevice? _device;
    private string? _registeredDeviceId;
    private bool _routingActive;
    private CallAudioTarget? _manualRouteRequested;
    private bool _disposed;

    public CallTransportService(Action<string>? log = null) => _log = log;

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
    [SupportedOSPlatform("windows10.0.20348.0")]
    public async Task<bool> TryAcceptIncomingCallAsync(string phoneName, Func<bool> stillRinging)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) ||
            ReadRegistration() != RegistrationStatus.Registered) return false;

        var transportId = RegisteredDeviceId;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var candidates = await FindTransportsAsync(timeout.Token);
        if (!IsUniquePhone(candidates, phoneName, transportId)) return false;

        var calls = (await GetActiveCallsForRegisteredTransportAsync(timeout.Token))
            .Where(c => c.Status is not (PhoneCallStatus.Ended or PhoneCallStatus.Lost)).ToList();
        if (calls.Count != 1 || calls[0].Status != PhoneCallStatus.Incoming ||
            timeout.IsCancellationRequested || transportId != RegisteredDeviceId || !stillRinging())
            return false;

        // Wait for Android to acknowledge the state change. Windows can return
        // success for a stale line just after the phone's Bluetooth service restarts.
        var result = await calls[0].AcceptIncomingAsync();
        _log?.Invoke($"[CallsHFP] Native Bluetooth answer -> {result}");
        if (result != PhoneCallOperationStatus.Succeeded) return false;
        for (var i = 0; i < 8 && stillRinging(); i++)
            await Task.Delay(250);
        if (!stillRinging()) return true;
        var after = await GetActiveCallsForRegisteredTransportAsync(CancellationToken.None);
        return after.Any(c => c.Status == PhoneCallStatus.Talking);
    }

    public static bool IsUniquePhone(IReadOnlyList<PhoneLineTransportCandidate> candidates,
        string phoneName, string? registeredId)
    {
        if (string.IsNullOrWhiteSpace(phoneName) || string.IsNullOrWhiteSpace(registeredId)) return false;
        var matches = candidates.Where(c => string.Equals(c.Name.Trim(), phoneName.Trim(),
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && string.Equals(matches[0].DeviceId, registeredId,
            StringComparison.OrdinalIgnoreCase);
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
            _manualRouteRequested = null;
            _completedCallIds.Clear();
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public void RequestAudio(CallAudioTarget target)
    {
        lock (_gate)
        {
            if (_routingActive && !_disposed) _manualRouteRequested = target;
        }
    }

    /// <summary>
    /// Waits until an active <see cref="PhoneCall"/> reaches <see cref="PhoneCallStatus.Talking"/>
    /// and verifies the route with at most one retry before the first local connection.
    /// </summary>
    public async Task<bool> MonitorCallAudioAsync(bool preferPc, CancellationToken ct = default)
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
            _manualRouteRequested = null;
            _routeCts?.Cancel();
            _routeCts?.Dispose();
            _routeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts = _routeCts;
        }

        try
        {
            return await MonitorCallAudioCoreAsync(preferPc, linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (!linkedCts.IsCancellationRequested) RouteSampled?.Invoke(null);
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
    private async Task<bool> MonitorCallAudioCoreAsync(bool preferPc, CancellationToken ct)
    {
        PhoneCall? targetCall = null;
        var recovery = new CallLineRecovery();
        var transport = RegisteredDeviceId;
        if (string.IsNullOrEmpty(transport)) return false;

        // Android reports off-hook while an outgoing call is still ringing.
        for (int poll = 0; ; poll++)
        {
            ct.ThrowIfCancellationRequested();
            var calls = await GetActiveCallsForRegisteredTransportAsync(ct);
            if (transport != RegisteredDeviceId) return false;
            var talking = calls.FirstOrDefault(c => c.Status == PhoneCallStatus.Talking);
            if (talking is not null)
            {
                targetCall = talking;
                break;
            }

            var hasLine = calls.Any(c => c.Status is not (PhoneCallStatus.Ended or PhoneCallStatus.Lost));
            bool manualReconnect;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                manualReconnect = _manualRouteRequested == CallAudioTarget.Pc;
                if (manualReconnect)
                {
                    preferPc = true;
                    _manualRouteRequested = null;
                }
            }
            if (recovery.ShouldReconnect(hasLine, manualReconnect))
            {
                ReportRoute(ct, false);
                await ReconnectLineAsync(transport, ct);
            }
            if (calls.Count > 0 && (poll == 0 || poll % 20 == 0))
            {
                var c = calls[0];
                _log?.Invoke($"[CallsHFP] Waiting for Talking: CallId={c.CallId}, Status={c.Status}, AudioDevice={c.AudioDevice}, IsRegistered={ReadRegistration()}");
            }
            else if (calls.Count == 0 && poll == 0)
            {
                _log?.Invoke($"[CallsHFP] Waiting for Talking: no active PhoneCall yet (IsRegistered={ReadRegistration()}).");
            }

            await Task.Delay(poll < 120 ? 500 : 2000, ct);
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

        var policy = new CallAudioSwitchPolicy(preferPc);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        MarkCallCompleted(callId);
        var current = targetCall;
        PhoneCallAudioDevice? previous = null;
        bool? previousMute = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (transport != RegisteredDeviceId || current.Status != PhoneCallStatus.Talking) return false;
            var device = current.AudioDevice;
            try
            {
                var muted = current.IsMuted;
                if (muted != previousMute)
                {
                    _log?.Invoke($"[CallsHFP] Phone line muted={muted}");
                    previousMute = muted;
                }
            }
            catch (Exception) { /* Some phone lines do not expose mute state. */ }
            if (device != previous)
            {
                _log?.Invoke($"[CallsHFP] Audio route={device} after {timer.ElapsedMilliseconds} ms.");
                previous = device;
            }

            if (device is PhoneCallAudioDevice.LocalDevice or PhoneCallAudioDevice.RemoteDevice)
            {
                var route = device == PhoneCallAudioDevice.LocalDevice ? CallAudioTarget.Pc : CallAudioTarget.Phone;
                ReportRoute(ct, route == CallAudioTarget.Pc);
                CallAudioTarget? manual;
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    manual = _manualRouteRequested;
                    _manualRouteRequested = null;
                }
                if (policy.Next(timer.Elapsed, route, manual) is { } target)
                {
                    _log?.Invoke($"[CallsHFP] Requesting {target} audio after {timer.ElapsedMilliseconds} ms, manual={manual.HasValue}.");
                    await TrySwitchCallAudioAsync(current, target == CallAudioTarget.Pc
                        ? PhoneCallAudioDevice.LocalDevice : PhoneCallAudioDevice.RemoteDevice, ct);
                }
            }
            else ReportRoute(ct, null);

            // A line can briefly disappear during handover. Never issue a
            // command against a stale snapshot or follow another call ID.
            PhoneCall? snapshot = null;
            for (int attempt = 0; attempt < 5 && snapshot is null; attempt++)
            {
                await Task.Delay(400, ct);
                snapshot = (await GetActiveCallsForRegisteredTransportAsync(ct))
                    .FirstOrDefault(c => c.CallId == callId);
                if (snapshot is null) ReportRoute(ct, null);
            }
            if (snapshot is null) return false;
            current = snapshot;
        }
    }

    public event Action<bool?>? RouteSampled;

    private async Task ReconnectLineAsync(string expectedId, CancellationToken ct)
    {
        PhoneLineTransportDevice? phone;
        lock (_gate)
        {
            if (_disposed || _registeredDeviceId != expectedId) return;
            phone = _device;
        }
        if (phone is null || ReadRegistration() != RegistrationStatus.Registered) return;
        try
        {
            ct.ThrowIfCancellationRequested();
            var connected = await phone.ConnectAsync().AsTask(ct);
            _log?.Invoke($"[CallsHFP] Reconnect after missing Windows line -> {connected}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"[CallsHFP] Reconnect failed: {ex.GetType().Name}");
        }
    }

    private void ReportRoute(CancellationToken token, bool? local)
    {
        if (!token.IsCancellationRequested) RouteSampled?.Invoke(local);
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
