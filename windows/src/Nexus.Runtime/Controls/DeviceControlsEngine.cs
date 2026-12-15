using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.Controls;

public sealed record DeviceControlCommandFeedback(
    string EnvelopeId,
    string Target,
    string Status,
    string Message,
    bool IsError,
    DateTimeOffset OccurredAtUtc);

public sealed record DeviceControlsSnapshot(
    string DeviceId,
    bool IsConnected,
    bool SupportedByPeer,
    bool WindowsEnabled,
    DeviceControlsStatusPayload? RemoteStatus,
    DeviceControlsStatePayload? LatestState,
    int PendingCommandCount,
    DeviceControlCommandFeedback? LastCommandFeedback);

/// <summary>
/// Ephemeral (RAM-only) Windows controller engine for <c>device.controls.v1</c>.
/// Tracks peer-isolated Android phone controls (media volume, brightness, audio route,
/// Do Not Disturb, torch, ring mode), per-device default-false opt-in, rate limits,
/// and 5-second command ack deadlines.
/// </summary>
public sealed class DeviceControlsEngine : IDisposable
{
    public static readonly TimeSpan InboundRateWindow = TimeSpan.FromSeconds(10);
    public const int MaxInboundFramesPerWindow = 40;
    public static readonly TimeSpan OutboundCommandWindow = TimeSpan.FromSeconds(5);
    public const int MaxOutboundCommandsPerWindow = 30;
    public const int MaxPendingCommandsPerDevice = 8;
    public static readonly TimeSpan CommandAckTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ManualRefreshCooldown = TimeSpan.FromSeconds(2);

    private sealed record PendingCommandEntry(
        string EnvelopeId,
        string SessionId,
        string Target,
        DateTimeOffset SentAtUtc,
        DateTimeOffset DeadlineUtc);

    private sealed class PeerEntry
    {
        public string SessionId;
        public bool Supported;
        public bool IsConnected;
        public long LastSequence;
        public DeviceControlsStatusPayload? RemoteStatus;
        public DeviceControlsStatePayload? LatestState;
        public readonly Dictionary<string, PendingCommandEntry> PendingCommands = new(StringComparer.Ordinal);
        public readonly Queue<DateTimeOffset> InboundRateTimestamps = new();
        public readonly Queue<DateTimeOffset> OutboundCommandTimestamps = new();
        public DateTimeOffset? LastRefreshRequestedAtUtc;
        public DeviceControlCommandFeedback? LastCommandFeedback;

        public PeerEntry(string sessionId, bool supported)
        {
            SessionId = sessionId;
            Supported = supported;
        }
    }

    private readonly Func<string, string, string, bool> _sendRawEnvelope;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, PeerEntry> _peers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledDevices = new(StringComparer.Ordinal);
    private readonly Timer? _timeoutSweepTimer;
    private bool _disposed;

    public event Action? DeviceControlsChanged;

    public DeviceControlsEngine(
        Func<string, string, string, bool> sendRawEnvelope,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null,
        bool enableBackgroundTimeoutTimer = true)
    {
        _sendRawEnvelope = sendRawEnvelope ?? throw new ArgumentNullException(nameof(sendRawEnvelope));
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        if (enableBackgroundTimeoutTimer)
        {
            _timeoutSweepTimer = new Timer(_ => SweepExpiredPendingCommands(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    public bool IsDeviceControlsEnabledForDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        lock (_gate) return _enabledDevices.Contains(deviceId);
    }

    public IReadOnlyDictionary<string, DeviceControlsSnapshot> GetSnapshots()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, DeviceControlsSnapshot>(_peers.Count, StringComparer.Ordinal);
            foreach (var (deviceId, entry) in _peers)
            {
                result[deviceId] = BuildSnapshotLocked(deviceId, entry);
            }
            return result;
        }
    }

    public DeviceControlsSnapshot? GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (_gate)
        {
            return _peers.TryGetValue(deviceId, out var entry)
                ? BuildSnapshotLocked(deviceId, entry)
                : null;
        }
    }

