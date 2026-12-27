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
    bool IsTransportRegistered = false);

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
    private string? _preferredSpeakerId;
    private string? _preferredMicId;
    private bool _shouldRelay;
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
        _transportService = new CallTransportService(log, () => _audioService.IsRelayRunning);
        _btMonitor.StateChanged += OnHardwareChanged;
        _audioService.EndpointsChanged += OnHardwareChanged;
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
            if (_shouldRelay)
            {
                _audioService.StopHfpAudioRelay();
            }
        }
        ScheduleRefresh();
    }

    public void SetCallSessionState(string? deviceId, string? deviceName, bool isActiveOffhookCall)
    {
        bool stopNow = false;
        bool routeToPcNow = false;
        lock (_gate)
        {
            if (_disposed) return;
            _activeCallDeviceId = deviceId;
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                _targetDeviceName = deviceName;
            }
            var wasActive = _shouldRelay;
            _shouldRelay = isActiveOffhookCall && !string.IsNullOrWhiteSpace(deviceId);
            if (!_shouldRelay)
            {
                stopNow = true;
            }
            else if (!wasActive)
            {
                routeToPcNow = true;
            }
        }
        if (stopNow)
        {
            _transportService.CancelPendingAudioRouting();
            StopRelayAndUpdate();
        }
        if (routeToPcNow)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _transportService.TryRouteActiveCallToPcAsync();
                }
                catch { }
            });
        }
        ScheduleRefresh();
    }

    public Task<bool> TryAcceptIncomingCallOnHfpAsync(CancellationToken ct = default) =>
        _transportService.TryAcceptIncomingCallAsync(ct);

    public Task<bool> TryRouteActiveCallToPcAsync(CancellationToken ct = default) =>
        _transportService.TryRouteActiveCallToPcAsync(ct);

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
        lock (_gate)
        {
            if (_disposed) return;
            targetName = _targetDeviceName;
            targetBtName = _targetBluetoothName;
            prefSpeakerId = _preferredSpeakerId;
            prefMicId = _preferredMicId;
            wantRelay = _shouldRelay;
        }

        var paired = await _btMonitor.QueryPairedDevicesAsync(probeRfcommServices: true);
        var hfpMatch = SelectMatchingHfpDevice(paired, targetBtName ?? targetName);
        var route = await _audioService.ResolveCallRouteAsync(hfpMatch?.ContainerId, prefSpeakerId, prefMicId);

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

        var hasEndpoints = transportMatch is not null ||
                           (route.PhoneHfpRenderEndpoint is not null && route.PhoneHfpCaptureEndpoint is not null);
        var hfpReady = isTransportRegistered || route.IsBluetoothHfpAudioReady;
        var relayActive = false;

        if (wantRelay && isTransportRegistered && hfpMatch?.ContainerId is { } phoneCid)
        {
            if (!_audioService.IsRelayRunning)
            {
                var (hfpRenderId, hfpCaptureId) = await _audioService.FindHfpEndpointIdsByContainerAsync(phoneCid);
                var spkId = route.TargetSpeakerEndpoint?.Id;
                var micId = route.TargetMicrophoneEndpoint?.Id;
                if (!string.IsNullOrWhiteSpace(hfpRenderId) &&
                    !string.IsNullOrWhiteSpace(hfpCaptureId) &&
                    !string.IsNullOrWhiteSpace(spkId) &&
                    !string.IsNullOrWhiteSpace(micId))
                {
                    _log?.Invoke($"[CallsHFP] Starting direct HFP endpoint relay: HfpCap={hfpCaptureId}, HfpRen={hfpRenderId}, Spk={spkId}, Mic={micId}");
                    if (_audioService.StartHfpAudioRelay(hfpCaptureId, spkId, micId, hfpRenderId, out var relayErr))
                    {
                        relayActive = true;
                        _log?.Invoke("[CallsHFP] Direct HFP endpoint relay started.");
                    }
                    else
                    {
                        _audioService.StopHfpAudioRelay();
                        _log?.Invoke($"[CallsHFP] Direct HFP endpoint relay FAILED to start: {relayErr}");
                    }
                }
                else
                {
                    _log?.Invoke($"[CallsHFP] Direct HFP endpoint relay skipped: missing endpoint ID (HfpCap={hfpCaptureId ?? "null"}, HfpRen={hfpRenderId ?? "null"}, Spk={spkId ?? "null"}, Mic={micId ?? "null"}).");
                }
            }
            else
            {
                relayActive = true;
            }
        }
        else if (!wantRelay && _audioService.IsRelayRunning)
        {
            _log?.Invoke("[CallsHFP] Call ended — stopping direct HFP endpoint relay.");
            _audioService.StopHfpAudioRelay();
        }

        // Only report mic/relay active when the real WASAPI HFP relay is actually running.
        var activeCallRouted = wantRelay && relayActive;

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
            IsMicCapturing: activeCallRouted,
            CanMuteMicrophone: route.CanMuteMicrophone,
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
            _activeMicEndpointId = route.TargetMicrophoneEndpoint?.Id;
            _state = nextState;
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
            _state = _state with { IsRelayActive = false, IsMicCapturing = false };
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
            _shouldRelay = false;
        }
        _btMonitor.StateChanged -= OnHardwareChanged;
        _audioService.EndpointsChanged -= OnHardwareChanged;
        _transportService.Dispose();
        _audioService.Dispose();
        _btMonitor.Dispose();
    }
}
