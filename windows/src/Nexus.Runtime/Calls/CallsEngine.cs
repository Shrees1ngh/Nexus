using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.Calls;

public sealed record DeviceCallsSnapshot(
    string DeviceId,
    bool IsConnected,
    bool IsSupportedByPeer,
    bool EnabledOnWindows,
    CallsStatusPayload? AndroidStatus,
    IReadOnlyList<CallEntryDto> Recents,
    IReadOnlyList<ContactEntryDto> Contacts,
    CallsLiveStatePayload? LiveCall,
    bool IsCommandPending,
    string? LastFeedback,
    bool LastFeedbackIsError);

[SupportedOSPlatform("windows")]
public sealed class CallsEngine : IDisposable
{
    public const int MaxPendingCommands = 16;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<string, string, string, bool> _sendRawEnvelope;
    private readonly Action<string>? _log;
    private readonly CallsAudioCoordinator? _audioCoordinator;
    private readonly object _lock = new();

    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledDeviceIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingCommandEntry> _pending = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action? CallsChanged;

    private sealed class SnapshotBuffer
    {
        public string SyncId { get; set; } = string.Empty;
        public int TotalChunks { get; set; }
        public Dictionary<int, IReadOnlyList<CallEntryDto>> RecentChunks { get; } = new();
        public Dictionary<int, IReadOnlyList<ContactEntryDto>> ContactChunks { get; } = new();
    }

    private sealed class DeviceState
    {
        public string SessionId { get; set; } = string.Empty;
        public string? DeviceName { get; set; }
        public bool IsSupported { get; set; }
        public long LastStatusSeq { get; set; }
        public long LastSnapshotSeq { get; set; }
        public long LastLiveSeq { get; set; }
        public CallsStatusPayload? AndroidStatus { get; set; }
        public List<CallEntryDto> Recents { get; set; } = [];
        public List<ContactEntryDto> Contacts { get; set; } = [];
        public SnapshotBuffer? PendingRecents { get; set; }
        public SnapshotBuffer? PendingContacts { get; set; }
        public CallsLiveStatePayload? LiveCall { get; set; }
        public DateTimeOffset PcAudioIntentUntil { get; set; }
        public string? LastFeedback { get; set; }
        public bool LastFeedbackIsError { get; set; }
    }

    private sealed class PendingCommandEntry : IDisposable
    {
        public string DeviceId { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public string Action { get; init; } = string.Empty;
        public Timer? TimeoutTimer { get; set; }
        public void Dispose() => TimeoutTimer?.Dispose();
    }

    public CallsEngine(
        Func<string, string, string, bool> sendRawEnvelope,
        Action<string>? log = null,
        CallsAudioCoordinator? audioCoordinator = null)
    {
        _sendRawEnvelope = sendRawEnvelope;
        _log = log;
        _audioCoordinator = audioCoordinator;
        if (_audioCoordinator is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            _audioCoordinator.StateChanged += RaiseChanged;
        }
    }

    public CallsAudioState? CurrentAudioState =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? _audioCoordinator?.CurrentState : null;

    public (bool Success, string? ErrorMessage) SetMicrophoneMuted(bool muted) =>
        _audioCoordinator is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
            ? _audioCoordinator.SetMicrophoneMuted(muted)
            : (false, "Bluetooth HFP audio service unavailable.");

    public void SetPreferredAudioDevices(string? speakerId, string? micId)
    {
        if (_audioCoordinator is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            _audioCoordinator.SetPreferredAudioDevices(speakerId, micId);
        }
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> peerCapabilities, string sessionId, string? deviceName = null)
    {
        var supported = peerCapabilities.Contains(Capabilities.CallsV1, StringComparer.Ordinal);
        bool enabled;
        lock (_lock)
        {
            if (_disposed) return;
            enabled = _enabledDeviceIds.Contains(deviceId);
            _devices[deviceId] = new DeviceState
            {
                SessionId = sessionId,
                DeviceName = deviceName,
                IsSupported = supported,
                LastFeedback = supported
                    ? (enabled ? "Syncing phone calls..." : "Enable Phone calls & contacts on Windows.")
                    : "Update Nexus on your phone to use Calls & Contacts."
            };
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            _audioCoordinator?.SetTargetDeviceInfo(deviceName, null);
        }
        if (supported && enabled)
        {
            SendRequest(deviceId, sessionId, "session_start");
        }
        RaiseChanged();
    }

