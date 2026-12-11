using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Host.Telemetry;

public sealed record DeviceTelemetryState(
    string DeviceId,
    bool IsConnected,
    bool SupportedByPeer,
    bool WindowsEnabled,
    bool RemoteSharingDisabled,
    DeviceInfoPayload? LatestTelemetry,
    DateTimeOffset? LastReceivedAtUtc,
    DateTimeOffset? DisconnectedAtUtc,
    bool IsStale,
    DateTimeOffset? LastRefreshRequestedAtUtc);

/// <summary>
/// Ephemeral (RAM-only) telemetry engine managing per-device <c>device.info.v1</c> sessions,
/// monotonic sequence validation, burst rate limiting, opt-out clearing, and revocation cleanup.
/// </summary>
public sealed class DeviceTelemetryEngine
{
    public static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(10);
    public const int MaxInboundFramesPerWindow = 15;
    public static readonly TimeSpan ManualRefreshCooldown = TimeSpan.FromSeconds(3);

    private sealed class PeerEntry
    {
        public string SessionId;
        public bool Supported;
        public long LastSequence;
        public bool IsConnected;
        public bool RemoteSharingDisabled;
        public DeviceInfoPayload? LatestPayload;
        public DateTimeOffset? LastReceivedAtUtc;
        public DateTimeOffset? DisconnectedAtUtc;
        public bool IsStale;
        public DateTimeOffset? LastRefreshRequestedAtUtc;
        public readonly Queue<DateTimeOffset> RateWindowTimestamps = new();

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
    private readonly HashSet<string> _disabledDevices = new(StringComparer.Ordinal);

    public event Action? DeviceTelemetryChanged;

    public DeviceTelemetryEngine(
        Func<string, string, string, bool> sendRawEnvelope,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null)
    {
        _sendRawEnvelope = sendRawEnvelope ?? throw new ArgumentNullException(nameof(sendRawEnvelope));
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
    }

