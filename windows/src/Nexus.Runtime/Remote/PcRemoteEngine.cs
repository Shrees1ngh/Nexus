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
    string StatusMessage);

[SupportedOSPlatform("windows")]
public sealed class PcRemoteEngine : IDisposable
{
    private readonly Func<string, string, string, bool> _sendRawEnvelope;
    private readonly Func<string, PcRemoteCommandPayload, (bool Ok, string Status, int? VolumePercent, bool? IsMuted, string? Detail)> _executor;
    private readonly Func<(int Percent, bool IsMuted, bool Available)> _readVolumeState;
    private readonly string _hostName;
    private readonly Action<string>? _log;

    private readonly object _lock = new();
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledDeviceIds = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action? StateChanged;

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
        Action<string>? log = null)
    {
        _sendRawEnvelope = sendRawEnvelope;
        _hostName = hostName;
        _executor = executor ?? DefaultExecuteCommand;
        _readVolumeState = readVolumeState ?? WindowsPcInputExecutor.GetMasterVolumeState;
        _log = log;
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
        lock (_lock)
        {
            _enabledDeviceIds.Remove(deviceId);
            _devices.Remove(deviceId);
        }
        RaiseChanged();
    }

    public bool IsEnabledForDevice(string deviceId)
    {
        lock (_lock)
        {
            return _enabledDeviceIds.Contains(deviceId);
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

    public PcRemoteDeviceSnapshot GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new PcRemoteDeviceSnapshot(string.Empty, false, false, 0, false, "No device selected");
        }
        lock (_lock)
        {
            var enabled = _enabledDeviceIds.Contains(deviceId);
            if (!_devices.TryGetValue(deviceId, out var st))
            {
                return new PcRemoteDeviceSnapshot(deviceId, false, enabled, 0, false, "Phone offline");
            }
            return new PcRemoteDeviceSnapshot(deviceId, st.IsSupported, enabled, st.VolumePercent, st.IsMuted, st.StatusMessage);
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
                bool rateLimited = false;
                lock (_lock)
                {
                    if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
                    enabled = _enabledDeviceIds.Contains(deviceId);
                    var now = Environment.TickCount64;
                    if (now - st.CommandWindowStartTicks >= 1000)
                    {
                        st.CommandWindowStartTicks = now;
                        st.CommandWindowCount = 0;
                    }
                    st.CommandWindowCount++;
                    // Pointer move/scroll gets up to 150 msgs/sec; discrete commands capped reasonably.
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
                if (cmd.Action == PcRemoteActions.LockPc && !cmd.Confirmed)
                {
                    SendAck(deviceId, sessionId, envelopeId, new PcRemoteCommandAckPayload(
                        cmd.SessionId, cmd.Action, PcRemoteAckStatuses.ConfirmationRequired, Detail: "Confirmation required before locking PC."));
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
                if (cmd.Action is PcRemoteActions.SetVolume or PcRemoteActions.ToggleMute)
                {
                    RaiseChanged();
                }
                break;
            }
        }
    }

    private void PushStatusAndState(string deviceId, string sessionId, string reason)
    {
        bool enabled;
        long seqStatus;
        long seqState;
        var vol = _readVolumeState();
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
            enabled = _enabledDeviceIds.Contains(deviceId);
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
                    new PcRemoteStatePayload(seqState, DateTimeOffset.UtcNow.ToString("O"), vol.Percent, vol.IsMuted, true, _hostName),
                    ProtocolJson.Options));
            SendValidated(deviceId, sessionId, stateEnv);
        }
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
        string _, PcRemoteCommandPayload cmd)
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

            default:
                return (false, PcRemoteAckStatuses.Unsupported, null, null, "Unsupported action.");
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
            _disposed = true;
            _devices.Clear();
        }
    }
}