    public void OnPeerDisconnected(string deviceId)
    {
        CancelPendingForDevice(deviceId);
        lock (_lock)
        {
            if (!_devices.Remove(deviceId)) return;
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            _audioCoordinator?.StopForDevice(deviceId);
        RaiseChanged();
    }

    public void RevokePeer(string deviceId)
    {
        CancelPendingForDevice(deviceId);
        lock (_lock)
        {
            _enabledDeviceIds.Remove(deviceId);
            _devices.Remove(deviceId);
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            _audioCoordinator?.StopForDevice(deviceId);
        RaiseChanged();
    }

    public bool IsEnabledForDevice(string deviceId)
    {
        lock (_lock) return _enabledDeviceIds.Contains(deviceId);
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
                if (!enabled)
                {
                    st.Recents.Clear();
                    st.Contacts.Clear();
                    st.PendingRecents = null;
                    st.PendingContacts = null;
                    st.LiveCall = null;
                    st.PcAudioIntentUntil = default;
                    st.LastFeedback = "Phone calls & contacts disabled for this device.";
                    st.LastFeedbackIsError = false;
                }
            }
        }

        if (!enabled)
        {
            CancelPendingForDevice(deviceId);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                _audioCoordinator?.StopForDevice(deviceId);
        }
        else if (activeSession is not null && isSupported)
        {
            SendRequest(deviceId, activeSession, "user_enabled");
        }
        RaiseChanged();
    }

