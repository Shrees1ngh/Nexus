using System.Runtime.Versioning;

namespace Nexus.Runtime.Calls;

public sealed record AudioDeviceOption(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed record CallsAudioState(
    bool IsBluetoothPaired,
    bool IsBluetoothHfpConnected,
    bool IsHfpAudioReady,
    bool HasHfpEndpoints,
    bool IsRelayActive,
    bool IsMicCapturing,
    bool CanMuteMicrophone,
    bool IsMicrophoneMuted,
    string? MatchedPhoneName,
    string? SelectedSpeakerId,
    string? SelectedSpeakerName,
    string? SelectedMicrophoneId,
    string? SelectedMicrophoneName,
    IReadOnlyList<AudioDeviceOption> AvailableSpeakers,
    IReadOnlyList<AudioDeviceOption> AvailableMicrophones,
    string StatusSummary,
    bool HasPackageIdentity = false,
    bool IsTransportRegistered = false,
    bool CanRequestPcAudio = false,
    bool CanRequestPhoneAudio = false);

// Allow one fresh pair of WASAPI clients per PC handover if either
// direction fails to move frames. Silence still counts as data.
public sealed class RelayHealth
{
    private long? _waitingSince;
    private int _starts;
    public bool CanStart => _waitingSince is null && _starts < 2;
    public bool IsStalled { get; private set; }

    public static bool HasRecentFrames(long up, long down, long now) =>
        up >= 0 && down >= 0 && now - up <= 1200 && now - down <= 1200;

    public void Reset()
    {
        _starts = 0;
        _waitingSince = null;
        IsStalled = false;
    }

    public void Started(long now)
    {
        _starts++;
        _waitingSince = now;
    }

    public bool ShouldReopen(bool flowing, long now)
    {
        if (_starts == 0) return false;
        if (flowing)
        {
            _waitingSince = null;
            IsStalled = false;
            return false;
        }
        _waitingSince ??= now;
        if (now - _waitingSince < 1600 || IsStalled) return false;
        if (_starts >= 2)
        {
            IsStalled = true;
            return false;
        }
        _waitingSince = null;
        return true;
    }
}

/// <summary>
/// Coordinates Bluetooth HFP discovery, native <see cref="CallTransportService"/> registration
/// (<c>PhoneLineTransportDevice</c>), and default Communications microphone mute control.
/// Call audio itself is routed natively by Windows over Bluetooth HFP once registered,
/// without ever transmitting call audio over WSS.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class CallsAudioCoordinator : IDisposable
{
    private readonly WindowsBluetoothHfpMonitor _btMonitor;
    private readonly WindowsAudioEndpointService _audioService;
    private readonly CallTransportService _transportService;
    private readonly Action<string>? _log;
    private readonly object _gate = new();

    private CallsAudioState _state = new(
        IsBluetoothPaired: false,
        IsBluetoothHfpConnected: false,
        IsHfpAudioReady: false,
        HasHfpEndpoints: false,
        IsRelayActive: false,
        IsMicCapturing: false,
        CanMuteMicrophone: false,
        IsMicrophoneMuted: false,
        MatchedPhoneName: null,
        SelectedSpeakerId: null,
        SelectedSpeakerName: null,
        SelectedMicrophoneId: null,
        SelectedMicrophoneName: null,
        AvailableSpeakers: [],
        AvailableMicrophones: [],
        StatusSummary: "Checking Bluetooth HFP...",
        HasPackageIdentity: PackageIdentity.HasPackageIdentity,
        IsTransportRegistered: false);

    private string? _targetDeviceName;
    private string? _targetBluetoothName;
    private string? _activeCallDeviceId;
    private string? _activeMicEndpointId;
    private (string Capture, string Speaker, string Mic, string Render)? _openedDevices;
    private string? _preferredSpeakerId;
    private string? _preferredMicId;
    private bool _callActive;
    private int _routeRevision;
    private readonly RelayHealth _health = new();
    private bool? _pcRoute;
    private string? _lastTransportStatus;
    private DateTimeOffset _nextTransportRetryUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan TransportRetryCooldown = TimeSpan.FromSeconds(15);
    private int _refreshRunning;
    private bool _refreshQueued;
    private bool _disposed;

    public event Action? StateChanged;

    public CallsAudioCoordinator(Action<string>? log = null)
    {
        _log = log;
        _btMonitor = new WindowsBluetoothHfpMonitor(log);
        _audioService = new WindowsAudioEndpointService(log);
        _transportService = new CallTransportService(log);
        _transportService.RouteSampled += OnRouteSampled;
        _btMonitor.StateChanged += OnHardwareChanged;
        _audioService.EndpointsChanged += OnHardwareChanged;
    }

    private void OnRouteSampled(bool? local)
    {
        bool release;
        lock (_gate)
        {
            if (_disposed || !_callActive) return;
            bool changed = local != _pcRoute;
            bool flowing = local == true && _audioService.IsPassingAudio;
            bool stalled = _health.IsStalled;
            bool restart = local == true && _health.ShouldReopen(flowing, Environment.TickCount64);
            if (!changed && !restart && stalled == _health.IsStalled && flowing == _state.IsRelayActive) return;

            release = _pcRoute == true && (changed || restart);
            if (changed) _health.Reset();
            if (restart) _log?.Invoke("[CallsHFP] Missing audio frames. Reopening both streams once.");
            _pcRoute = local;
            if (changed || restart) _routeRevision++;
        }
        if (release) _audioService.StopHfpAudioRelay(preserveMute: true);
        ScheduleRefresh();
    }

    public CallsAudioState CurrentState
    {
        get { lock (_gate) return _state; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
        }
        _btMonitor.StartWatching();
        _audioService.StartWatching();
        ScheduleRefresh();
    }

    public void SetTargetDeviceInfo(string? deviceName, string? bluetoothName)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _targetDeviceName = deviceName;
            if (!string.IsNullOrWhiteSpace(bluetoothName))
            {
                _targetBluetoothName = bluetoothName;
            }
        }
        ScheduleRefresh();
    }

    public void SetPreferredAudioDevices(string? speakerEndpointId, string? microphoneEndpointId)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _preferredSpeakerId = string.IsNullOrWhiteSpace(speakerEndpointId) ? null : speakerEndpointId;
            _preferredMicId = string.IsNullOrWhiteSpace(microphoneEndpointId) ? null : microphoneEndpointId;
            _routeRevision++;
            if (_callActive)
            {
                _health.Reset();
                _audioService.StopHfpAudioRelay(preserveMute: true);
            }
        }
        ScheduleRefresh();
    }

    public void StopForDevice(string deviceId)
    {
        lock (_gate)
        {
            if (_activeCallDeviceId != deviceId) return;
        }
        SetCallSessionState(null, null, false);
    }

    public void SetCallSessionState(string? deviceId, string? deviceName, bool isActiveOffhookCall, bool preferPc = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var active = isActiveOffhookCall && !string.IsNullOrWhiteSpace(deviceId);
            if (_callActive && active) return;
            _activeCallDeviceId = deviceId;
            if (!string.IsNullOrWhiteSpace(deviceName)) _targetDeviceName = deviceName;
            _callActive = active;
            _pcRoute = null;
            _health.Reset();
            _routeRevision++;
            if (active)
                _ = MonitorAsync(preferPc);
            else
                _transportService.CancelPendingAudioRouting();
        }
        if (!isActiveOffhookCall) StopRelayAndUpdate();
        ScheduleRefresh();
    }

    private async Task MonitorAsync(bool preferPc)
    {
        try { await _transportService.MonitorCallAudioAsync(preferPc); }
        catch (Exception ex) { _log?.Invoke($"[CallsHFP] Route monitor failed: {ex.GetType().Name}"); }
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    public Task<bool> TryAcceptIncomingCallOnHfpAsync(string phoneName, Func<bool> stillRinging) =>
        _transportService.TryAcceptIncomingCallAsync(phoneName, stillRinging);

    public void RequestAudio(string deviceId, CallAudioTarget target)
    {
        lock (_gate)
        {
            if (_callActive && _activeCallDeviceId == deviceId && _pcRoute.HasValue &&
                _pcRoute.Value != (target == CallAudioTarget.Pc))
                _transportService.RequestAudio(target);
        }
    }

    public (bool Success, string? ErrorMessage) SetMicrophoneMuted(bool muted)
    {
        string? micId;
        lock (_gate)
        {
            micId = _activeMicEndpointId;
        }
        if (!_audioService.TrySetMicrophoneMute(micId, muted, out var err))
        {
            return (false, err ?? "Unable to change microphone mute state.");
        }
        ScheduleRefresh();
        return (true, null);
    }

    private void OnHardwareChanged() => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_refreshRunning == 1)
            {
                _refreshQueued = true;
                return;
            }
            _refreshRunning = 1;
        }
        _ = Task.Run(RefreshLoopAsync);
    }

    private async Task RefreshLoopAsync()
    {
        while (true)
        {
            try
            {
                await RefreshOnceAsync();
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[CallsHFP] Coordinator refresh failed: {ex.GetType().Name}");
            }

            lock (_gate)
            {
                if (_disposed || !_refreshQueued)
                {
                    _refreshRunning = 0;
                    return;
                }
                _refreshQueued = false;
            }
        }
    }

    private async Task RefreshOnceAsync()
    {
        string? targetName;
        string? targetBtName;
        string? prefSpeakerId;
        string? prefMicId;
        bool wantRelay;
        int revision;
        lock (_gate)
        {
            if (_disposed) return;
            targetName = _targetDeviceName;
            targetBtName = _targetBluetoothName;
            prefSpeakerId = _preferredSpeakerId;
            prefMicId = _preferredMicId;
            revision = _routeRevision;
            wantRelay = _callActive && _pcRoute == true;
        }

        var paired = await _btMonitor.QueryPairedDevicesAsync(probeRfcommServices: true);
        var hfpMatch = SelectMatchingHfpDevice(paired, targetBtName ?? targetName);
        var route = await _audioService.ResolveCallRouteAsync(
            hfpMatch?.ContainerId, prefSpeakerId, prefMicId, phoneName: hfpMatch?.Name);

        var hasPackageIdentity = PackageIdentity.HasPackageIdentity;
        var transports = await _transportService.FindTransportsAsync();
        var transportMatch = CallTransportService.SelectMatchingTransport(transports, targetBtName ?? targetName);

        bool isTransportRegistered = false;
        string summary = route.StatusSummary;

        if (transportMatch is not null)
        {
            if (hasPackageIdentity)
            {
                // Keep the hands-free transport registered across temporary phone disconnects
                // and idle states so Windows stays offered in Android's call audio picker.
                var regStatus = _transportService.ReadRegistration();
                var matchesCurrent = string.Equals(
                    _transportService.RegisteredDeviceId,
                    transportMatch.DeviceId,
                    StringComparison.OrdinalIgnoreCase);

                if (matchesCurrent && regStatus == RegistrationStatus.Registered)
                {
                    isTransportRegistered = true;
                    summary = "Call audio ready on this PC";
                }
                else if (matchesCurrent && regStatus == RegistrationStatus.Unknown)
                {
                    isTransportRegistered = true;
                    summary = _lastTransportStatus ?? "Call audio ready on this PC";
                }
                else if (DateTimeOffset.UtcNow >= _nextTransportRetryUtc)
                {
                    var result = await _transportService.ConnectAsync(transportMatch.DeviceId);
                    isTransportRegistered = result.Registered;
                    summary = result.Reason;
                    lock (_gate)
                    {
                        _lastTransportStatus = result.Reason;
                        _nextTransportRetryUtc = result.Registered
                            ? DateTimeOffset.MinValue
                            : DateTimeOffset.UtcNow.Add(TransportRetryCooldown);
                    }
                }
                else
                {
                    summary = _lastTransportStatus ?? "Retrying Bluetooth Hands-Free setup shortly...";
                }
            }
            else
            {
                summary = "Call audio requires packaged Nexus (MSIX) to register with Windows";
            }
        }
        else if (hfpMatch is null)
        {
            summary = "Pair your phone over Bluetooth for PC call audio";
        }
        else if (!hasPackageIdentity)
        {
            summary = "Call audio requires packaged Nexus (MSIX) to register with Windows";
        }

        var hasEndpoints = route.PhoneHfpRenderEndpoint is not null && route.PhoneHfpCaptureEndpoint is not null;
        var hfpReady = isTransportRegistered && route.IsBluetoothHfpAudioReady &&
                       route.TargetSpeakerEndpoint is not null && route.TargetMicrophoneEndpoint is not null;
        bool activeCallRouted;
        bool capturing;
        lock (_gate)
        {
            if (_disposed || revision != _routeRevision) return;
            if (wantRelay && hfpReady)
            {
                var devices = (Capture: route.PhoneHfpCaptureEndpoint!.Id, Speaker: route.TargetSpeakerEndpoint!.Id,
                    Mic: route.TargetMicrophoneEndpoint!.Id, Render: route.PhoneHfpRenderEndpoint!.Id);
                if (_openedDevices != devices)
                {
                    _health.Reset();
                    _openedDevices = devices;
                    if (_audioService.IsRelayRunning)
                        _audioService.StopHfpAudioRelay(preserveMute: true);
                }
                if (!_audioService.IsRelayRunning && _health.CanStart)
                {
                    _health.Started(Environment.TickCount64);
                    _log?.Invoke("[CallsHFP] Opening audio streams on confirmed PC route.");
                    if (!_audioService.StartHfpAudioRelay(devices.Capture, devices.Speaker,
                        devices.Mic, devices.Render, out var relayErr))
                        _log?.Invoke($"[CallsHFP] Relay start failed: {relayErr}");
                }
            }
            else if ((!wantRelay || !hfpReady) && _audioService.IsRelayRunning)
            {
                _audioService.StopHfpAudioRelay(preserveMute: _callActive);
                _health.Reset();
            }

            activeCallRouted = wantRelay && _audioService.IsPassingAudio;
            capturing = wantRelay && _audioService.IsRelayStreaming;
            if (isTransportRegistered)
            {
                summary = activeCallRouted ? "PC audio active"
                    : !hasEndpoints ? "Windows could not find both phone audio devices."
                    : !hfpReady ? "Waiting for phone and PC audio devices."
                    : wantRelay && _health.IsStalled ? "PC audio stalled. Switch to phone and try again."
                    : wantRelay ? "Connecting PC audio..."
                    : "Bluetooth call devices available";
            }
        }

        var speakers = route.AvailableSpeakers
            .Select(s => new AudioDeviceOption(s.Id, s.Name))
            .ToList();
        var mics = route.AvailableMicrophones
            .Select(m => new AudioDeviceOption(m.Id, m.Name))
            .ToList();

        var nextState = new CallsAudioState(
            IsBluetoothPaired: hfpMatch is not null || transportMatch is not null,
            IsBluetoothHfpConnected: hfpMatch is { IsConnected: true } || isTransportRegistered,
            IsHfpAudioReady: hfpReady,
            HasHfpEndpoints: hasEndpoints,
            IsRelayActive: activeCallRouted,
            IsMicCapturing: capturing,
            CanMuteMicrophone: capturing && route.CanMuteMicrophone,
            IsMicrophoneMuted: route.IsMicrophoneMuted,
            MatchedPhoneName: transportMatch?.Name ?? hfpMatch?.Name,
            SelectedSpeakerId: route.TargetSpeakerEndpoint?.Id,
            SelectedSpeakerName: route.TargetSpeakerEndpoint?.Name,
            SelectedMicrophoneId: route.TargetMicrophoneEndpoint?.Id,
            SelectedMicrophoneName: route.TargetMicrophoneEndpoint?.Name,
            AvailableSpeakers: speakers,
            AvailableMicrophones: mics,
            StatusSummary: summary,
            HasPackageIdentity: hasPackageIdentity,
            IsTransportRegistered: isTransportRegistered);

        lock (_gate)
        {
            if (_disposed || revision != _routeRevision) return;
            _activeMicEndpointId = route.TargetMicrophoneEndpoint?.Id;
            _state = _callActive ? nextState with
            {
                CanRequestPcAudio = _pcRoute == false,
                CanRequestPhoneAudio = _pcRoute == true,
                StatusSummary = _pcRoute switch
                {
                    true => summary,
                    false => "Phone or headset",
                    null => isTransportRegistered ? "Checking Bluetooth call audio..." : summary
                }
            } : nextState;
        }
        RaiseStateChanged();
    }

    /// <summary>
    /// Selects the paired HFP-AG (0x111F) Bluetooth device for the active phone without blind FirstOrDefault.
    /// Prefers connected devices matching the paired device name (or Android Bluetooth name), then any connected HFP-AG device.
    /// </summary>
    public static BluetoothHfpDeviceInfo? SelectMatchingHfpDevice(
        IReadOnlyList<BluetoothHfpDeviceInfo> devices,
        string? targetDeviceName)
    {
        var agDevices = devices.Where(d => d.SupportsHfpAudioGateway && d.ContainerId.HasValue).ToList();
        if (agDevices.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(targetDeviceName))
        {
            var trimmed = targetDeviceName.Trim();
            var exactConnected = agDevices.FirstOrDefault(d =>
                d.IsConnected && string.Equals(d.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (exactConnected is not null) return exactConnected;

            var fuzzyConnected = agDevices.FirstOrDefault(d =>
                d.IsConnected &&
                (d.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                 trimmed.Contains(d.Name, StringComparison.OrdinalIgnoreCase)));
            if (fuzzyConnected is not null) return fuzzyConnected;

            var exactPaired = agDevices.FirstOrDefault(d =>
                string.Equals(d.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (exactPaired is not null) return exactPaired;

            var fuzzyPaired = agDevices.FirstOrDefault(d =>
                d.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            if (fuzzyPaired is not null) return fuzzyPaired;
        }

        return agDevices.OrderByDescending(d => d.IsConnected).FirstOrDefault();
    }

    private void StopRelayAndUpdate()
    {
        _audioService.StopHfpAudioRelay();
        lock (_gate)
        {
            _state = _state with { IsRelayActive = false, IsMicCapturing = false, CanMuteMicrophone = false,
                CanRequestPcAudio = false, CanRequestPhoneAudio = false };
        }
        RaiseStateChanged();
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _callActive = false;
        }
        _btMonitor.StateChanged -= OnHardwareChanged;
        _transportService.RouteSampled -= OnRouteSampled;
        _audioService.EndpointsChanged -= OnHardwareChanged;
        _transportService.Dispose();
        _audioService.Dispose();
        _btMonitor.Dispose();
    }
}