    public void SetDeviceControlsEnabledForDevice(string deviceId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        string? refreshSessionId = null;
        string? refreshJson = null;
        var changed = false;

        lock (_gate)
        {
            changed = enabled ? _enabledDevices.Add(deviceId) : _enabledDevices.Remove(deviceId);
            if (_peers.TryGetValue(deviceId, out var entry))
            {
                if (!enabled)
                {
                    entry.LatestState = null;
                    entry.PendingCommands.Clear();
                    entry.LastCommandFeedback = null;
                    changed = true;
                }
                else if (entry.IsConnected && entry.Supported)
                {
                    refreshSessionId = entry.SessionId;
                    refreshJson = BuildRequestJson(DeviceControlsRequestReasons.UserEnabled);
                }
            }
        }

        if (refreshSessionId is not null && refreshJson is not null)
        {
            _sendRawEnvelope(deviceId, refreshSessionId, refreshJson);
        }

        if (changed) RaiseChangedSafely();
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> peerCapabilities, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId)) return;
        var supported = peerCapabilities.Contains(Capabilities.DeviceControlsV1, StringComparer.Ordinal);

        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry))
            {
                entry = new PeerEntry(sessionId, supported) { IsConnected = true };
                _peers[deviceId] = entry;
            }
            else if (!string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                entry.SessionId = sessionId;
                entry.Supported = supported;
                entry.LastSequence = 0;
                entry.IsConnected = true;
                entry.RemoteStatus = null;
                entry.LatestState = null;
                entry.PendingCommands.Clear();
                entry.InboundRateTimestamps.Clear();
                entry.OutboundCommandTimestamps.Clear();
                entry.LastRefreshRequestedAtUtc = null;
                entry.LastCommandFeedback = null;
            }
            else
            {
                entry.Supported = supported;
                entry.IsConnected = true;
            }
        }

        RaiseChangedSafely();
    }

    public void OnPeerDisconnected(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        var changed = false;
        lock (_gate)
        {
            if (_peers.TryGetValue(deviceId, out var entry))
            {
                entry.IsConnected = false;
                entry.RemoteStatus = null;
                entry.LatestState = null;
                entry.PendingCommands.Clear();
                entry.LastCommandFeedback = null;
                changed = true;
            }
        }

        if (changed) RaiseChangedSafely();
    }

    public void RevokePeer(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        var changed = false;
        lock (_gate)
        {
            changed |= _enabledDevices.Remove(deviceId);
            if (_peers.Remove(deviceId, out var entry))
            {
                entry.LatestState = null;
                entry.PendingCommands.Clear();
                changed = true;
            }
        }

        if (changed) RaiseChangedSafely();
    }

    public (bool Sent, string? ErrorMessage) SendCommand(
        string deviceId,
        string target,
        string action,
        int? intValue = null,
        bool? boolValue = null,
        string? modeValue = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return (false, "No device selected.");

        var envId = Guid.NewGuid().ToString("N");
        var payload = new DeviceControlsCommandPayload(target, action, intValue, boolValue, modeValue);
        var check = DeviceControlsProtocolValidator.ValidateCommand(payload, envId);
        if (!check.IsValid) return (false, check.ErrorMessage ?? "Invalid phone control command.");

        string? sessionId;
        string? rawJson;
        var now = _now();

        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) || !entry.IsConnected)
            {
                return (false, "Connect your phone to use controls.");
            }
            if (!entry.Supported)
            {
                return (false, "Update Nexus on your phone to use Phone controls.");
            }
            if (!_enabledDevices.Contains(deviceId))
            {
                return (false, "Enable Phone controls in Windows Settings first.");
            }
            if (entry.RemoteStatus is { } status &&
                !string.Equals(status.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return (false, "Turn on Share phone controls in Nexus on your phone.");
            }

            SweepExpiredPendingCommandsLocked(deviceId, entry, now);
            if (entry.PendingCommands.Count >= MaxPendingCommandsPerDevice)
            {
                return (false, "Too many pending phone control requests; wait a moment.");
            }
            if (!TryConsumeWindowLocked(entry.OutboundCommandTimestamps, MaxOutboundCommandsPerWindow, OutboundCommandWindow, now))
            {
                return (false, "Slow down phone control changes slightly.");
            }

            var env = new ProtocolEnvelope(
                V: ProtocolNegotiator.CurrentProtocolVersion,
                Type: MessageTypes.DeviceControlsCommand,
                Id: envId,
                TimestampUtc: now,
                Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
            var serialized = ProtocolEnvelopeSerializer.SerializeAndValidate(env, DeviceControlsProtocolBounds.MaxEnvelopeBytes);
            if (!serialized.IsValid || serialized.RawJson is null)
            {
                return (false, serialized.ErrorMessage ?? "Command exceeds envelope size.");
            }

            sessionId = entry.SessionId;
            rawJson = serialized.RawJson;
            entry.PendingCommands[envId] = new PendingCommandEntry(envId, sessionId, target, now, now.Add(CommandAckTimeout));
        }

        var sent = _sendRawEnvelope(deviceId, sessionId, rawJson);
        if (!sent)
        {
            lock (_gate)
            {
                if (_peers.TryGetValue(deviceId, out var entry) && entry.SessionId == sessionId)
                {
                    entry.PendingCommands.Remove(envId);
                    entry.LastCommandFeedback = new DeviceControlCommandFeedback(
                        envId, target, DeviceControlAckStatuses.Failed,
                        "Could not send control command to phone.", true, _now());
                }
            }
            RaiseChangedSafely();
            return (false, "Could not send control command to phone.");
        }

        RaiseChangedSafely();
        return (true, null);
    }

    public (bool Sent, string? Message) RequestRefresh(
        string deviceId,
        string reason = DeviceControlsRequestReasons.ManualRefresh)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return (false, "No device selected.");

        string? sessionId;
        string? rawJson;
        var now = _now();

        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) || !entry.IsConnected)
            {
                return (false, "Connect your phone to refresh controls.");
            }
            if (!entry.Supported)
            {
                return (false, "Connected phone does not support Phone controls.");
            }
            if (!_enabledDevices.Contains(deviceId))
            {
                return (false, "Enable Phone controls to refresh.");
            }
            if (reason == DeviceControlsRequestReasons.ManualRefresh &&
                entry.LastRefreshRequestedAtUtc is { } prev &&
                now - prev >= TimeSpan.Zero &&
                now - prev < ManualRefreshCooldown)
            {
                return (false, "Control refresh throttled; please wait a moment.");
            }

            rawJson = BuildRequestJson(reason);
            if (rawJson is null) return (false, "Failed to encode refresh request.");
            entry.LastRefreshRequestedAtUtc = now;
            sessionId = entry.SessionId;
        }

        if (!_sendRawEnvelope(deviceId, sessionId, rawJson))
        {
            return (false, "Failed to send refresh request.");
        }

        return (true, "Requested phone control state.");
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
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId)) return;
        if (serializedEnvelopeBytes > DeviceControlsProtocolBounds.MaxEnvelopeBytes)
        {
            _log?.Invoke($"[DeviceControls] Rejected oversized frame from {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
            return;
        }

        switch (messageType)
        {
            case MessageTypes.DeviceControlsStatus:
                HandleStatusPayload(deviceId, sessionId, payload, serializedEnvelopeBytes);
                break;
            case MessageTypes.DeviceControlsState:
                HandleStatePayload(deviceId, sessionId, payload, serializedEnvelopeBytes);
                break;
            case MessageTypes.DeviceControlsCommandAck:
                HandleCommandAckPayload(deviceId, sessionId, replyTo, payload, serializedEnvelopeBytes);
                break;
        }
    }

    public void SweepExpiredPendingCommands()
    {
        var anyExpired = false;
        var now = _now();
        lock (_gate)
        {
            foreach (var (deviceId, entry) in _peers)
            {
                anyExpired |= SweepExpiredPendingCommandsLocked(deviceId, entry, now);
            }
        }
        if (anyExpired) RaiseChangedSafely();
    }

    private void HandleStatusPayload(string deviceId, string sessionId, JsonElement? payload, int serializedEnvelopeBytes)
    {
        DeviceControlsStatusPayload? status;
        try { status = payload?.Deserialize<DeviceControlsStatusPayload>(ProtocolJson.Options); }
        catch (JsonException) { return; }

        var check = DeviceControlsProtocolValidator.ValidateStatus(status, serializedEnvelopeBytes);
        if (!check.IsValid || status is null)
        {
            _log?.Invoke($"[DeviceControls] Rejected invalid status: {ProtocolValidator.SanitizeForLog(check.ErrorMessage, 128)}");
            return;
        }

        var updated = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !entry.Supported ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }
            var now = _now();
            if (!TryConsumeWindowLocked(entry.InboundRateTimestamps, MaxInboundFramesPerWindow, InboundRateWindow, now)) return;
            if (status.SequenceNumber <= entry.LastSequence) return;
            entry.LastSequence = status.SequenceNumber;
            entry.RemoteStatus = status;

            if (!string.Equals(status.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                entry.LatestState = null;
                entry.PendingCommands.Clear();
            }
            updated = true;
        }

        if (updated) RaiseChangedSafely();
    }

    private void HandleStatePayload(string deviceId, string sessionId, JsonElement? payload, int serializedEnvelopeBytes)
    {
        DeviceControlsStatePayload? state;
        try { state = payload?.Deserialize<DeviceControlsStatePayload>(ProtocolJson.Options); }
        catch (JsonException) { return; }

        var check = DeviceControlsProtocolValidator.ValidateState(state, serializedEnvelopeBytes);
        if (!check.IsValid || state is null)
        {
            _log?.Invoke($"[DeviceControls] Rejected invalid state: {ProtocolValidator.SanitizeForLog(check.ErrorMessage, 128)}");
            return;
        }

        var updated = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !entry.Supported ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }
            var now = _now();
            if (!TryConsumeWindowLocked(entry.InboundRateTimestamps, MaxInboundFramesPerWindow, InboundRateWindow, now)) return;
            if (state.SequenceNumber <= entry.LastSequence) return;
            entry.LastSequence = state.SequenceNumber;

            if (!_enabledDevices.Contains(deviceId) ||
                (entry.RemoteStatus is { } rs && !string.Equals(rs.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal)))
            {
                entry.LatestState = null;
                return;
            }

            entry.LatestState = state;
            updated = true;
        }

        if (updated) RaiseChangedSafely();
    }

    private void HandleCommandAckPayload(
        string deviceId,
        string sessionId,
        string? replyTo,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        DeviceControlsCommandAckPayload? ack;
        try { ack = payload?.Deserialize<DeviceControlsCommandAckPayload>(ProtocolJson.Options); }
        catch (JsonException) { return; }

        var check = DeviceControlsProtocolValidator.ValidateCommandAck(ack, replyTo, serializedEnvelopeBytes);
        if (!check.IsValid || ack is null || string.IsNullOrWhiteSpace(replyTo)) return;

        var updated = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !entry.Supported ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }
            var now = _now();
            if (!TryConsumeWindowLocked(entry.InboundRateTimestamps, MaxInboundFramesPerWindow, InboundRateWindow, now)) return;
            if (ack.SequenceNumber <= entry.LastSequence) return;
            entry.LastSequence = ack.SequenceNumber;

            SweepExpiredPendingCommandsLocked(deviceId, entry, now);
            if (!entry.PendingCommands.TryGetValue(replyTo, out var pending)) return;
            if (!string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal)) return;

            entry.PendingCommands.Remove(replyTo);
            var isErr = !string.Equals(ack.Status, DeviceControlAckStatuses.Executed, StringComparison.Ordinal);
            var msg = isErr ? (ack.Detail ?? DescribeAckFailure(ack.Status)) : string.Empty;
            entry.LastCommandFeedback = new DeviceControlCommandFeedback(replyTo, ack.Target, ack.Status, msg, isErr, now);
            updated = true;
        }

        if (updated) RaiseChangedSafely();
    }

    private bool SweepExpiredPendingCommandsLocked(string deviceId, PeerEntry entry, DateTimeOffset now)
    {
        if (entry.PendingCommands.Count == 0) return false;
        List<PendingCommandEntry>? expired = null;
        foreach (var item in entry.PendingCommands.Values)
        {
            if (now >= item.DeadlineUtc)
            {
                expired ??= [];
                expired.Add(item);
            }
        }
        if (expired is null) return false;

        foreach (var item in expired)
        {
            entry.PendingCommands.Remove(item.EnvelopeId);
            entry.LastCommandFeedback = new DeviceControlCommandFeedback(
                item.EnvelopeId,
                item.Target,
                DeviceControlAckStatuses.Failed,
                "Phone control timed out (no response from phone).",
                true,
                now);
        }
        _log?.Invoke($"[DeviceControls] {expired.Count} control command(s) timed out for {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
        return true;
    }

    private static bool TryConsumeWindowLocked(
        Queue<DateTimeOffset> windowQueue,
        int maxCount,
        TimeSpan duration,
        DateTimeOffset now)
    {
        while (windowQueue.Count > 0 && now - windowQueue.Peek() > duration)
        {
            windowQueue.Dequeue();
        }
        if (windowQueue.Count >= maxCount) return false;
        windowQueue.Enqueue(now);
        return true;
    }

    private string? BuildRequestJson(string reason)
    {
        var req = new DeviceControlsRequestPayload(reason);
        var envId = Guid.NewGuid().ToString("N");
        var check = DeviceControlsProtocolValidator.ValidateRequest(req, envId);
        if (!check.IsValid) return null;

        var env = new ProtocolEnvelope(
            V: ProtocolNegotiator.CurrentProtocolVersion,
            Type: MessageTypes.DeviceControlsRequest,
            Id: envId,
            TimestampUtc: _now(),
            Payload: JsonSerializer.SerializeToElement(req, ProtocolJson.Options));
        var packed = ProtocolEnvelopeSerializer.SerializeAndValidate(env, DeviceControlsProtocolBounds.MaxEnvelopeBytes);
        return packed.IsValid ? packed.RawJson : null;
    }

    private DeviceControlsSnapshot BuildSnapshotLocked(string deviceId, PeerEntry entry)
    {
        var enabled = _enabledDevices.Contains(deviceId);
        return new DeviceControlsSnapshot(
            DeviceId: deviceId,
            IsConnected: entry.IsConnected,
            SupportedByPeer: entry.Supported,
            WindowsEnabled: enabled,
            RemoteStatus: entry.RemoteStatus,
            LatestState: enabled ? entry.LatestState : null,
            PendingCommandCount: entry.PendingCommands.Count,
            LastCommandFeedback: entry.LastCommandFeedback);
    }

    private static string DescribeAckFailure(string status) => status switch
    {
        DeviceControlAckStatuses.PermissionDenied => "Permission required on phone for that control.",
        DeviceControlAckStatuses.Unsupported => "This control action is unavailable on the current Android state.",
        DeviceControlAckStatuses.Busy => "Flashlight or device control is busy right now.",
        DeviceControlAckStatuses.Disabled => "Phone controls sharing is off on your phone.",
        DeviceControlAckStatuses.RateLimited => "Phone control requests are rate limited.",
        DeviceControlAckStatuses.InvalidParameter => "Control parameter was rejected by phone.",
        _ => "Phone control request failed."
    };

    private void RaiseChangedSafely()
    {
        try { DeviceControlsChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timeoutSweepTimer?.Dispose();
    }
}
