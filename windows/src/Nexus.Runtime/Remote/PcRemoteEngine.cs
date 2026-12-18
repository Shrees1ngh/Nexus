using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.Remote;

public sealed record PcRemoteDeviceSnapshot(
    string DeviceId,
    bool IsSupported,
    bool EnabledForDevice,
    int VolumePercent,
    bool IsMuted,
    string StatusMessage,
    bool AllowPowerActions = true,
    bool IsRinging = false,
    bool CanHibernate = false,
    bool IsFindAlertActive = false,
    string? FindAlertDeviceName = null);

[SupportedOSPlatform("windows")]
public sealed class PcRemoteEngine : IDisposable
{
    private readonly Func<string, string, string, bool> _sendRawEnvelope;
    private readonly Func<string, PcRemoteCommandPayload, (bool Ok, string Status, int? VolumePercent, bool? IsMuted, string? Detail)> _executor;
    private readonly Func<(int Percent, bool IsMuted, bool Available)> _readVolumeState;
    private readonly Func<bool> _isSleepSupported;
    private readonly Func<bool> _isHibernateSupported;
    private readonly Func<bool, (bool Started, string Detail)> _ringAction;
    private readonly Action _stopRingAction;
    private readonly Action<string> _schedulePowerAction;
    private readonly Func<string?> _endpointHintProvider;
    private readonly PcRingService? _ownedRingService;
    private readonly string _hostName;
    private readonly Action<string>? _log;

    private readonly object _lock = new();
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledDeviceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _powerDisabledDeviceIds = new(StringComparer.Ordinal);
    private bool _isRinging;
    private bool _isFindAlertActive;
    private string? _findAlertDeviceName;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action<string>? FindPcRequested;

    private sealed class DeviceState
    {
        public string SessionId { get; set; } = string.Empty;
        public bool IsSupported { get; set; }
        public long OutgoingSeq { get; set; }
        public int CommandWindowCount { get; set; }
        public long CommandWindowStartTicks { get; set; } = Environment.TickCount64;
        public int VolumePercent { get; set; }
        public bool IsMuted { get; set; }
        public string StatusMessage { get; set; } = "Disabled for safety (enable on PC)";
    }