    public IReadOnlyDictionary<string, DeviceTelemetryState> GetSnapshots()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, DeviceTelemetryState>(_peers.Count + _disabledDevices.Count, StringComparer.Ordinal);
            foreach (var (deviceId, entry) in _peers)
            {
                result[deviceId] = BuildStateLocked(deviceId, entry);
            }
            return result;
        }
    }

    public DeviceTelemetryState? GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (_gate)
        {
            return _peers.TryGetValue(deviceId, out var entry)
                ? BuildStateLocked(deviceId, entry)
                : null;
        }
    }

    public bool IsDeviceTelemetryEnabledForDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return true;
        lock (_gate) return !_disabledDevices.Contains(deviceId);
    }

    public void SetDeviceTelemetryEnabledForDevice(string deviceId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        string? refreshSessionId = null;
        string? refreshJson = null;
        var changed = false;

        lock (_gate)
        {
            changed = enabled ? _disabledDevices.Remove(deviceId) : _disabledDevices.Add(deviceId);
            if (_peers.TryGetValue(deviceId, out var entry))
            {
                if (!enabled)
                {
                    if (entry.LatestPayload is not null || entry.LastReceivedAtUtc is not null || entry.IsStale)
                    {
                        changed = true;
                    }
                    entry.LatestPayload = null;
                    entry.LastReceivedAtUtc = null;
                    entry.IsStale = false;
                }
                else if (entry.IsConnected && entry.Supported && !entry.RemoteSharingDisabled)
                {
                    refreshSessionId = entry.SessionId;
                    refreshJson = BuildRequestJson(DeviceInfoRequestReasons.Reconnect);
                }
            }
        }

        if (refreshSessionId is not null && refreshJson is not null)
        {
            _sendRawEnvelope(deviceId, refreshSessionId, refreshJson);
        }

        if (changed)
        {
            RaiseChangedSafely();
        }
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> peerCapabilities, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId)) return;
        var supported = peerCapabilities.Contains(Capabilities.DeviceInfoV1, StringComparer.Ordinal);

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
                entry.RemoteSharingDisabled = false;
                entry.DisconnectedAtUtc = null;
                entry.RateWindowTimestamps.Clear();
                if (entry.LatestPayload is not null)
                {
                    entry.IsStale = true;
                }
            }
            else
            {
                entry.Supported = supported;
                entry.IsConnected = true;
                entry.DisconnectedAtUtc = null;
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
                entry.DisconnectedAtUtc ??= _now();
                if (entry.LatestPayload is not null)
                {
                    entry.IsStale = true;
                }
                changed = true;
            }
        }

        if (changed)
        {
            RaiseChangedSafely();
        }
    }

    public void RevokePeer(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        var changed = false;
        lock (_gate)
        {
            changed |= _disabledDevices.Remove(deviceId);
            changed |= _peers.Remove(deviceId);
        }

        if (changed)
        {
            RaiseChangedSafely();
        }
    }

    public void HandleIncomingControlMessage(
        string deviceId,
        string sessionId,
        string messageType,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId)) return;
        if (serializedEnvelopeBytes > DeviceInfoProtocolBounds.MaxEnvelopeBytes)
        {
            _log?.Invoke($"[Telemetry] Rejected oversized frame from {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
            return;
        }

        switch (messageType)
        {
            case MessageTypes.DeviceInfoSnapshot:
            case MessageTypes.DeviceInfoUpdate:
                HandleTelemetryPayload(deviceId, sessionId, payload, serializedEnvelopeBytes);
                break;
            case MessageTypes.DeviceInfoStatus:
                HandleStatusPayload(deviceId, sessionId, payload, serializedEnvelopeBytes);
                break;
        }
    }

    public (bool Sent, string? Message) RequestRefresh(
        string deviceId,
        string reason = DeviceInfoRequestReasons.ManualRefresh)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return (false, "No device selected.");

        string? sessionId = null;
        string? rawJson = null;

        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) || !entry.IsConnected)
            {
                return (false, "Connect to your paired device to refresh status.");
            }
            if (!entry.Supported)
            {
                return (false, "Connected phone does not support device.info.v1.");
            }
            if (_disabledDevices.Contains(deviceId))
            {
                return (false, "Device status display is turned off in Windows settings.");
            }
            if (entry.RemoteSharingDisabled)
            {
                return (false, "Battery & device status sharing is turned off on this phone.");
            }

            var now = _now();
            if (entry.LastRefreshRequestedAtUtc is { } prev &&
                now - prev >= TimeSpan.Zero &&
                now - prev < ManualRefreshCooldown)
            {
                return (false, "Refresh requested recently. Wait a moment before trying again.");
            }

            rawJson = BuildRequestJson(reason);
            if (rawJson is null)
            {
                return (false, "Could not build telemetry refresh request.");
            }

            entry.LastRefreshRequestedAtUtc = now;
            sessionId = entry.SessionId;
        }

        var sent = _sendRawEnvelope(deviceId, sessionId, rawJson);
        if (!sent)
        {
            lock (_gate)
            {
                if (_peers.TryGetValue(deviceId, out var entry) && entry.SessionId == sessionId)
                {
                    entry.LastRefreshRequestedAtUtc = null;
                }
            }
            return (false, "Could not send refresh request to phone.");
        }

        RaiseChangedSafely();
        return (true, "Requested latest battery and device status.");
    }

    private void HandleTelemetryPayload(
        string deviceId,
        string sessionId,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        DeviceInfoPayload? info;
        try
        {
            info = payload?.Deserialize<DeviceInfoPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            _log?.Invoke($"[Telemetry] Ignored malformed payload from {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
            return;
        }

        var validation = DeviceInfoProtocolValidator.ValidateDeviceInfo(info, serializedEnvelopeBytes);
        if (!validation.IsValid || info is null)
        {
            _log?.Invoke($"[Telemetry] Rejected invalid device.info frame: {ProtocolValidator.SanitizeForLog(validation.ErrorMessage, 128)}");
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
            if (!TryConsumeRateLimitLocked(entry, now))
            {
                _log?.Invoke($"[Telemetry] Rate limit exceeded for {ProtocolValidator.SanitizeForLog(deviceId, 32)}; dropped burst frame.");
                return;
            }

            if (info.SequenceNumber <= entry.LastSequence)
            {
                return;
            }

            entry.LastSequence = info.SequenceNumber;
            if (_disabledDevices.Contains(deviceId))
            {
                entry.LatestPayload = null;
                entry.LastReceivedAtUtc = null;
                entry.IsStale = false;
                return;
            }

            entry.RemoteSharingDisabled = false;
            entry.LatestPayload = info;
            entry.LastReceivedAtUtc = now;
            entry.IsStale = false;
            updated = true;
        }

        if (updated)
        {
            RaiseChangedSafely();
        }
    }

    private void HandleStatusPayload(
        string deviceId,
        string sessionId,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        DeviceInfoStatusPayload? status;
        try
        {
            status = payload?.Deserialize<DeviceInfoStatusPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            return;
        }

        var validation = DeviceInfoProtocolValidator.ValidateStatus(status, serializedEnvelopeBytes);
        if (!validation.IsValid || status is null)
        {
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
            if (!TryConsumeRateLimitLocked(entry, now))
            {
                return;
            }

            if (status.SequenceNumber <= entry.LastSequence)
            {
                return;
            }

            entry.LastSequence = status.SequenceNumber;
            if (string.Equals(status.Status, DeviceInfoStatuses.Disabled, StringComparison.Ordinal))
            {
                entry.RemoteSharingDisabled = true;
                entry.LatestPayload = null;
                entry.LastReceivedAtUtc = null;
                entry.IsStale = false;
            }
            else
            {
                entry.RemoteSharingDisabled = false;
            }
            updated = true;
        }

        if (updated)
        {
            RaiseChangedSafely();
        }
    }

    private static bool TryConsumeRateLimitLocked(PeerEntry entry, DateTimeOffset now)
    {
        while (entry.RateWindowTimestamps.Count > 0 && now - entry.RateWindowTimestamps.Peek() > RateWindow)
        {
            entry.RateWindowTimestamps.Dequeue();
        }
        if (entry.RateWindowTimestamps.Count >= MaxInboundFramesPerWindow)
        {
            return false;
        }
        entry.RateWindowTimestamps.Enqueue(now);
        return true;
    }

    private string? BuildRequestJson(string reason)
    {
        var req = new DeviceInfoRequestPayload(reason);
        var envId = Guid.NewGuid().ToString("N");
        var check = DeviceInfoProtocolValidator.ValidateRequest(req, envId);
        if (!check.IsValid) return null;

        var env = new ProtocolEnvelope(
            V: ProtocolNegotiator.CurrentProtocolVersion,
            Type: MessageTypes.DeviceInfoRequest,
            Id: envId,
            TimestampUtc: _now(),
            Payload: JsonSerializer.SerializeToElement(req, ProtocolJson.Options));

        var packed = ProtocolEnvelopeSerializer.SerializeAndValidate(env);
        return packed.IsValid ? packed.RawJson : null;
    }

    private DeviceTelemetryState BuildStateLocked(string deviceId, PeerEntry entry) =>
        new(
            DeviceId: deviceId,
            IsConnected: entry.IsConnected,
            SupportedByPeer: entry.Supported,
            WindowsEnabled: !_disabledDevices.Contains(deviceId),
            RemoteSharingDisabled: entry.RemoteSharingDisabled,
            LatestTelemetry: _disabledDevices.Contains(deviceId) ? null : entry.LatestPayload,
            LastReceivedAtUtc: _disabledDevices.Contains(deviceId) ? null : entry.LastReceivedAtUtc,
            DisconnectedAtUtc: entry.DisconnectedAtUtc,
            IsStale: entry.IsStale,
            LastRefreshRequestedAtUtc: entry.LastRefreshRequestedAtUtc);

    private void RaiseChangedSafely()
    {
        try
        {
            DeviceTelemetryChanged?.Invoke();
        }
        catch
        {
            // Keep runtime event handlers isolated from listener exceptions.
        }
    }
}