    public DeviceCallsSnapshot GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new DeviceCallsSnapshot(string.Empty, false, false, false, null, [], [], null, false, null, false);
        }
        lock (_lock)
        {
            var winEnabled = _enabledDeviceIds.Contains(deviceId);
            if (!_devices.TryGetValue(deviceId, out var st))
            {
                return new DeviceCallsSnapshot(deviceId, false, false, winEnabled, null, [], [], null, false, "Phone offline", false);
            }
            var pending = _pending.Values.Any(p => string.Equals(p.DeviceId, deviceId, StringComparison.Ordinal));
            return new DeviceCallsSnapshot(
                deviceId,
                true,
                st.IsSupported,
                winEnabled,
                st.AndroidStatus,
                winEnabled ? st.Recents.ToList() : [],
                winEnabled ? st.Contacts.ToList() : [],
                winEnabled ? st.LiveCall : null,
                pending,
                st.LastFeedback,
                st.LastFeedbackIsError);
        }
    }

    public (bool Sent, string? ErrorMessage) SendDial(
        string deviceId,
        string rawPhoneNumber,
        string? provider = null,
        string? simId = null)
    {
        var sanitized = CallsProtocolValidator.SanitizeDialableNumber(rawPhoneNumber);
        if (sanitized is null)
        {
            return (false, "Enter a valid phone number first.");
        }
        return SendCommand(deviceId, CallsActions.Dial, sanitized, provider, simId);
    }

    public (bool Sent, string? ErrorMessage) SendText(
        string deviceId,
        string rawPhoneNumber,
        string? provider = null)
    {
        var sanitized = CallsProtocolValidator.SanitizeDialableNumber(rawPhoneNumber);
        if (sanitized is null)
        {
            return (false, "Enter a valid phone number first.");
        }
        return SendCommand(deviceId, CallsActions.OpenSms, sanitized, provider, null);
    }

    public async Task<(bool Sent, string? ErrorMessage)> SendAnswerAsync(string deviceId)
    {
        DeviceState session;
        CallsLiveStatePayload ringing;
        string? bluetoothName;
        lock (_lock)
        {
            if (_disposed || !_enabledDeviceIds.Contains(deviceId) ||
                !_devices.TryGetValue(deviceId, out var current) || !current.IsSupported ||
                current.AndroidStatus is not { EnabledForHost: true } status ||
                current.LiveCall is not { CallState: CallsLiveStates.Ringing, CanAnswer: true } incoming)
                return (false, "The phone is no longer available to answer.");
            session = current;
            ringing = incoming;
            session.PcAudioIntentUntil = DateTimeOffset.UtcNow + CommandTimeout;
            bluetoothName = status.BluetoothDeviceName;
        }

        bool StillRinging()
        {
            lock (_lock)
                return !_disposed && _enabledDeviceIds.Contains(deviceId) &&
                    _devices.GetValueOrDefault(deviceId) == session && session.LiveCall == ringing &&
                    session.AndroidStatus?.EnabledForHost == true;
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) &&
            _audioCoordinator is not null && !string.IsNullOrWhiteSpace(bluetoothName))
        {
            try
            {
                if (await _audioCoordinator.TryAcceptIncomingCallOnHfpAsync(bluetoothName, StillRinging))
                    return (true, null);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[CallsHFP] Native answer failed: {ex.GetType().Name}");
            }
        }
        if (!StillRinging()) return (false, null);
        _log?.Invoke("[CallsHFP] Using Android answer fallback.");
        return SendCommand(deviceId, CallsActions.Answer, null);
    }

    public (bool Sent, string? ErrorMessage) SendEnd(string deviceId) =>
        SendCommand(deviceId, CallsActions.End, null);

    public (bool Sent, string? Message) RequestRefresh(string deviceId)
    {
        string? sess;
        lock (_lock)
        {
            if (_disposed) return (false, "Calls engine disposed.");
            if (!_enabledDeviceIds.Contains(deviceId)) return (false, "Enable Phone calls & contacts first.");
            if (!_devices.TryGetValue(deviceId, out var st) || !st.IsSupported)
                return (false, "Phone offline or does not support Calls.");
            sess = st.SessionId;
        }
        return SendRequest(deviceId, sess, "manual_refresh")
            ? (true, "Refreshing calls & contacts...")
            : (false, "Failed to send refresh request.");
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
            case MessageTypes.CallsStatus:
            {
                CallsStatusPayload? status;
                try { status = payload?.Deserialize<CallsStatusPayload>(ProtocolJson.Options); }
                catch { return; }
                if (!CallsProtocolValidator.ValidateStatus(status, serializedEnvelopeBytes).IsValid || status is null) return;
                string? deviceName = null;
                lock (_lock)
                {
                    if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
                    if (status.SequenceNumber <= st.LastStatusSeq) return;
                    st.LastStatusSeq = status.SequenceNumber;
                    st.AndroidStatus = status;
                    deviceName = st.DeviceName;
                    if (!status.EnabledForHost)
                    {
                        st.Recents.Clear();
                        st.Contacts.Clear();
                        st.LiveCall = null;
                    }
                }
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                {
                    _audioCoordinator?.SetTargetDeviceInfo(deviceName, status.BluetoothDeviceName);
                    if (!status.EnabledForHost)
                        _audioCoordinator?.StopForDevice(deviceId);
                }
                RaiseChanged();
                break;
            }

            case MessageTypes.CallsSnapshot:
            {
                CallsSnapshotPayload? chunk;
                try { chunk = payload?.Deserialize<CallsSnapshotPayload>(ProtocolJson.Options); }
                catch { return; }
                if (!CallsProtocolValidator.ValidateSnapshot(chunk, serializedEnvelopeBytes).IsValid || chunk is null) return;
                lock (_lock)
                {
                    if (!_enabledDeviceIds.Contains(deviceId)) return;
                    if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
                    if (chunk.SequenceNumber <= st.LastSnapshotSeq) return;
                    st.LastSnapshotSeq = chunk.SequenceNumber;

                    if (chunk.Kind == CallsSnapshotKinds.Recents)
                    {
                        if (st.PendingRecents is null || st.PendingRecents.SyncId != chunk.SyncId)
                        {
                            st.PendingRecents = new SnapshotBuffer { SyncId = chunk.SyncId, TotalChunks = chunk.TotalChunks };
                        }
                        if (st.PendingRecents.TotalChunks != chunk.TotalChunks) return;
                        st.PendingRecents.RecentChunks[chunk.ChunkIndex] = chunk.Recents ?? [];
                        if (st.PendingRecents.RecentChunks.Count == chunk.TotalChunks)
                        {
                            var merged = new List<CallEntryDto>(chunk.TotalItems);
                            var valid = true;
                            for (var i = 0; i < chunk.TotalChunks; i++)
                            {
                                if (!st.PendingRecents.RecentChunks.TryGetValue(i, out var slice))
                                {
                                    valid = false;
                                    break;
                                }
                                merged.AddRange(slice);
                            }
                            if (valid)
                            {
                                st.Recents = merged;
                                st.PendingRecents = null;
                            }
                        }
                    }
                    else
                    {
                        if (st.PendingContacts is null || st.PendingContacts.SyncId != chunk.SyncId)
                        {
                            st.PendingContacts = new SnapshotBuffer { SyncId = chunk.SyncId, TotalChunks = chunk.TotalChunks };
                        }
                        if (st.PendingContacts.TotalChunks != chunk.TotalChunks) return;
                        st.PendingContacts.ContactChunks[chunk.ChunkIndex] = chunk.Contacts ?? [];
                        if (st.PendingContacts.ContactChunks.Count == chunk.TotalChunks)
                        {
                            var merged = new List<ContactEntryDto>(chunk.TotalItems);
                            var valid = true;
                            for (var i = 0; i < chunk.TotalChunks; i++)
                            {
                                if (!st.PendingContacts.ContactChunks.TryGetValue(i, out var slice))
                                {
                                    valid = false;
                                    break;
                                }
                                merged.AddRange(slice);
                            }
                            if (valid)
                            {
                                st.Contacts = merged;
                                st.PendingContacts = null;
                            }
                        }
                    }
                }
                RaiseChanged();
                break;
            }

            case MessageTypes.CallsLiveState:
            {
                CallsLiveStatePayload? live;
                try { live = payload?.Deserialize<CallsLiveStatePayload>(ProtocolJson.Options); }
                catch { return; }
                if (!CallsProtocolValidator.ValidateLiveState(live, serializedEnvelopeBytes).IsValid || live is null) return;
                var isOffhook = false;
                bool preferPc;
                string? deviceName = null;
                lock (_lock)
                {
                    if (!_enabledDeviceIds.Contains(deviceId)) return;
                    if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
                    if (live.SequenceNumber <= st.LastLiveSeq) return;
                    st.LastLiveSeq = live.SequenceNumber;
                    preferPc = st.PcAudioIntentUntil > DateTimeOffset.UtcNow;
                    if (live.CallState != CallsLiveStates.Ringing || st.LiveCall?.CallState != CallsLiveStates.Ringing)
                        st.PcAudioIntentUntil = default;
                    st.LiveCall = live.CallState == CallsLiveStates.Idle ? null : live;
                    st.LastFeedback = null;
                    st.LastFeedbackIsError = false;
                    isOffhook = live.CallState == CallsLiveStates.Offhook;
                    deviceName = st.DeviceName;
                }
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                {
                    if (isOffhook)
                        _audioCoordinator?.SetCallSessionState(deviceId, deviceName, true, preferPc);
                    else
                        _audioCoordinator?.StopForDevice(deviceId);
                }
                RaiseChanged();
                break;
            }

            case MessageTypes.CallsCommandAck:
            {
                CallsCommandAckPayload? ack;
                try { ack = payload?.Deserialize<CallsCommandAckPayload>(ProtocolJson.Options); }
                catch { return; }
                if (!CallsProtocolValidator.ValidateCommandAck(ack, serializedEnvelopeBytes).IsValid || ack is null) return;
                if (string.IsNullOrEmpty(replyTo)) return;

                if (_pending.TryRemove(replyTo, out var pending))
                {
                    var match = string.Equals(pending.DeviceId, deviceId, StringComparison.Ordinal) &&
                                string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal) &&
                                string.Equals(pending.Action, ack.Action, StringComparison.Ordinal);
                    if (!match)
                    {
                        _pending.TryAdd(replyTo, pending);
                        return;
                    }
                    pending.Dispose();
                }

                lock (_lock)
                {
                    if (_devices.TryGetValue(deviceId, out var st) && st.SessionId == sessionId)
                    {
                        if (ack.Action is CallsActions.Answer or CallsActions.Dial && ack.Status != CallsAckStatuses.Executed)
                            st.PcAudioIntentUntil = default;
                        st.LastFeedback = ack.Detail ?? ack.Status;
                        st.LastFeedbackIsError = ack.Status is not (CallsAckStatuses.Executed or CallsAckStatuses.DialerOpened);
                    }
                }
                _log?.Invoke($"[Calls] {ack.Action} -> {ack.Status}");
                RaiseChanged();
                break;
            }
        }
    }

    private (bool Sent, string? ErrorMessage) SendCommand(
        string deviceId,
        string action,
        string? phoneNumber,
        string? provider = null,
        string? simId = null)
    {
        string sess;
        lock (_lock)
        {
            if (_disposed) return (false, "Calls engine stopped.");
            if (!_enabledDeviceIds.Contains(deviceId))
                return (false, "Turn on 'Allow phone calls & contacts' first.");
            if (!_devices.TryGetValue(deviceId, out var st) || !st.IsSupported)
                return (false, "Phone is offline or does not support Calls.");
            if (_pending.Values.Count(p => p.DeviceId == deviceId) >= MaxPendingCommands)
                return (false, "Too many pending call requests. Try again.");
            sess = st.SessionId;
        }

        var envId = Guid.NewGuid().ToString();
        var cmdId = Guid.NewGuid().ToString("N");
        var cmd = new CallsCommandPayload(cmdId, action, phoneNumber, provider, simId);
        if (!CallsProtocolValidator.ValidateCommand(cmd).IsValid)
            return (false, "Invalid call command.");

        var env = new ProtocolEnvelope(
            1,
            MessageTypes.CallsCommand,
            envId,
            DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(cmd, ProtocolJson.Options));
        var json = JsonSerializer.Serialize(env, ProtocolJson.Options);
        if (Encoding.UTF8.GetByteCount(json) > CallsProtocolBounds.MaxEnvelopeBytes)
            return (false, "Command exceeds size budget.");

        var entry = new PendingCommandEntry { DeviceId = deviceId, SessionId = sess, Action = action };
        entry.TimeoutTimer = new Timer(_ => OnCommandTimeout(envId, deviceId, sess), null, CommandTimeout, Timeout.InfiniteTimeSpan);
        _pending[envId] = entry;

        if (action == CallsActions.Dial)
        {
            lock (_lock)
                if (_devices.TryGetValue(deviceId, out var st) && st.SessionId == sess)
                    st.PcAudioIntentUntil = DateTimeOffset.UtcNow + CommandTimeout;
        }

        if (!_sendRawEnvelope(deviceId, sess, json))
        {
            if (_pending.TryRemove(envId, out var removed)) removed.Dispose();
            lock (_lock)
                if (action is CallsActions.Dial or CallsActions.Answer &&
                    _devices.TryGetValue(deviceId, out var st) && st.SessionId == sess)
                    st.PcAudioIntentUntil = default;
            return (false, "Failed to reach phone.");
        }

        lock (_lock)
        {
            if (_devices.TryGetValue(deviceId, out var st) && st.SessionId == sess)
            {
                st.LastFeedback = action == CallsActions.Dial ? "Placing call on phone..." : $"Sending {action}...";
                st.LastFeedbackIsError = false;
            }
        }
        RaiseChanged();
        return (true, null);
    }

    private void OnCommandTimeout(string envId, string deviceId, string sess)
    {
        if (_pending.TryRemove(envId, out var expired))
        {
            expired.Dispose();
            lock (_lock)
            {
                if (_devices.TryGetValue(deviceId, out var st) && st.SessionId == sess)
                {
                    st.LastFeedback = "Phone did not confirm the call request in time.";
                    st.LastFeedbackIsError = true;
                }
            }
            RaiseChanged();
        }
    }

    private bool SendRequest(string deviceId, string sessionId, string reason)
    {
        var req = new CallsRequestPayload(reason);
        var env = new ProtocolEnvelope(
            1,
            MessageTypes.CallsRequest,
            Guid.NewGuid().ToString(),
            DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(req, ProtocolJson.Options));
        var json = JsonSerializer.Serialize(env, ProtocolJson.Options);
        if (Encoding.UTF8.GetByteCount(json) > CallsProtocolBounds.MaxEnvelopeBytes) return false;
        return _sendRawEnvelope(deviceId, sessionId, json);
    }

    private void CancelPendingForDevice(string deviceId)
    {
        foreach (var kv in _pending)
        {
            if (string.Equals(kv.Value.DeviceId, deviceId, StringComparison.Ordinal) &&
                _pending.TryRemove(kv.Key, out var entry))
            {
                entry.Dispose();
            }
        }
    }

    private void RaiseChanged()
    {
        try { CallsChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_audioCoordinator is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            _audioCoordinator.StateChanged -= RaiseChanged;
            _audioCoordinator.SetCallSessionState(null, null, false);
        }
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _devices.Clear();
        }
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var e)) e.Dispose();
        }
    }
}