    public PcRemoteEngine(
        Func<string, string, string, bool> sendRawEnvelope,
        string hostName,
        Func<string, PcRemoteCommandPayload, (bool Ok, string Status, int? VolumePercent, bool? IsMuted, string? Detail)>? executor = null,
        Func<(int Percent, bool IsMuted, bool Available)>? readVolumeState = null,
        Action<string>? log = null,
        Func<bool>? isSleepSupported = null,
        Func<bool>? isHibernateSupported = null,
        Func<bool, (bool Started, string Detail)>? ringExecutor = null,
        Action<string>? powerActionExecutor = null,
        Func<string?>? endpointHintProvider = null)
    {
        _sendRawEnvelope = sendRawEnvelope;
        _hostName = hostName;
        _log = log;
        _readVolumeState = readVolumeState ?? WindowsPcInputExecutor.GetMasterVolumeState;
        _isSleepSupported = isSleepSupported ?? WindowsPcInputExecutor.IsSleepSupported;
        _isHibernateSupported = isHibernateSupported ?? WindowsPcInputExecutor.IsHibernateSupported;
        _endpointHintProvider = endpointHintProvider ?? (() => null);

        if (ringExecutor is null)
        {
            var ringSvc = new PcRingService(log);
            _ownedRingService = ringSvc;
            ringSvc.RingStateChanged += OnRingServiceStateChanged;
            _ringAction = start => start
                ? ringSvc.StartRinging()
                : CreateStopResult(ringSvc);
            _stopRingAction = () => ringSvc.StopRinging();
        }
        else
        {
            _ringAction = ringExecutor;
            _stopRingAction = () => ringExecutor(false);
        }

        var execPower = powerActionExecutor ?? ExecutePowerActionDefault;
        _schedulePowerAction = powerActionExecutor is not null
            ? execPower
            : action =>
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350).ConfigureAwait(false);
                    execPower(action);
                });
            };

        _executor = executor ?? DefaultExecuteCommand;
    }

    private static (bool Started, string Detail) CreateStopResult(PcRingService ringSvc)
    {
        ringSvc.StopRinging();
        return (true, "Ring stopped.");
    }

    private void OnRingServiceStateChanged(bool ringing)
    {
        List<(string DeviceId, string SessionId)> targets = [];
        lock (_lock)
        {
            if (_disposed || _isRinging == ringing) return;
            _isRinging = ringing;
            foreach (var kv in _devices)
            {
                if (kv.Value.IsSupported && _enabledDeviceIds.Contains(kv.Key))
                {
                    targets.Add((kv.Key, kv.Value.SessionId));
                }
            }
        }
        foreach (var (devId, sessId) in targets)
        {
            PushStatusAndState(devId, sessId, ringing ? "ring_started" : "ring_stopped");
        }
        RaiseChanged();
    }

    public void OnDeviceSessionConnected(string deviceId, string sessionId, IReadOnlyList<string> peerCapabilities)
    {
        var supported = peerCapabilities.Contains(Capabilities.PcRemoteV1, StringComparer.Ordinal);
        bool enabled;
        lock (_lock)
        {
            if (_disposed) return;
            enabled = _enabledDeviceIds.Contains(deviceId);
            var vol = _readVolumeState();
            _devices[deviceId] = new DeviceState
            {
                SessionId = sessionId,
                IsSupported = supported,
                VolumePercent = vol.Percent,
                IsMuted = vol.IsMuted,
                StatusMessage = !supported
                    ? "Update Nexus on phone to use PC Remote"
                    : enabled ? "Active and ready" : "Allow access in Nexus PC settings to enable"
            };
        }

        if (supported)
        {
            PushStatusAndState(deviceId, sessionId, "session_start");
        }
        RaiseChanged();
    }

    public void OnDeviceDisconnected(string deviceId)
    {
        lock (_lock)
        {
            if (!_devices.Remove(deviceId)) return;
        }
        RaiseChanged();
    }

    public void RevokePeer(string deviceId)
    {
        var stopRing = false;
        lock (_lock)
        {
            _enabledDeviceIds.Remove(deviceId);
            _powerDisabledDeviceIds.Remove(deviceId);
            _devices.Remove(deviceId);
            if (_devices.Count == 0 && _isRinging)
            {
                _isRinging = false;
                stopRing = true;
            }
            if (_devices.Count == 0)
            {
                _isFindAlertActive = false;
                _findAlertDeviceName = null;
            }
        }
        if (stopRing) _stopRingAction();
        RaiseChanged();
    }

    public bool IsEnabledForDevice(string deviceId)
    {
        lock (_lock)
        {
            return _enabledDeviceIds.Contains(deviceId);
        }
    }

    public bool IsPowerActionsEnabledForDevice(string deviceId)
    {
        lock (_lock)
        {
            return !_powerDisabledDeviceIds.Contains(deviceId);
        }
    }

    public void SetEnabledForDevice(string deviceId, bool enabled)
    {
        string? activeSession = null;
        bool isSupported = false;
        lock (_lock)
        {
            if (enabled) _enabledDeviceIds.Add(deviceId);
            else _enabledDeviceIds.Remove(deviceId);

            if (_devices.TryGetValue(deviceId, out var st))
            {
                activeSession = st.SessionId;
                isSupported = st.IsSupported;
                st.StatusMessage = enabled ? "Active and ready" : "Allow access in Nexus PC settings to enable";
            }
        }

        if (activeSession is not null && isSupported)
        {
            PushStatusAndState(deviceId, activeSession, enabled ? "user_enabled" : "user_disabled");
        }
        RaiseChanged();
    }

    public void SetPowerActionsEnabledForDevice(string deviceId, bool enabled)
    {
        string? activeSession = null;
        bool isSupported = false;
        lock (_lock)
        {
            if (enabled) _powerDisabledDeviceIds.Remove(deviceId);
            else _powerDisabledDeviceIds.Add(deviceId);

            if (_devices.TryGetValue(deviceId, out var st))
            {
                activeSession = st.SessionId;
                isSupported = st.IsSupported;
            }
        }

        if (activeSession is not null && isSupported)
        {
            PushStatusAndState(deviceId, activeSession, enabled ? "power_enabled" : "power_disabled");
        }
        RaiseChanged();
    }

    public void StopRingingFromPc()
    {
        _stopRingAction();
        List<(string DeviceId, string SessionId)> targets = [];
        lock (_lock)
        {
            _isRinging = false;
            _isFindAlertActive = false;
            _findAlertDeviceName = null;
            foreach (var kv in _devices)
            {
                if (kv.Value.IsSupported && _enabledDeviceIds.Contains(kv.Key))
                {
                    targets.Add((kv.Key, kv.Value.SessionId));
                }
            }
        }
        foreach (var (devId, sessId) in targets)
        {
            PushStatusAndState(devId, sessId, "ring_stopped_pc");
        }
        RaiseChanged();
    }

    public void DismissFindAlertFromPc()
    {
        lock (_lock)
        {
            _isFindAlertActive = false;
            _findAlertDeviceName = null;
        }
        RaiseChanged();
    }

    public PcRemoteDeviceSnapshot GetSnapshot(string? deviceId)
    {
        var canHibernate = _isHibernateSupported();
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            lock (_lock)
            {
                return new PcRemoteDeviceSnapshot(
                    string.Empty, false, false, 0, false, "No device selected",
                    AllowPowerActions: false, IsRinging: _isRinging, CanHibernate: canHibernate,
                    IsFindAlertActive: _isFindAlertActive, FindAlertDeviceName: _findAlertDeviceName);
            }
        }
        lock (_lock)
        {
            var enabled = _enabledDeviceIds.Contains(deviceId);
            var allowPower = !_powerDisabledDeviceIds.Contains(deviceId);
            if (!_devices.TryGetValue(deviceId, out var st))
            {
                return new PcRemoteDeviceSnapshot(
                    deviceId, false, enabled, 0, false, "Phone offline",
                    AllowPowerActions: allowPower, IsRinging: _isRinging, CanHibernate: canHibernate,
                    IsFindAlertActive: _isFindAlertActive, FindAlertDeviceName: _findAlertDeviceName);
            }
            return new PcRemoteDeviceSnapshot(
                deviceId, st.IsSupported, enabled, st.VolumePercent, st.IsMuted, st.StatusMessage,
                AllowPowerActions: allowPower, IsRinging: _isRinging, CanHibernate: canHibernate,
                IsFindAlertActive: _isFindAlertActive, FindAlertDeviceName: _findAlertDeviceName);
        }
    }

    public void HandleIncomingControlMessage(
        string deviceId,
        string sessionId,
        string messageType,
        string? envelopeId,
        string? replyTo,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        switch (messageType)
        {
            case MessageTypes.PcRemoteRequest:
            {
                PcRemoteRequestPayload? req;
                try { req = payload?.Deserialize<PcRemoteRequestPayload>(ProtocolJson.Options); }
                catch { return; }
                if (!PcRemoteProtocolValidator.ValidateRequest(req, serializedEnvelopeBytes).IsValid) return;
                PushStatusAndState(deviceId, sessionId, req!.Reason);
                break;
            }

            case MessageTypes.PcRemoteCommand:
            {
                PcRemoteCommandPayload? cmd;
                try { cmd = payload?.Deserialize<PcRemoteCommandPayload>(ProtocolJson.Options); }
                catch { return; }
                var validation = PcRemoteProtocolValidator.ValidateCommand(cmd, serializedEnvelopeBytes);
                if (!validation.IsValid || cmd is null)
                {
                    SendAck(deviceId, sessionId, envelopeId, new PcRemoteCommandAckPayload(
                        cmd?.SessionId ?? sessionId, cmd?.Action ?? "unknown", PcRemoteAckStatuses.InvalidParameter, Detail: validation.ErrorMessage));
                    return;
                }

                bool enabled;
                bool powerEnabled;
                bool rateLimited = false;
                lock (_lock)
                {
                    if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
                    enabled = _enabledDeviceIds.Contains(deviceId);
                    powerEnabled = !_powerDisabledDeviceIds.Contains(deviceId);
                    var now = Environment.TickCount64;
                    if (now - st.CommandWindowStartTicks >= 1000)
                    {
                        st.CommandWindowStartTicks = now;
                        st.CommandWindowCount = 0;
                    }
                    st.CommandWindowCount++;
                    var limit = cmd.Action is PcRemoteActions.PointerMove or PcRemoteActions.PointerScroll ? 150 : 30;
                    if (st.CommandWindowCount > limit)
                    {
                        rateLimited = true;
                    }
                }

                if (!enabled)
                {
                    SendAck(deviceId, sessionId, envelopeId, new PcRemoteCommandAckPayload(
                        cmd.SessionId, cmd.Action, PcRemoteAckStatuses.Disabled,
                        Detail: $"Enable PC remote permission for this phone on {_hostName}."));
                    return;
                }
                if (rateLimited)
                {
                    SendAck(deviceId, sessionId, envelopeId, new PcRemoteCommandAckPayload(
                        cmd.SessionId, cmd.Action, PcRemoteAckStatuses.RateLimited, Detail: "Too many rapid remote commands."));
                    return;
                }
                if (IsPowerAction(cmd.Action) && !powerEnabled)
                {
                    SendAck(deviceId, sessionId, envelopeId, new PcRemoteCommandAckPayload(
                        cmd.SessionId, cmd.Action, PcRemoteAckStatuses.Disabled,
                        Detail: $"Enable 'Sleep, restart & shut down' in PC remote on {_hostName}."));
                    return;
                }
                if (RequiresConfirmation(cmd.Action) && !cmd.Confirmed)
                {
                    SendAck(deviceId, sessionId, envelopeId, new PcRemoteCommandAckPayload(
                        cmd.SessionId, cmd.Action, PcRemoteAckStatuses.ConfirmationRequired,
                        Detail: $"Confirmation required before executing {cmd.Action.Replace('_', ' ')}."));
                    return;
                }

                var result = _executor(deviceId, cmd);
                lock (_lock)
                {
                    if (_devices.TryGetValue(deviceId, out var st) && st.SessionId == sessionId)
                    {
                        if (result.VolumePercent.HasValue) st.VolumePercent = result.VolumePercent.Value;
                        if (result.IsMuted.HasValue) st.IsMuted = result.IsMuted.Value;
                        if (cmd.Action is not PcRemoteActions.PointerMove)
                        {
                            st.StatusMessage = $"Last action: {cmd.Action} ({result.Status})";
                        }
                    }
                }

                SendAck(deviceId, sessionId, envelopeId, new PcRemoteCommandAckPayload(
                    cmd.SessionId, cmd.Action, result.Status, result.VolumePercent, result.IsMuted, result.Detail));

                if (result.Ok && IsPowerAction(cmd.Action))
                {
                    _schedulePowerAction(cmd.Action);
                }

                if (cmd.Action is PcRemoteActions.SetVolume or PcRemoteActions.ToggleMute or
                    PcRemoteActions.FindPc or PcRemoteActions.RingPc or PcRemoteActions.StopRingPc)
                {
                    if (cmd.Action is PcRemoteActions.RingPc or PcRemoteActions.StopRingPc)
                    {
                        PushStatusAndState(deviceId, sessionId, cmd.Action);
                    }
                    RaiseChanged();
                }
                break;
            }
        }
    }

    private static bool IsPowerAction(string action) => action is
        PcRemoteActions.SleepPc or
        PcRemoteActions.HibernatePc or
        PcRemoteActions.RestartPc or
        PcRemoteActions.ShutdownPc;

    private static bool RequiresConfirmation(string action) => action is
        PcRemoteActions.LockPc or
        PcRemoteActions.SleepPc or
        PcRemoteActions.HibernatePc or
        PcRemoteActions.RestartPc or
        PcRemoteActions.ShutdownPc;

    private void PushStatusAndState(string deviceId, string sessionId, string reason)
    {
        bool enabled;
        bool allowPower;
        bool isRinging;
        long seqStatus;
        long seqState;
        var vol = _readVolumeState();
        var canHibernate = _isHibernateSupported();
        var hint = SanitizeHint(_endpointHintProvider());
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
            enabled = _enabledDeviceIds.Contains(deviceId);
            allowPower = !_powerDisabledDeviceIds.Contains(deviceId);
            isRinging = _isRinging;
            st.VolumePercent = vol.Percent;
            st.IsMuted = vol.IsMuted;
            seqStatus = ++st.OutgoingSeq;
            seqState = ++st.OutgoingSeq;
        }

        var statusEnv = new ProtocolEnvelope(
            1, MessageTypes.PcRemoteStatus, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(
                new PcRemoteStatusPayload(seqStatus, DateTimeOffset.UtcNow.ToString("O"), enabled, reason),
                ProtocolJson.Options));
        SendValidated(deviceId, sessionId, statusEnv);

        if (enabled)
        {
            var stateEnv = new ProtocolEnvelope(
                1, MessageTypes.PcRemoteState, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow,
                JsonSerializer.SerializeToElement(
                    new PcRemoteStatePayload(
                        seqState,
                        DateTimeOffset.UtcNow.ToString("O"),
                        vol.Percent,
                        vol.IsMuted,
                        true,
                        _hostName,
                        AllowPowerActions: allowPower,
                        IsRinging: isRinging,
                        CanHibernate: canHibernate,
                        EndpointHint: hint),
                    ProtocolJson.Options));
            SendValidated(deviceId, sessionId, stateEnv);
        }
    }

    private static string? SanitizeHint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return trimmed.Length <= PcRemoteProtocolBounds.MaxHostNameLength
            ? trimmed
            : trimmed[..PcRemoteProtocolBounds.MaxHostNameLength];
    }

    private void SendAck(string deviceId, string sessionId, string? replyTo, PcRemoteCommandAckPayload ack)
    {
        var env = new ProtocolEnvelope(
            1, MessageTypes.PcRemoteCommandAck, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(ack, ProtocolJson.Options),
            ReplyTo: replyTo);
        SendValidated(deviceId, sessionId, env);
    }

    private void SendValidated(string deviceId, string sessionId, ProtocolEnvelope env)
    {
        var json = JsonSerializer.Serialize(env, ProtocolJson.Options);
        if (Encoding.UTF8.GetByteCount(json) <= PcRemoteProtocolBounds.MaxEnvelopeBytes)
        {
            _sendRawEnvelope(deviceId, sessionId, json);
        }
    }

    private (bool Ok, string Status, int? VolumePercent, bool? IsMuted, string? Detail) DefaultExecuteCommand(
        string deviceId, PcRemoteCommandPayload cmd)
    {
        switch (cmd.Action)
        {
            case PcRemoteActions.PointerMove:
                return WindowsPcInputExecutor.MoveRelative(cmd.Dx, cmd.Dy)
                    ? (true, PcRemoteAckStatuses.Executed, null, null, null)
                    : (false, PcRemoteAckStatuses.Failed, null, null, "Cursor move failed.");

            case PcRemoteActions.PointerClick:
            case PcRemoteActions.PointerDown:
            case PcRemoteActions.PointerUp:
                return WindowsPcInputExecutor.MouseButtonAction(cmd.Action, cmd.Button, cmd.DoubleClick)
                    ? (true, PcRemoteAckStatuses.Executed, null, null, null)
                    : (false, PcRemoteAckStatuses.Failed, null, null, "Mouse action failed.");

            case PcRemoteActions.PointerScroll:
                return WindowsPcInputExecutor.Scroll(cmd.Dx, cmd.Dy)
                    ? (true, PcRemoteAckStatuses.Executed, null, null, null)
                    : (false, PcRemoteAckStatuses.Failed, null, null, "Scroll failed.");

            case PcRemoteActions.TypeText:
                return WindowsPcInputExecutor.TypeText(cmd.Text!)
                    ? (true, PcRemoteAckStatuses.Executed, null, null, null)
                    : (false, PcRemoteAckStatuses.Failed, null, null, "Text input failed.");

            case PcRemoteActions.KeyTap:
                return WindowsPcInputExecutor.TapKey(cmd.Key!)
                    ? (true, PcRemoteAckStatuses.Executed, null, null, null)
                    : (false, PcRemoteAckStatuses.Unsupported, null, null, "Key rejected.");

            case PcRemoteActions.Presentation:
                return WindowsPcInputExecutor.ExecutePresentation(cmd.Text!)
                    ? (true, PcRemoteAckStatuses.Executed, null, null, null)
                    : (false, PcRemoteAckStatuses.Failed, null, null, "Presentation shortcut failed.");

            case PcRemoteActions.SetVolume:
            {
                var (pct, muted, ok) = WindowsPcInputExecutor.SetMasterVolumePercent(cmd.Percent!.Value);
                return ok
                    ? (true, PcRemoteAckStatuses.Executed, pct, muted, "Volume updated.")
                    : (false, PcRemoteAckStatuses.Failed, null, null, "Master volume unavailable.");
            }

            case PcRemoteActions.ToggleMute:
            {
                var (pct, muted, ok) = WindowsPcInputExecutor.ToggleMasterMute();
                return ok
                    ? (true, PcRemoteAckStatuses.Executed, pct, muted, muted ? "Muted" : "Unmuted")
                    : (false, PcRemoteAckStatuses.Failed, null, null, "Mute unavailable.");
            }

            case PcRemoteActions.LockPc:
                _log?.Invoke($"[PcRemote] Locking Windows workstation per confirmed request on {_hostName}.");
                return WindowsPcInputExecutor.LockCurrentSession()
                    ? (true, PcRemoteAckStatuses.Executed, null, null, "Workstation locked.")
                    : (false, PcRemoteAckStatuses.Failed, null, null, "LockWorkStation failed.");

            case PcRemoteActions.FindPc:
            {
                var hint = _endpointHintProvider();
                lock (_lock)
                {
                    _isFindAlertActive = true;
                    _findAlertDeviceName = deviceId;
                }
                _log?.Invoke($"[PcRemote] Find PC ping received on {_hostName} ({hint ?? "LAN"}).");
                try { FindPcRequested?.Invoke(deviceId); } catch { }
                return (true, PcRemoteAckStatuses.Executed, null, null,
                    hint is not null ? $"PC located at {hint}" : $"{_hostName} responded on local network.");
            }

            case PcRemoteActions.RingPc:
            {
                var (started, detail) = _ringAction(true);
                if (started)
                {
                    lock (_lock)
                    {
                        _isRinging = true;
                        _isFindAlertActive = true;
                        _findAlertDeviceName = deviceId;
                    }
                    try { FindPcRequested?.Invoke(deviceId); } catch { }
                    return (true, PcRemoteAckStatuses.Executed, null, null, detail);
                }
                return (false, PcRemoteAckStatuses.Failed, null, null, detail);
            }

            case PcRemoteActions.StopRingPc:
            {
                var (_, detail) = _ringAction(false);
                lock (_lock)
                {
                    _isRinging = false;
                }
                return (true, PcRemoteAckStatuses.Executed, null, null, detail);
            }

            case PcRemoteActions.SleepPc:
                if (!_isSleepSupported())
                {
                    return (false, PcRemoteAckStatuses.Unsupported, null, null, "Sleep mode is not enabled on this PC.");
                }
                _log?.Invoke($"[PcRemote] Putting {_hostName} to sleep per confirmed request.");
                return (true, PcRemoteAckStatuses.Executed, null, null, $"Putting {_hostName} to sleep...");

            case PcRemoteActions.HibernatePc:
                if (!_isHibernateSupported())
                {
                    return (false, PcRemoteAckStatuses.Unsupported, null, null, "Hibernation is not enabled on this Windows PC.");
                }
                _log?.Invoke($"[PcRemote] Hibernating {_hostName} per confirmed request.");
                return (true, PcRemoteAckStatuses.Executed, null, null, $"Hibernating {_hostName}...");

            case PcRemoteActions.RestartPc:
                _log?.Invoke($"[PcRemote] Scheduling restart on {_hostName} per confirmed request.");
                return (true, PcRemoteAckStatuses.Executed, null, null, $"Restarting {_hostName} in 3s...");

            case PcRemoteActions.ShutdownPc:
                _log?.Invoke($"[PcRemote] Scheduling shutdown on {_hostName} per confirmed request.");
                return (true, PcRemoteAckStatuses.Executed, null, null, $"Shutting down {_hostName} in 3s...");

            default:
                return (false, PcRemoteAckStatuses.Unsupported, null, null, "Unsupported action.");
        }
    }

    private void ExecutePowerActionDefault(string action)
    {
        switch (action)
        {
            case PcRemoteActions.SleepPc:
                if (!WindowsPcInputExecutor.SuspendPc(hibernate: false, out var sleepErr))
                    _log?.Invoke($"[PcRemote] Sleep failed: {sleepErr}");
                break;

            case PcRemoteActions.HibernatePc:
                if (!WindowsPcInputExecutor.SuspendPc(hibernate: true, out var hibErr))
                    _log?.Invoke($"[PcRemote] Hibernate failed: {hibErr}");
                break;

            case PcRemoteActions.RestartPc:
                if (!WindowsPcInputExecutor.InitiateShutdownOrRestart(reboot: true, out var restartErr))
                    _log?.Invoke($"[PcRemote] Restart failed: {restartErr}");
                break;

            case PcRemoteActions.ShutdownPc:
                if (!WindowsPcInputExecutor.InitiateShutdownOrRestart(reboot: false, out var shutErr))
                    _log?.Invoke($"[PcRemote] Shutdown failed: {shutErr}");
                break;
        }
    }

    private void RaiseChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _devices.Clear();
            _isRinging = false;
        }
        try { _ownedRingService?.Dispose(); } catch { }
    }
}
