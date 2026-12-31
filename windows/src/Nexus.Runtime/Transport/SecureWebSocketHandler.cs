using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Host.Pairing;
using Nexus.Host.Storage;
using Nexus.Runtime;

namespace Nexus.Host.Transport;

/// <summary>
/// Handles encrypted WebSocket (/ws) connections using Nexus.Core protocol models,
/// session-bound challenge-response authentication, QR pairing, per-IP auth rate limiting,
/// and atomic revocation termination.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SecureWebSocketHandler
{
    public const int MaxConnections = 16;
    public const int MaxIncomingMessageBytes = 16 * 1024; // 16 KB
    public const int OutgoingQueueCapacity = 64;
    public const int MaxAuthFailuresBeforeCooldown = 5;
    public const int MaxTrackedAuthIps = 1024;
    public static readonly TimeSpan AuthCooldownDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AuthClockSkewTolerance = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan AuthChallengeTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KeepAlivePingInterval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(90);

    private readonly string _hostDeviceId;
    private readonly string _hostName;
    private readonly string _tlsCertSha256;
    private readonly TrustedDeviceStore _deviceStore;
    private readonly PairingManager _pairingManager;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, SessionClient> _activeSessions = new();
    private readonly ConcurrentDictionary<string, AuthIpFailureState> _authIpFailures = new();
    private readonly object _authRevokeLock = new();
    private int _activeConnections;

    public SecureWebSocketHandler(
        string hostDeviceId,
        string hostName,
        string tlsCertSha256,
        TrustedDeviceStore deviceStore,
        PairingManager pairingManager,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null)
    {
        _hostDeviceId = hostDeviceId;
        _hostName = hostName;
        _tlsCertSha256 = tlsCertSha256.Trim().ToUpperInvariant();
        _deviceStore = deviceStore;
        _pairingManager = pairingManager;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
    }

    public event Action? SessionsChanged;
    public event Action<string, string>? SessionAuthenticated;
    public event Action<string, string, string>? ChatMessageReceived;
    public event Action<string, long>? PongReceived;
    public event Action<string, string, JsonElement?>? FileTransferMessageReceived;
    public event Action<string, string, string, JsonElement?>? ClipboardMessageReceived;
    public event Action<string, string, string, string?, string?, JsonElement?, int>? NotificationMessageReceived;
    public event Action<string, string, string, JsonElement?, int>? DeviceTelemetryMessageReceived;
    public event Action<string, string, string, string?, string?, JsonElement?, int>? MediaMessageReceived;
    public event Action<string, string, string, string?, string?, JsonElement?, int>? DeviceControlsMessageReceived;
    public event Action<string, string, string, string?, string?, JsonElement?, int>? FindPhoneMessageReceived;
    public event Action<string, string, string, string?, string?, JsonElement?, int>? CallsMessageReceived;
    public event Action<string, string, string, string?, string?, JsonElement?, int>? PcRemoteMessageReceived;
    public event Action<string, string, string, JsonElement>? CrossControlMessageReceived;
    public event Action<string>? CrossControlDisconnected;
    public event Action<string, string, string, JsonElement?>? ScreenMirrorMessageReceived;
    public event Action<string, string, string, JsonElement?>? PcDisplayMessageReceived;
    public event Action<string, string, string, JsonElement?>? WebcamMessageReceived;
    public event Action<string, string, JsonElement?>? AudioBridgeMessageReceived;
    public event Action<string, string, string, JsonElement?>? PhoneStorageMessageReceived;
    public event Action<string, string, string, JsonElement?>? PhoneGalleryMessageReceived;
    public event Action<string, string, string, JsonElement?>? PcStorageMessageReceived;
    public event Action<string>? DeviceRevoked;

    public int ActiveConnectionCount => Volatile.Read(ref _activeConnections);

    public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions()
    {
        lock (_authRevokeLock)
        {
            return _activeSessions.Values
                .Where(c => c.State == ConnectionState.PairedReady && c.AuthenticatedDeviceId is not null)
                .Select(c => new AuthenticatedSessionInfo(
                    c.SessionId,
                    c.AuthenticatedDeviceId!,
                    c.AuthenticatedDeviceName ?? c.AuthenticatedDeviceId!,
                    c.AuthenticatedDeviceKind ?? "unknown",
                    c.AuthenticatedAtUtc,
                    c.PeerCapabilities))
                .ToList();
        }
    }

    public SendMessageOutcome SendChatMessageToDevice(string deviceId, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProtocolValidator.MaxChatTextLength)
        {
            return new SendMessageOutcome(false, ProtocolErrorCodes.InvalidEnvelope, $"Chat text must be 1..{ProtocolValidator.MaxChatTextLength} characters.");
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null)
            {
                return new SendMessageOutcome(false, ProtocolErrorCodes.Unauthorized, "Device is not paired.");
            }
            if (record.RevokedAtUtc is not null)
            {
                return new SendMessageOutcome(false, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
            }

            // Pick a single active authenticated session (newest) to avoid duplicate sends.
            target = _activeSessions.Values
                .Where(c => c.State == ConnectionState.PairedReady && string.Equals(c.AuthenticatedDeviceId, deviceId, StringComparison.Ordinal))
                .OrderByDescending(c => c.AuthenticatedAtUtc)
                .FirstOrDefault();
        }

        if (target is null)
        {
            return new SendMessageOutcome(false, ProtocolErrorCodes.Unauthorized, "Device is not currently connected.");
        }

        var payload = new ChatMessagePayload(_hostName, text);
        var env = new ProtocolEnvelope(
            V: 1,
            Type: MessageTypes.ChatMessage,
            Id: Guid.NewGuid().ToString("N"),
            TimestampUtc: _utcNow(),
            Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));

        if (!target.TryEnqueue(JsonSerializer.Serialize(env, ProtocolJson.Options)))
        {
            return new SendMessageOutcome(false, ProtocolErrorCodes.RateLimited, "Outgoing session queue is saturated.");
        }

        return new SendMessageOutcome(true);
    }

    public bool IsDeviceConnectedAndTrusted(string deviceId)
    {
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null) return false;
            return _activeSessions.Values.Any(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId);
        }
    }

    public bool WithCurrentClipboardSession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId && !session.ClipboardClosing && operation();
        }
    }

    public bool WithCurrentNotificationSession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId && !session.NotificationsClosing && operation();
        }
    }

    private SessionClient? FindNewestMatchingSessionLocked(Func<SessionClient, bool> predicate) =>
        _activeSessions.Values
            .Where(predicate)
            .OrderByDescending(s => s.AuthenticatedAtUtc)
            .ThenBy(s => s.SessionId, StringComparer.Ordinal)
            .FirstOrDefault();

    public bool SendRawEnvelopeToDevice(string deviceId, string rawJson, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(rawJson) ||
            Encoding.UTF8.GetByteCount(rawJson) > NotificationProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null)
            {
                return false;
            }
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                !s.NotificationsClosing &&
                (sessionId == null || s.SessionId == sessionId));
        }

        return target is not null && target.TryEnqueue(rawJson);
    }

    public bool WithCurrentFindPhoneSession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId &&
                   !session.FindPhoneClosing &&
                   session.PeerCapabilities.Contains(Capabilities.DeviceFindV1, StringComparer.Ordinal) &&
                   operation();
        }
    }

    public bool SendFindPhoneEnvelopeToDevice(string deviceId, string rawJson, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(rawJson) ||
            Encoding.UTF8.GetByteCount(rawJson) > FindPhoneProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null) return false;
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                !s.FindPhoneClosing &&
                s.PeerCapabilities.Contains(Capabilities.DeviceFindV1, StringComparer.Ordinal) &&
                (sessionId == null || s.SessionId == sessionId));
        }

        return target is not null && target.TryEnqueue(rawJson);
    }

    public bool WithCurrentCallsSession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId &&
                   !session.CallsClosing &&
                   session.PeerCapabilities.Contains(Capabilities.CallsV1, StringComparer.Ordinal) &&
                   operation();
        }
    }

    public bool SendCallsEnvelopeToDevice(string deviceId, string rawJson, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(rawJson) ||
            Encoding.UTF8.GetByteCount(rawJson) > CallsProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null) return false;
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                !s.CallsClosing &&
                s.PeerCapabilities.Contains(Capabilities.CallsV1, StringComparer.Ordinal) &&
                (sessionId == null || s.SessionId == sessionId));
        }

        return target is not null && target.TryEnqueue(rawJson);
    }

    public bool WithCurrentPcRemoteSession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId &&
                   !session.PcRemoteClosing &&
                   session.PeerCapabilities.Contains(Capabilities.PcRemoteV1, StringComparer.Ordinal) &&
                   operation();
        }
    }

    public bool SendPcRemoteEnvelopeToDevice(string deviceId, string rawJson, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(rawJson) ||
            Encoding.UTF8.GetByteCount(rawJson) > PcRemoteProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null) return false;
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                !s.PcRemoteClosing &&
                s.PeerCapabilities.Contains(Capabilities.PcRemoteV1, StringComparer.Ordinal) &&
                (sessionId == null || s.SessionId == sessionId));
        }

        return target is not null && target.TryEnqueue(rawJson);
    }

    private readonly ConcurrentDictionary<string, CrossControlDiagnosticsSnapshot> _crossControlDiagnostics = new(StringComparer.Ordinal);
    private long _lastCrossControlLogTick;

    public CrossControlDiagnosticsSnapshot GetCrossControlDiagnostics(string deviceId) =>
        _crossControlDiagnostics.TryGetValue(deviceId, out var snap) ? snap : new CrossControlDiagnosticsSnapshot();

    private void UpdateCrossControlDiag(string deviceId, Func<CrossControlDiagnosticsSnapshot, CrossControlDiagnosticsSnapshot> update) =>
        _crossControlDiagnostics.AddOrUpdate(deviceId, _ => update(new CrossControlDiagnosticsSnapshot()), (_, cur) => update(cur));

    private void LogCrossControlRateLimited(string message)
    {
        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastCrossControlLogTick);
        if (now - prev >= 1000 && Interlocked.CompareExchange(ref _lastCrossControlLogTick, now, prev) == prev)
        {
            _log?.Invoke($"[CrossControl] {message}");
        }
    }

    public bool SendCrossControlEnvelope(string deviceId, string sessionId, string type, JsonElement payload)
    {
        UpdateCrossControlDiag(deviceId, s => s with { GeneratedCount = s.GeneratedCount + 1 });
        var envelope = new ProtocolEnvelope(
            V: 1,
            Type: type,
            Id: Guid.NewGuid().ToString("D"),
            TimestampUtc: DateTimeOffset.UtcNow,
            Payload: payload);
        var raw = System.Text.Json.JsonSerializer.Serialize(envelope, ProtocolJson.Options);
        if (Encoding.UTF8.GetByteCount(raw) > CrossControlProtocol.MaxEnvelopeBytes)
        {
            UpdateCrossControlDiag(deviceId, s => s with { TransportFailures = s.TransportFailures + 1, LastTransportError = "envelope_too_large" });
            return false;
        }
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null)
            {
                UpdateCrossControlDiag(deviceId, s => s with { TransportFailures = s.TransportFailures + 1, LastTransportError = "device_not_trusted" });
                return false;
            }
            var target = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (target is null)
            {
                UpdateCrossControlDiag(deviceId, s => s with { TransportFailures = s.TransportFailures + 1, LastTransportError = "no_active_session" });
                return false;
            }
            if (target.SessionId != sessionId)
            {
                UpdateCrossControlDiag(deviceId, s => s with { TransportFailures = s.TransportFailures + 1, LastTransportError = "session_mismatch" });
                return false;
            }
            if (target.CrossControlClosing)
            {
                UpdateCrossControlDiag(deviceId, s => s with { TransportFailures = s.TransportFailures + 1, LastTransportError = "session_closing" });
                return false;
            }
            if (!target.PeerCapabilities.Contains(CrossControlProtocol.Capability, StringComparer.Ordinal))
            {
                UpdateCrossControlDiag(deviceId, s => s with { TransportFailures = s.TransportFailures + 1, LastTransportError = "peer_missing_capability" });
                return false;
            }
            var enqueued = target.TryEnqueue(raw);
            if (enqueued)
            {
                UpdateCrossControlDiag(deviceId, s => s with { SentCount = s.SentCount + 1, LastTransportError = "none" });
                LogCrossControlRateLimited($"Sent {type} to {deviceId}");
            }
            else
            {
                UpdateCrossControlDiag(deviceId, s => s with { TransportFailures = s.TransportFailures + 1, LastTransportError = "send_queue_full_or_closed" });
                LogCrossControlRateLimited($"Send failed ({type}) to {deviceId}: queue full/closed");
            }
            return enqueued;
        }
    }

    public bool WithCurrentTelemetrySession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId &&
                   !session.TelemetryClosing &&
                   session.PeerCapabilities.Contains(Capabilities.DeviceInfoV1, StringComparer.Ordinal) &&
                   operation();
        }
    }

    public bool SendTelemetryEnvelopeToDevice(string deviceId, string rawJson, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(rawJson) ||
            Encoding.UTF8.GetByteCount(rawJson) > DeviceInfoProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null)
            {
                return false;
            }
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                !s.TelemetryClosing &&
                s.PeerCapabilities.Contains(Capabilities.DeviceInfoV1, StringComparer.Ordinal) &&
                (sessionId == null || s.SessionId == sessionId));
        }

        return target is not null && target.TryEnqueue(rawJson);
    }

    public bool WithCurrentMediaSession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId &&
                   !session.MediaClosing &&
                   session.PeerCapabilities.Contains(Capabilities.MediaControlsV1, StringComparer.Ordinal) &&
                   operation();
        }
    }

    public bool SendMediaEnvelopeToDevice(string deviceId, string rawJson, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(rawJson) ||
            Encoding.UTF8.GetByteCount(rawJson) > MediaControlsProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null)
            {
                return false;
            }
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                !s.MediaClosing &&
                s.PeerCapabilities.Contains(Capabilities.MediaControlsV1, StringComparer.Ordinal) &&
                (sessionId == null || s.SessionId == sessionId));
        }

        return target is not null && target.TryEnqueue(rawJson);
    }

    public bool WithCurrentDeviceControlsSession(string deviceId, string sessionId, Func<bool> operation)
    {
        lock (_authRevokeLock)
        {
            var trusted = _deviceStore.GetDevice(deviceId);
            if (trusted is null || trusted.RevokedAtUtc is not null) return false;
            var session = _activeSessions.Values
                .Where(s => s.State == ConnectionState.PairedReady && s.AuthenticatedDeviceId == deviceId)
                .OrderByDescending(s => s.AuthenticatedAtUtc)
                .ThenBy(s => s.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return session?.SessionId == sessionId &&
                   !session.DeviceControlsClosing &&
                   session.PeerCapabilities.Contains(Capabilities.DeviceControlsV1, StringComparer.Ordinal) &&
                   operation();
        }
    }

    public bool SendDeviceControlsEnvelopeToDevice(string deviceId, string rawJson, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(rawJson) ||
            Encoding.UTF8.GetByteCount(rawJson) > DeviceControlsProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }

        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null)
            {
                return false;
            }
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                !s.DeviceControlsClosing &&
                s.PeerCapabilities.Contains(Capabilities.DeviceControlsV1, StringComparer.Ordinal) &&
                (sessionId == null || s.SessionId == sessionId));
        }

        return target is not null && target.TryEnqueue(rawJson);
    }

    public bool SendControlMessageToDevice(string deviceId, string messageType, object payload, string? sessionId = null)
    {
        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null)
            {
                return false;
            }
            target = FindNewestMatchingSessionLocked(s =>
                s.State == ConnectionState.PairedReady &&
                s.AuthenticatedDeviceId == deviceId &&
                (sessionId == null || s.SessionId == sessionId));
        }
        if (target is null) return false;

        var env = new ProtocolEnvelope(
            V: 1,
            Type: messageType,
            Id: Guid.NewGuid().ToString("N"),
            TimestampUtc: _utcNow(),
            Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));

        var raw = JsonSerializer.Serialize(env, ProtocolJson.Options);
        if (Encoding.UTF8.GetByteCount(raw) > NotificationProtocolBounds.MaxEnvelopeBytes)
        {
            return false;
        }
        return target.TryEnqueue(raw);
    }

    public bool SendPingToDevice(string deviceId)
    {
        SessionClient? target;
        lock (_authRevokeLock)
        {
            var record = _deviceStore.GetDevice(deviceId);
            if (record is null || record.RevokedAtUtc is not null)
            {
                return false;
            }

            target = _activeSessions.Values
                .Where(c => c.State == ConnectionState.PairedReady && string.Equals(c.AuthenticatedDeviceId, deviceId, StringComparison.Ordinal))
                .OrderByDescending(c => c.AuthenticatedAtUtc)
                .FirstOrDefault();
        }

        if (target is null)
        {
            return false;
        }

        var pingId = Guid.NewGuid().ToString("N");
        target.RecordPendingPing(pingId, Stopwatch.GetTimestamp());
        var env = new ProtocolEnvelope(
            V: 1,
            Type: MessageTypes.Ping,
            Id: pingId,
            TimestampUtc: _utcNow());

        if (!target.TryEnqueue(JsonSerializer.Serialize(env, ProtocolJson.Options)))
        {
            target.RemovePendingPing(pingId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Atomically revokes a device in SQLite, blocks any concurrent authorization,
    /// enqueues a best-effort device_revoked frame, and terminates all active sessions.
    /// </summary>
    public bool RevokeDeviceAndDisconnect(string deviceId)
    {
        bool revoked;
        var targets = new List<SessionClient>();

        lock (_authRevokeLock)
        {
            revoked = _deviceStore.RevokeDevice(deviceId, _utcNow());
            foreach (var kvp in _activeSessions)
            {
                if (string.Equals(kvp.Value.AuthenticatedDeviceId, deviceId, StringComparison.Ordinal))
                {
                    kvp.Value.State = ConnectionState.Revoked;
                    targets.Add(kvp.Value);
                }
            }
        }

        foreach (var client in targets)
        {
            client.EnqueueError(null, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
            client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
        }

        if (targets.Count > 0 || revoked)
        {
            RaiseEventSafely(SessionsChanged);
        }
        if (revoked)
        {
            try { DeviceRevoked?.Invoke(deviceId); } catch { }
        }

        return revoked;
    }

    /// <summary>
    /// Sends an authenticated explicit disconnect notice to all active PairedReady sessions
    /// for <paramref name="deviceId"/>, awaits bounded acknowledgement, and closes the sessions.
    /// </summary>
    public async Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(
        string deviceId,
        TimeSpan? ackTimeout = null,
        CancellationToken ct = default)
    {
        List<SessionClient> targets;
        lock (_authRevokeLock)
        {
            targets = _activeSessions.Values
                .Where(c => c.State == ConnectionState.PairedReady &&
                            !c.NotificationsClosing &&
                            string.Equals(c.AuthenticatedDeviceId, deviceId, StringComparison.Ordinal))
                .ToList();
            foreach (var client in targets)
            {
                client.ClipboardClosing = true;
                client.NotificationsClosing = true;
                client.TelemetryClosing = true;
                client.MediaClosing = true;
                client.DeviceControlsClosing = true;
                client.FindPhoneClosing = true;
                client.CallsClosing = true;
                client.PcRemoteClosing = true;
                client.CrossControlClosing = true;
            }
        }
        try { CrossControlDisconnected?.Invoke(deviceId); } catch { }

        if (targets.Count == 0)
        {
            return new DisconnectDeviceOutcome(
                Disconnected: false,
                RemoteAcknowledged: false,
                Message: "Device is not currently connected.");
        }

        var timeout = ackTimeout ?? TimeSpan.FromSeconds(2);
        var allAcknowledged = true;

        foreach (var client in targets)
        {
            var disconnectId = Guid.NewGuid().ToString("N");
            var tcs = client.RegisterPendingDisconnectAck(disconnectId);
            var env = new ProtocolEnvelope(
                V: 1,
                Type: MessageTypes.SessionDisconnect,
                Id: disconnectId,
                TimestampUtc: _utcNow(),
                Payload: JsonSerializer.SerializeToElement(
                    new SessionDisconnectPayload("user_requested", SuppressAutoReconnect: true),
                    ProtocolJson.Options));

            var enqueued = client.TryEnqueue(JsonSerializer.Serialize(env, ProtocolJson.Options));
            if (!enqueued)
            {
                client.RemovePendingDisconnectAck(disconnectId);
                allAcknowledged = false;
                client.RequestCancelAfter(TimeSpan.Zero);
                continue;
            }

            try
            {
                var delayTask = Task.Delay(timeout, ct);
                var completed = await Task.WhenAny(tcs.Task, delayTask);
                if (completed != tcs.Task || !tcs.Task.IsCompletedSuccessfully)
                {
                    allAcknowledged = false;
                }
            }
            catch (OperationCanceledException)
            {
                allAcknowledged = false;
            }
            finally
            {
                client.RemovePendingDisconnectAck(disconnectId);
                lock (_authRevokeLock)
                {
                    if (client.State == ConnectionState.PairedReady)
                    {
                        client.State = ConnectionState.Disconnected;
                    }
                }
                client.RequestCancelAfter(TimeSpan.Zero);
            }
        }

        RaiseEventSafely(SessionsChanged);

        var msg = allAcknowledged
            ? "Device disconnected and confirmed."
            : "Disconnected locally, but the remote device did not acknowledge receipt.";

        return new DisconnectDeviceOutcome(
            Disconnected: true,
            RemoteAcknowledged: allAcknowledged,
            Message: msg);
    }

    /// <summary>
    /// Best-effort authenticated notification to connected clients that the host is stopping
    /// intentionally (e.g. Stop Host), so peers can suspend active retries without treating it
    /// as permanent manual disconnection or revocation.
    /// </summary>
    public async Task NotifyHostStoppingAsync(TimeSpan? flushDelay = null)
    {
        List<SessionClient> targets;
        lock (_authRevokeLock)
        {
            targets = _activeSessions.Values
                .Where(c => c.State == ConnectionState.PairedReady && c.AuthenticatedDeviceId is not null)
                .ToList();
        }

        if (targets.Count == 0)
        {
            return;
        }

        var env = new ProtocolEnvelope(
            V: 1,
            Type: MessageTypes.HostStopping,
            Id: Guid.NewGuid().ToString("N"),
            TimestampUtc: _utcNow(),
            Payload: JsonSerializer.SerializeToElement(
                new HostStoppingPayload("host_stopped"),
                ProtocolJson.Options));
        var json = JsonSerializer.Serialize(env, ProtocolJson.Options);

        var anyQueued = false;
        foreach (var client in targets)
        {
            try
            {
                if (client.TryEnqueue(json))
                {
                    anyQueued = true;
                }
            }
            catch
            {
                // Best-effort only; never block host shutdown if a peer is unreachable.
            }
        }

        if (anyQueued)
        {
            try
            {
                await Task.Delay(flushDelay ?? TimeSpan.FromMilliseconds(150));
            }
            catch
            {
                // Ignore delay errors during shutdown.
            }
        }
    }

    public async Task HandleAsync(HttpContext context, CancellationToken appStoppingToken)
    {
        if (!context.Request.IsHttps)
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            await context.Response.WriteAsJsonAsync(new { error = "HTTPS/WSS required." }, appStoppingToken);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket upgrade required." }, appStoppingToken);
            return;
        }

        var count = Interlocked.Increment(ref _activeConnections);
        if (count > MaxConnections)
        {
            Interlocked.Decrement(ref _activeConnections);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket connection limit reached." }, appStoppingToken);
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            appStoppingToken);

        WebSocket? socket = null;
        SessionClient? client = null;
        var remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync();
            var sessionId = Guid.NewGuid().ToString("N");
            client = new SessionClient(sessionId, socket, linkedCts)
            {
                LastMessageReceivedUtc = _utcNow()
            };
            _activeSessions[sessionId] = client;
            _log?.Invoke($"[WS] Connected id={ShortId(sessionId)} remote={remoteIp}.");

            var ct = linkedCts.Token;
            var sendLoopTask = client.RunSendLoopAsync(ct);

            var negotiated = await NegotiateHelloAsync(client, ct);
            if (negotiated)
            {
                IssueAuthChallenge(client);
                await RunPostHelloLoopAsync(client, context.Connection.RemoteIpAddress, ct);
            }

            client.CompleteOutgoing();
            try
            {
                await sendLoopTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
            catch (Exception sendEx)
            {
                _log?.Invoke($"[WS] SendLoop wait error id={ShortId(sessionId)} state={socket.State} ex={sendEx.GetType().Name} lastMsg={FormatLastMsg(client)}.");
                // Half-open or stalled TCP writes must not delay dead-session cleanup for minutes.
                try { linkedCts.Cancel(); } catch { }
                try { await sendLoopTask.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            _log?.Invoke($"[WS] Canceled id={ShortId(client?.SessionId)} state={socket?.State} aborted={context.RequestAborted.IsCancellationRequested} stopping={appStoppingToken.IsCancellationRequested} lastMsg={FormatLastMsg(client)}.");
            // Expected on disconnect, timeout, revocation, or shutdown.
        }
        catch (WebSocketException wsEx)
        {
            _log?.Invoke($"[WS] WebSocketException id={ShortId(client?.SessionId)} errCode={wsEx.WebSocketErrorCode} state={socket?.State} msg={wsEx.Message} lastMsg={FormatLastMsg(client)}.");
            // Expected on abrupt client disconnect.
        }
        finally
        {
            if (client is not null)
            {
                var wasAuthenticated = client.AuthenticatedDeviceId is not null;
                lock (_authRevokeLock)
                {
                    client.MarkDisposing();
                    _activeSessions.TryRemove(client.SessionId, out _);
                }
                _pairingManager.AbortForConnection(client.SessionId);
                client.CompleteOutgoing();
                if (wasAuthenticated)
                {
                    if (client.AuthenticatedDeviceId is not null)
                    {
                        CrossControlDisconnected?.Invoke(client.AuthenticatedDeviceId);
                    }
                    RaiseEventSafely(SessionsChanged);
                }
            }

            if (socket is not null)
            {
                var closeStatusText = socket.CloseStatus?.ToString() ?? "none";
                var closeCodeText = socket.CloseStatus.HasValue ? ((int)socket.CloseStatus.Value).ToString() : "none";
                var closeDescText = string.IsNullOrEmpty(socket.CloseStatusDescription) ? "" : socket.CloseStatusDescription;
                _log?.Invoke($"[WS] Closed id={ShortId(client?.SessionId)} state={socket.State} code={closeCodeText}({closeStatusText}) desc='{closeDescText}' lastMsg={FormatLastMsg(client)}.");
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        var status = client?.State == ConnectionState.Revoked
                            ? WebSocketCloseStatus.PolicyViolation
                            : WebSocketCloseStatus.NormalClosure;
                        await socket.CloseAsync(status, "Closing", closeCts.Token);
                    }
                    catch
                    {
                        // Ignore close errors.
                    }
                }
                socket.Dispose();
            }

            Interlocked.Decrement(ref _activeConnections);
        }
    }

    private async Task<bool> NegotiateHelloAsync(SessionClient client, CancellationToken ct)
    {
        var receiveTask = ReceiveCompleteTextMessageAsync(client.Socket, ct);
        var timeoutTask = Task.Delay(HelloTimeout, ct);
        if (await Task.WhenAny(receiveTask, timeoutTask) == timeoutTask)
        {
            _log?.Invoke($"[WS] Hello timeout id={ShortId(client.SessionId)} state={client.Socket.State} lastMsg={FormatLastMsg(client)}.");
            await CloseSafelyAsync(client.Socket, WebSocketCloseStatus.PolicyViolation, "Hello negotiation timeout.", ct);
            _ = receiveTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }

        var outcome = await receiveTask;
        if (outcome.Status != ReceiveStatus.Text || outcome.Text is null)
        {
            _log?.Invoke($"[WS] Receive ended (hello) id={ShortId(client.SessionId)} status={outcome.Status} code={(client.Socket.CloseStatus.HasValue ? ((int)client.Socket.CloseStatus.Value).ToString() : "none")} desc='{client.Socket.CloseStatusDescription}' lastMsg={FormatLastMsg(client)}.");
            await CloseForBadReceiveAsync(client.Socket, outcome, ct);
            return false;
        }
        client.LastMessageReceivedUtc = _utcNow();

        ProtocolEnvelope? env;
        try
        {
            env = JsonSerializer.Deserialize<ProtocolEnvelope>(outcome.Text, ProtocolJson.Options);
        }
        catch (JsonException)
        {
            await SendErrorAndCloseAsync(client, null, ProtocolErrorCodes.InvalidEnvelope, "Malformed JSON.", WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        var envValidation = ProtocolValidator.ValidateEnvelope(env);
        if (!envValidation.IsValid)
        {
            await SendErrorAndCloseAsync(client, env?.Id, envValidation.ErrorCode!, envValidation.ErrorMessage!, WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        if (!string.Equals(env!.Type, MessageTypes.Hello, StringComparison.Ordinal))
        {
            await SendErrorAndCloseAsync(
                client,
                env.Id,
                ProtocolErrorCodes.Forbidden,
                $"Expected '{MessageTypes.Hello}' in state '{client.State}'.",
                WebSocketCloseStatus.PolicyViolation,
                ct);
            return false;
        }

        HelloPayload? hello;
        try
        {
            hello = env.Payload?.Deserialize<HelloPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            await SendErrorAndCloseAsync(client, env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid hello payload.", WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        var helloValidation = ProtocolValidator.ValidateHello(hello);
        if (!helloValidation.IsValid)
        {
            await SendErrorAndCloseAsync(client, env.Id, helloValidation.ErrorCode!, helloValidation.ErrorMessage!, WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        var negotiation = ProtocolNegotiator.Negotiate(
            new VersionRange(ProtocolNegotiator.CurrentProtocolVersion, ProtocolNegotiator.CurrentMinProtocolVersion),
            new VersionRange(hello!.ProtocolVersion, hello.MinProtocolVersion));

        if (!negotiation.IsCompatible)
        {
            await SendErrorAndCloseAsync(client, env.Id, negotiation.ErrorCode!, negotiation.ErrorMessage!, WebSocketCloseStatus.PolicyViolation, ct);
            return false;
        }

        client.ExpectedHelloDeviceId = hello.DeviceId;
        client.PeerCapabilities = hello.Capabilities.ToList();
        client.State = ConnectionState.Authenticating;

        var welcome = new WelcomePayload(
            SelectedVersion: negotiation.SelectedVersion!.Value,
            ProtocolVersion: ProtocolNegotiator.CurrentProtocolVersion,
            MinProtocolVersion: ProtocolNegotiator.CurrentMinProtocolVersion,
            DeviceId: _hostDeviceId,
            DeviceName: _hostName,
            DeviceKind: "windows",
            OsVersion: Environment.OSVersion.VersionString,
            Capabilities:
            [
                "heartbeat.v1",
                "pair.v1",
                "auth.v1",
                "chat.v1",
                Capabilities.FileTransferV1,
                Capabilities.FileTransferV2,
                Capabilities.ClipboardSyncV1,
                Capabilities.ClipboardMediaV1,
                Capabilities.ClipboardV1,
                Capabilities.NotificationsV1,
                Capabilities.DeviceInfoV1,
                Capabilities.MediaControlsV1,
                Capabilities.DeviceControlsV1,
                Capabilities.DeviceFindV1,
                Capabilities.PcRemoteV1,
                Capabilities.ScreenMirrorV1,
                Capabilities.PcDisplayV1,
                Capabilities.CallsV1,
                Capabilities.PhoneStorageV1,
                Capabilities.PhoneGalleryV1,
                Capabilities.PcStorageV1,
                CrossControlProtocol.Capability
            ]);

        client.EnqueueReply(MessageTypes.Welcome, env.Id, welcome);
        return true;
    }

    private void IssueAuthChallenge(SessionClient client)
    {
        var nonceBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var expiresAt = _utcNow().Add(AuthChallengeTtl);
        client.PendingChallenge = new PendingAuthChallenge(nonceBase64, expiresAt, client.ExpectedHelloDeviceId);

        var payload = new AuthChallengePayload(
            NonceBase64: nonceBase64,
            ServerDeviceId: _hostDeviceId,
            ExpiresAtUtc: expiresAt,
            SessionId: client.SessionId);

        client.EnqueueMessage(MessageTypes.AuthChallenge, payload);
    }

    private async Task RunPostHelloLoopAsync(
        SessionClient client,
        IPAddress? remoteIp,
        CancellationToken ct)
    {
        var ipKey = remoteIp?.ToString() ?? "unknown";
        while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
        {
            var receiveTask = ReceiveCompleteTextMessageAsync(client.Socket, ct);
            var idleWaitStart = _utcNow();
            var timedOut = false;
            while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
            {
                var elapsed = _utcNow() - idleWaitStart;
                var remaining = IdleTimeout - elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    timedOut = true;
                    break;
                }
                var slice = remaining < KeepAlivePingInterval ? remaining : KeepAlivePingInterval;
                var delayTask = Task.Delay(slice, ct);
                if (await Task.WhenAny(receiveTask, delayTask) == receiveTask)
                {
                    break;
                }
                if (client.Socket.State == WebSocketState.Open && (_utcNow() - idleWaitStart) < IdleTimeout)
                {
                    // Proactive server-side ping wakes quiet Android links and resets RTT/liveness.
                    var pingId = Guid.NewGuid().ToString("N");
                    client.RecordPendingPing(pingId, Stopwatch.GetTimestamp());
                    if (!client.TryEnqueue(JsonSerializer.Serialize(
                        new ProtocolEnvelope(V: 1, Type: MessageTypes.Ping, Id: pingId, TimestampUtc: _utcNow()),
                        ProtocolJson.Options)))
                    {
                        client.RemovePendingPing(pingId);
                    }
                }
            }
            if (timedOut)
            {
                _log?.Invoke($"[WS] Idle timeout id={ShortId(client.SessionId)} state={client.Socket.State} lastMsg={FormatLastMsg(client)}.");
                // Dead/half-open links can hang CloseAsync for minutes; abort and cancel immediately.
                try { client.Socket.Abort(); } catch { }
                try { client.SessionCts.Cancel(); } catch (ObjectDisposedException) { }
                _ = receiveTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                break;
            }

            var outcome = await receiveTask;
            if (outcome.Status != ReceiveStatus.Text || outcome.Text is null)
            {
                _log?.Invoke($"[WS] Receive ended id={ShortId(client.SessionId)} status={outcome.Status} code={(client.Socket.CloseStatus.HasValue ? ((int)client.Socket.CloseStatus.Value).ToString() : "none")} desc='{client.Socket.CloseStatusDescription}' lastMsg={FormatLastMsg(client)}.");
                await CloseForBadReceiveAsync(client.Socket, outcome, ct);
                break;
            }
            client.LastMessageReceivedUtc = _utcNow();

            ProtocolEnvelope? env;
            try
            {
                env = JsonSerializer.Deserialize<ProtocolEnvelope>(outcome.Text, ProtocolJson.Options);
            }
            catch (JsonException)
            {
                if (client.State != ConnectionState.PairedReady)
                {
                    RecordAuthFailure(ipKey, _utcNow());
                }
                client.EnqueueError(null, ProtocolErrorCodes.InvalidEnvelope, "Malformed JSON.");
                continue;
            }

            var envValidation = ProtocolValidator.ValidateEnvelope(env);
            if (!envValidation.IsValid)
            {
                if (client.State != ConnectionState.PairedReady)
                {
                    RecordAuthFailure(ipKey, _utcNow());
                }
                client.EnqueueError(env?.Id, envValidation.ErrorCode!, envValidation.ErrorMessage!);
                continue;
            }

            switch (env!.Type)
            {
                case MessageTypes.Ping:
                    client.EnqueueReply(MessageTypes.Pong, env.Id, env.Payload);
                    break;

                case MessageTypes.Pong:
                    if (env.ReplyTo is not null && client.TryCompletePendingPing(env.ReplyTo, out var sentTimestamp))
                    {
                        var rttMs = (long)Stopwatch.GetElapsedTime(sentTimestamp).TotalMilliseconds;
                        var devId = client.AuthenticatedDeviceId;
                        if (devId is not null)
                        {
                            RaisePongSafely(devId, rttMs);
                        }
                    }
                    break;

                case MessageTypes.Hello:
                    client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, $"Unexpected '{MessageTypes.Hello}' in state '{client.State}'.");
                    break;

                case MessageTypes.AuthResponse:
                    HandleAuthResponse(client, ipKey, env);
                    break;

                case MessageTypes.PairRequest:
                    await HandlePairRequestAsync(client, remoteIp, env, ct);
                    break;

                case MessageTypes.PairCommit:
                    HandlePairCommit(client, env);
                    break;

                case MessageTypes.PairAbort:
                    _pairingManager.AbortForConnection(client.SessionId);
                    break;

                case MessageTypes.ChatMessage:
                    HandleChatMessage(client, env);
                    break;

                case MessageTypes.FileOffer:
                case MessageTypes.FileAccept:
                case MessageTypes.FileReject:
                case MessageTypes.FileProgress:
                case MessageTypes.FileCancel:
                case MessageTypes.FileComplete:
                case MessageTypes.FileFailed:
                    HandleFileTransferControlMessage(client, env);
                    break;

                case MessageTypes.ClipboardSync:
                case MessageTypes.ClipboardAck:
                    if (client.State == ConnectionState.PairedReady && !string.IsNullOrEmpty(client.AuthenticatedDeviceId))
                    {
                        ClipboardMessageReceived?.Invoke(client.AuthenticatedDeviceId, client.SessionId, env.Type, env.Payload);
                    }
                    break;

                case MessageTypes.NotificationStatus:
                case MessageTypes.NotificationPost:
                case MessageTypes.NotificationRemove:
                case MessageTypes.NotificationSync:
                case MessageTypes.NotificationDismissAck:
                case MessageTypes.NotificationMarkReadAck:
                case MessageTypes.NotificationReplyAck:
                    HandleNotificationControlMessage(client, env, Encoding.UTF8.GetByteCount(outcome.Text));
                    break;

                case MessageTypes.DeviceInfoSnapshot:
                case MessageTypes.DeviceInfoUpdate:
                case MessageTypes.DeviceInfoStatus:
                    HandleTelemetryControlMessage(client, env, Encoding.UTF8.GetByteCount(outcome.Text));
                    break;

                case MessageTypes.MediaStatus:
                case MessageTypes.MediaState:
                case MessageTypes.MediaArtwork:
                case MessageTypes.MediaCommandAck:
                    HandleMediaControlMessage(client, env, Encoding.UTF8.GetByteCount(outcome.Text));
                    break;

                case MessageTypes.DeviceControlsStatus:
                case MessageTypes.DeviceControlsState:
                case MessageTypes.DeviceControlsCommandAck:
                    HandleDeviceControlsMessage(client, env, Encoding.UTF8.GetByteCount(outcome.Text));
                    break;

                case CrossControlProtocol.SessionAck:
                case CrossControlProtocol.EdgeReturn:
                case CrossControlProtocol.SessionStop:
                case CrossControlProtocol.Status:
                    if (client.State == ConnectionState.PairedReady &&
                        client.AuthenticatedDeviceId is not null &&
                        client.PeerCapabilities.Contains(CrossControlProtocol.Capability, StringComparer.Ordinal) &&
                        env.Payload is { ValueKind: JsonValueKind.Object } ccPayload)
                    {
                        CrossControlMessageReceived?.Invoke(client.AuthenticatedDeviceId, client.SessionId, env.Type, ccPayload);
                    }
                    break;

                case CrossControlProtocol.Ack:
                    if (client.State == ConnectionState.PairedReady &&
                        client.AuthenticatedDeviceId is not null &&
                        client.PeerCapabilities.Contains(CrossControlProtocol.Capability, StringComparer.Ordinal) &&
                        env.Payload is { ValueKind: JsonValueKind.Object } ackPayload)
                    {
                        var devId = client.AuthenticatedDeviceId;
                        UpdateCrossControlDiag(devId, s => s with
                        {
                            AckReceivedCount = s.AckReceivedCount + 1,
                            PhoneServiceAvailable = ackPayload.TryGetProperty("serviceAvailable", out var sa) && sa.ValueKind == JsonValueKind.True,
                            PhoneArmed = ackPayload.TryGetProperty("armed", out var ar) && ar.ValueKind == JsonValueKind.True,
                            PhoneCursorOverlay = ackPayload.TryGetProperty("cursorOverlay", out var co) && co.ValueKind == JsonValueKind.True,
                            PhoneReceivedCount = ackPayload.TryGetProperty("receivedCount", out var rc) && rc.TryGetInt64(out var rcv) ? rcv : s.PhoneReceivedCount,
                            PhoneAcceptedCount = ackPayload.TryGetProperty("acceptedCount", out var ac) && ac.TryGetInt64(out var acv) ? acv : s.PhoneAcceptedCount,
                            PhoneRejectedCount = ackPayload.TryGetProperty("rejectedCount", out var jc) && jc.TryGetInt64(out var jcv) ? jcv : s.PhoneRejectedCount,
                            PhoneLastRejection = ackPayload.TryGetProperty("lastRejection", out var lr) && lr.ValueKind == JsonValueKind.String ? (lr.GetString() ?? "none") : s.PhoneLastRejection,
                            PhoneLastGestureResult = ackPayload.TryGetProperty("lastGestureResult", out var lg) && lg.ValueKind == JsonValueKind.String ? (lg.GetString() ?? "none") : s.PhoneLastGestureResult
                        });
                        LogCrossControlRateLimited($"Ack from {devId}: armed={(ackPayload.TryGetProperty("armed", out var a2) && a2.ValueKind == JsonValueKind.True)}");
                    }
                    break;

                case MessageTypes.DeviceFindStatus:
                case MessageTypes.DeviceFindCommandAck:
                    HandleCapabilityControlMessage(
                        client, env, Capabilities.DeviceFindV1, Encoding.UTF8.GetByteCount(outcome.Text),
                        FindPhoneMessageReceived);
                    break;

                case MessageTypes.CallsStatus:
                case MessageTypes.CallsSnapshot:
                case MessageTypes.CallsLiveState:
                case MessageTypes.CallsCommandAck:
                    HandleCapabilityControlMessage(
                        client, env, Capabilities.CallsV1, Encoding.UTF8.GetByteCount(outcome.Text),
                        CallsMessageReceived);
                    break;

                case MessageTypes.PcRemoteCommand:
                case MessageTypes.PcRemoteRequest:
                    HandleCapabilityControlMessage(
                        client, env, Capabilities.PcRemoteV1, Encoding.UTF8.GetByteCount(outcome.Text),
                        PcRemoteMessageReceived);
                    break;

                case MessageTypes.ScreenMirrorSessionAccept:
                case MessageTypes.ScreenMirrorSessionReject:
                case MessageTypes.ScreenMirrorSessionStop:
                case MessageTypes.ScreenMirrorState:
                    if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                        break;
                    }
                    ScreenMirrorMessageReceived?.Invoke(client.AuthenticatedDeviceId, client.SessionId, env.Type, env.Payload);
                    break;

                case MessageTypes.PcDisplaySessionRequest:
                case MessageTypes.PcDisplaySessionStop:
                case MessageTypes.PcDisplayInput:
                    if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                        break;
                    }
                    PcDisplayMessageReceived?.Invoke(client.AuthenticatedDeviceId, client.SessionId, env.Type, env.Payload);
                    break;

                case WebcamProtocolConstants.SessionRequest:
                case WebcamProtocolConstants.SessionStop:
                case WebcamProtocolConstants.StartReject:
                case WebcamProtocolConstants.RemoteCommandAck:
                case WebcamProtocolConstants.RemoteState:
                    if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                        break;
                    }
                    WebcamMessageReceived?.Invoke(client.AuthenticatedDeviceId, client.SessionId, env.Type, env.Payload);
                    break;

                case AudioBridgeProtocolConstants.MsgSessionAccept:
                case AudioBridgeProtocolConstants.MsgSessionStop:
                case AudioBridgeProtocolConstants.MsgState:
                case AudioBridgeProtocolConstants.MsgClientRequest:
                    if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                        break;
                    }
                    AudioBridgeMessageReceived?.Invoke(client.AuthenticatedDeviceId, env.Type, env.Payload);
                    break;

                case MessageTypes.PhoneStorageAccessStatus:
                case MessageTypes.PhoneStorageListResponse:
                case MessageTypes.PhoneStorageDownloadResponse:
                    if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                        break;
                    }
                    PhoneStorageMessageReceived?.Invoke(client.AuthenticatedDeviceId, client.SessionId, env.Type, env.Payload);
                    break;

                case MessageTypes.PhoneGalleryAccessStatus:
                case MessageTypes.PhoneGalleryListResponse:
                case MessageTypes.PhoneGalleryAlbumsResponse:
                case MessageTypes.PhoneGalleryThumbnailResponse:
                case MessageTypes.PhoneGalleryTransferResponse:
                    HandleCapabilityControlMessage(
                        client,
                        env,
                        Capabilities.PhoneGalleryV1,
                        Encoding.UTF8.GetByteCount(outcome.Text),
                        (deviceId, sessionId, messageType, _, _, payload, _) =>
                            PhoneGalleryMessageReceived?.Invoke(deviceId, sessionId, messageType, payload));
                    break;

                case MessageTypes.PcStorageListRequest:
                case MessageTypes.PcStorageDownloadRequest:
                    HandleCapabilityControlMessage(
                        client,
                        env,
                        Capabilities.PcStorageV1,
                        Encoding.UTF8.GetByteCount(outcome.Text),
                        (deviceId, sessionId, messageType, _, _, payload, _) =>
                            PcStorageMessageReceived?.Invoke(deviceId, sessionId, messageType, payload));
                    break;

                case MessageTypes.SessionDisconnectAck:
                    if (client.State == ConnectionState.PairedReady && env.ReplyTo is not null)
                    {
                        client.TryCompletePendingDisconnectAck(env.ReplyTo);
                    }
                    break;

                case MessageTypes.SessionDisconnect:
                    if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                        break;
                    }
                    client.EnqueueReply(
                        MessageTypes.SessionDisconnectAck,
                        env.Id,
                        new SessionDisconnectPayload("peer_ack", SuppressAutoReconnect: false));
                    client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                    break;

                default:
                    client.EnqueueError(env.Id, ProtocolErrorCodes.UnsupportedType, $"Unsupported message type '{env.Type}'.");
                    break;
            }
        }
    }

    private void HandleFileTransferControlMessage(SessionClient client, ProtocolEnvelope env)
    {
        TrustedDeviceRecord? currentRecord;
        lock (_authRevokeLock)
        {
            if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                return;
            }
            currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
            if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }
        }
        FileTransferMessageReceived?.Invoke(client.AuthenticatedDeviceId!, env.Type, env.Payload);
    }

    private void HandleNotificationControlMessage(SessionClient client, ProtocolEnvelope env, int serializedEnvelopeBytes)
    {
        string deviceId;
        string sessionId;
        lock (_authRevokeLock)
        {
            if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                return;
            }
            var currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
            if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }
            deviceId = client.AuthenticatedDeviceId;
            sessionId = client.SessionId;
        }

        NotificationMessageReceived?.Invoke(
            deviceId,
            sessionId,
            env.Type,
            env.Id,
            env.ReplyTo,
            env.Payload,
            serializedEnvelopeBytes);
    }

    private void HandleTelemetryControlMessage(SessionClient client, ProtocolEnvelope env, int serializedEnvelopeBytes)
    {
        string deviceId;
        string sessionId;
        lock (_authRevokeLock)
        {
            if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                return;
            }
            var currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
            if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }
            if (!client.PeerCapabilities.Contains(Capabilities.DeviceInfoV1, StringComparer.Ordinal))
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.UnsupportedType, "Peer did not advertise device.info.v1 capability.");
                return;
            }
            deviceId = client.AuthenticatedDeviceId;
            sessionId = client.SessionId;
        }

        DeviceTelemetryMessageReceived?.Invoke(
            deviceId,
            sessionId,
            env.Type,
            env.Payload,
            serializedEnvelopeBytes);
    }

    private void HandleMediaControlMessage(SessionClient client, ProtocolEnvelope env, int serializedEnvelopeBytes)
    {
        string deviceId;
        string sessionId;
        lock (_authRevokeLock)
        {
            if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                return;
            }
            var currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
            if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }
            if (!client.PeerCapabilities.Contains(Capabilities.MediaControlsV1, StringComparer.Ordinal))
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.UnsupportedType, "Peer did not advertise media.controls.v1 capability.");
                return;
            }
            deviceId = client.AuthenticatedDeviceId;
            sessionId = client.SessionId;
        }

        MediaMessageReceived?.Invoke(
            deviceId,
            sessionId,
            env.Type,
            env.Id,
            env.ReplyTo,
            env.Payload,
            serializedEnvelopeBytes);
    }

    private void HandleDeviceControlsMessage(SessionClient client, ProtocolEnvelope env, int serializedEnvelopeBytes)
    {
        string deviceId;
        string sessionId;
        lock (_authRevokeLock)
        {
            if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                return;
            }
            var currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
            if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }
            if (!client.PeerCapabilities.Contains(Capabilities.DeviceControlsV1, StringComparer.Ordinal))
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.UnsupportedType, "Peer did not advertise device.controls.v1 capability.");
                return;
            }
            deviceId = client.AuthenticatedDeviceId;
            sessionId = client.SessionId;
        }

        DeviceControlsMessageReceived?.Invoke(
            deviceId,
            sessionId,
            env.Type,
            env.Id,
            env.ReplyTo,
            env.Payload,
            serializedEnvelopeBytes);
    }

    private void HandleCapabilityControlMessage(
        SessionClient client,
        ProtocolEnvelope env,
        string requiredCapability,
        int serializedEnvelopeBytes,
        Action<string, string, string, string?, string?, JsonElement?, int>? callback)
    {
        string deviceId;
        string sessionId;
        lock (_authRevokeLock)
        {
            if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                return;
            }
            var currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
            if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }
            if (!client.PeerCapabilities.Contains(requiredCapability, StringComparer.Ordinal))
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.UnsupportedType, $"Peer did not advertise {requiredCapability} capability.");
                return;
            }
            deviceId = client.AuthenticatedDeviceId;
            sessionId = client.SessionId;
        }

        callback?.Invoke(deviceId, sessionId, env.Type, env.Id, env.ReplyTo, env.Payload, serializedEnvelopeBytes);
    }

    private void HandleChatMessage(SessionClient client, ProtocolEnvelope env)
    {
        TrustedDeviceRecord? currentRecord;
        lock (_authRevokeLock)
        {
            if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                return;
            }

            currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
            if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }
        }

        ChatMessagePayload? chat;
        try
        {
            chat = env.Payload?.Deserialize<ChatMessagePayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid chat.message payload.");
            return;
        }

        var validation = ProtocolValidator.ValidateChatMessage(chat);
        if (!validation.IsValid)
        {
            client.EnqueueError(env.Id, validation.ErrorCode!, validation.ErrorMessage!);
            return;
        }

        var safeName = ProtocolValidator.SanitizeForLog(currentRecord.DeviceName, 64);
        var safeText = ProtocolValidator.SanitizeForLog(chat!.Text, 256);
        _log?.Invoke($"[Chat] {safeName} ({currentRecord.DeviceId}): {safeText}");
        RaiseChatSafely(currentRecord.DeviceId, currentRecord.DeviceName, chat.Text);
        client.EnqueueReply(MessageTypes.ChatMessage, env.Id, new ChatMessagePayload(_hostName, $"Ack: {chat.Text}"));
    }

    private void HandleAuthResponse(SessionClient client, string ipKey, ProtocolEnvelope env)
    {
        var now = _utcNow();
        if (IsAuthIpInCooldown(ipKey, now, out var retrySeconds))
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.RateLimited, $"Too many failed authentication attempts. Retry in {retrySeconds}s.");
            client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
            return;
        }

        if (client.State == ConnectionState.PairedReady)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, "Session is already authenticated.");
            return;
        }

        var challenge = client.PendingChallenge;
        if (challenge is null || challenge.Consumed)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "No active authentication challenge.");
            return;
        }

        challenge.Consumed = true;

        if (now > challenge.ExpiresAtUtc)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Authentication challenge expired.");
            return;
        }

        AuthResponsePayload? authResp;
        try
        {
            authResp = env.Payload?.Deserialize<AuthResponsePayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            RecordAuthFailure(ipKey, now);
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid auth.response payload.");
            return;
        }

        if (authResp is null || string.IsNullOrWhiteSpace(authResp.DeviceId) || string.IsNullOrWhiteSpace(authResp.SignatureBase64))
        {
            RecordAuthFailure(ipKey, now);
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Missing deviceId or signatureBase64.");
            return;
        }

        if (authResp.TimestampUtc == default
            || (now - authResp.TimestampUtc).Duration() > AuthClockSkewTolerance)
        {
            RecordAuthFailure(ipKey, now);
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "auth.response timestamp outside allowed clock-skew window.");
            return;
        }

        if (challenge.ExpectedDeviceId is not null
            && !string.Equals(challenge.ExpectedDeviceId, authResp.DeviceId, StringComparison.Ordinal))
        {
            RecordAuthFailure(ipKey, now);
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "deviceId does not match hello deviceId.");
            return;
        }

        var initialDevice = _deviceStore.GetDevice(authResp.DeviceId);
        if (initialDevice is null)
        {
            RecordAuthFailure(ipKey, now);
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device is not paired.");
            return;
        }

        if (initialDevice.RevokedAtUtc is not null)
        {
            client.State = ConnectionState.Revoked;
            client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
            client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
            return;
        }

        byte[] spkiBytes;
        try
        {
            spkiBytes = Convert.FromBase64String(initialDevice.PublicKeySpkiBase64);
        }
        catch
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InternalError, "Stored public key is corrupted.");
            return;
        }

        var transcript = DeviceIdentity.BuildAuthResponseTranscript(
            client.SessionId,
            challenge.NonceBase64,
            _hostDeviceId,
            authResp.DeviceId,
            _tlsCertSha256,
            challenge.ExpiresAtUtc.ToString("O"),
            authResp.TimestampUtc.ToString("O"));

        if (!DeviceIdentity.VerifyDerBase64(spkiBytes, transcript, authResp.SignatureBase64))
        {
            RecordAuthFailure(ipKey, now);
            var transcriptDigest = Convert.ToHexString(SHA256.HashData(transcript))[..12];
            var keyDigest = Convert.ToHexString(SHA256.HashData(spkiBytes))[..12];
            _log?.Invoke(
                $"[Auth] Signature verification failed for {ProtocolValidator.SanitizeForLog(authResp.DeviceId, 48)} (session={client.SessionId[..8]}, transcriptBytes={transcript.Length}, transcriptSha={transcriptDigest}, keySha={keyDigest}).");
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Invalid ECDSA signature in auth.response.");
            return;
        }

        // Atomic final authorization check under _authRevokeLock to prevent concurrent revocation race.
        lock (_authRevokeLock)
        {
            var authoritative = _deviceStore.GetDevice(initialDevice.DeviceId);
            if (authoritative is null || authoritative.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }

            _deviceStore.UpdateLastSeen(authoritative.DeviceId, now);
            client.AuthenticatedDeviceId = authoritative.DeviceId;
            client.AuthenticatedDeviceName = authoritative.DeviceName;
            client.AuthenticatedDeviceKind = authoritative.DeviceKind;
            client.AuthenticatedAtUtc = now;
            client.State = ConnectionState.PairedReady;
        }

        _authIpFailures.TryRemove(ipKey, out _);
        RaiseEventSafely(SessionsChanged);
        client.EnqueueReply(MessageTypes.AuthOk, env.Id, new AuthOkPayload(initialDevice.DeviceId, _hostDeviceId));
        try { SessionAuthenticated?.Invoke(initialDevice.DeviceId, client.SessionId); } catch { }
    }

    private async Task HandlePairRequestAsync(
        SessionClient client,
        IPAddress? remoteIp,
        ProtocolEnvelope env,
        CancellationToken ct)
    {
        if (client.State == ConnectionState.PairedReady)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, "Session is already authenticated.");
            return;
        }

        PairRequestPayload? req;
        try
        {
            req = env.Payload?.Deserialize<PairRequestPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid pair.request payload.");
            return;
        }

        if (req is not null && client.ExpectedHelloDeviceId is not null
            && !string.Equals(client.ExpectedHelloDeviceId, req.DeviceId, StringComparison.Ordinal))
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "pair.request deviceId does not match hello deviceId.");
            return;
        }

        var outcome = await _pairingManager.HandlePairRequestAsync(client.SessionId, remoteIp, req, ct);
        if (!outcome.Accepted || outcome.Challenge is null)
        {
            client.EnqueueError(env.Id, outcome.ErrorCode ?? ProtocolErrorCodes.PairingRejected, outcome.ErrorMessage ?? "Pairing rejected.");
            return;
        }

        client.EnqueueReply(MessageTypes.PairChallenge, env.Id, outcome.Challenge);
    }

    private void HandlePairCommit(SessionClient client, ProtocolEnvelope env)
    {
        PairCommitPayload? commit;
        try
        {
            commit = env.Payload?.Deserialize<PairCommitPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid pair.commit payload.");
            return;
        }

        if (commit is not null && client.ExpectedHelloDeviceId is not null
            && !string.Equals(client.ExpectedHelloDeviceId, commit.DeviceId, StringComparison.Ordinal))
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "pair.commit deviceId does not match hello deviceId.");
            return;
        }

        var outcome = _pairingManager.HandlePairCommit(client.SessionId, commit);
        if (!outcome.Accepted || outcome.Ack is null)
        {
            client.EnqueueError(env.Id, outcome.ErrorCode ?? ProtocolErrorCodes.PairingRejected, outcome.ErrorMessage ?? "Pairing commit rejected.");
            return;
        }

        lock (_authRevokeLock)
        {
            var authoritative = _deviceStore.GetDevice(commit!.DeviceId);
            if (authoritative is null || authoritative.RevokedAtUtc is not null)
            {
                client.State = ConnectionState.Revoked;
                client.EnqueueError(env.Id, ProtocolErrorCodes.DeviceRevoked, "Device has been revoked.");
                client.RequestCancelAfter(TimeSpan.FromMilliseconds(150));
                return;
            }

            client.AuthenticatedDeviceId = authoritative.DeviceId;
            client.AuthenticatedDeviceName = authoritative.DeviceName;
            client.AuthenticatedDeviceKind = authoritative.DeviceKind;
            client.AuthenticatedAtUtc = _utcNow();
            client.State = ConnectionState.PairedReady;
        }

        client.EnqueueReply(MessageTypes.PairAck, env.Id, outcome.Ack);
        RaiseEventSafely(SessionsChanged);
    }

    private static void RaiseEventSafely(Action? handler)
    {
        if (handler is null) return;
        try { handler(); } catch { }
    }

    private void RaiseChatSafely(string deviceId, string senderName, string text)
    {
        var handler = ChatMessageReceived;
        if (handler is null) return;
        try { handler(deviceId, senderName, text); } catch { }
    }

    private void RaisePongSafely(string deviceId, long rttMs)
    {
        var handler = PongReceived;
        if (handler is null) return;
        try { handler(deviceId, rttMs); } catch { }
    }

    private bool IsAuthIpInCooldown(string ipKey, DateTimeOffset now, out int retryAfterSeconds)
    {
        if (_authIpFailures.TryGetValue(ipKey, out var state) && state.CooldownUntilUtc > now)
        {
            retryAfterSeconds = (int)Math.Ceiling((state.CooldownUntilUtc - now).TotalSeconds);
            return true;
        }
        retryAfterSeconds = 0;
        return false;
    }

    private void RecordAuthFailure(string ipKey, DateTimeOffset now)
    {
        if (_authIpFailures.Count >= MaxTrackedAuthIps)
        {
            foreach (var kvp in _authIpFailures)
            {
                if (kvp.Value.CooldownUntilUtc <= now)
                {
                    _authIpFailures.TryRemove(kvp.Key, out _);
                }
            }
            if (_authIpFailures.Count >= MaxTrackedAuthIps)
            {
                // Bounded eviction: never wipe active cooldowns globally.
                var toEvict = _authIpFailures
                    .OrderBy(kvp => kvp.Value.CooldownUntilUtc)
                    .Take(Math.Max(1, MaxTrackedAuthIps / 4))
                    .Select(kvp => kvp.Key)
                    .ToList();
                foreach (var key in toEvict)
                {
                    _authIpFailures.TryRemove(key, out _);
                }
            }
        }

        _authIpFailures.AddOrUpdate(
            ipKey,
            _ => new AuthIpFailureState(1, now.AddSeconds(1)),
            (_, prev) =>
            {
                var count = prev.FailureCount + 1;
                var backoff = count >= MaxAuthFailuresBeforeCooldown
                    ? AuthCooldownDuration
                    : TimeSpan.FromSeconds(Math.Pow(2, Math.Min(count - 1, 3)));
                return new AuthIpFailureState(count, now.Add(backoff));
            });
    }

    private static async Task SendErrorAndCloseAsync(
        SessionClient client,
        string? replyTo,
        string code,
        string message,
        WebSocketCloseStatus closeStatus,
        CancellationToken ct)
    {
        client.State = ConnectionState.Failed;
        client.EnqueueError(replyTo, code, message);
        await Task.Delay(50, ct);
        await CloseSafelyAsync(client.Socket, closeStatus, message, ct);
    }

    private static async Task<ReceiveOutcome> ReceiveCompleteTextMessageAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(2048);
        MemoryStream? ms = null;
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return new ReceiveOutcome(ReceiveStatus.Closed, null);
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    return new ReceiveOutcome(ReceiveStatus.BinaryNotSupported, null);
                }

                var accumulatedLength = ms?.Length ?? 0;
                if (accumulatedLength + result.Count > MaxIncomingMessageBytes)
                {
                    return new ReceiveOutcome(ReceiveStatus.TooLarge, null);
                }

                // Single-frame fast path: zero MemoryStream and zero byte[] copy.
                if (result.EndOfMessage && ms is null)
                {
                    return new ReceiveOutcome(ReceiveStatus.Text, Encoding.UTF8.GetString(buffer, 0, result.Count));
                }

                if (result.Count > 0)
                {
                    ms ??= new MemoryStream(Math.Min(MaxIncomingMessageBytes, result.Count * 2));
                    ms.Write(buffer, 0, result.Count);
                }

                if (result.EndOfMessage)
                {
                    var text = ms!.TryGetBuffer(out var seg)
                        ? Encoding.UTF8.GetString(seg.Array!, seg.Offset, seg.Count)
                        : Encoding.UTF8.GetString(ms.ToArray());
                    return new ReceiveOutcome(ReceiveStatus.Text, text);
                }
            }
        }
        finally
        {
            ms?.Dispose();
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async Task CloseForBadReceiveAsync(WebSocket socket, ReceiveOutcome outcome, CancellationToken ct)
    {
        switch (outcome.Status)
        {
            case ReceiveStatus.BinaryNotSupported:
                await CloseSafelyAsync(socket, WebSocketCloseStatus.InvalidMessageType, "Binary messages are not supported.", ct);
                break;
            case ReceiveStatus.TooLarge:
                await CloseSafelyAsync(socket, WebSocketCloseStatus.MessageTooBig, "Message exceeds 16 KB limit.", ct);
                break;
            case ReceiveStatus.Closed:
                await CloseSafelyAsync(socket, WebSocketCloseStatus.NormalClosure, "Closed by client.", ct);
                break;
        }
    }

    private static async Task CloseSafelyAsync(
        WebSocket socket,
        WebSocketCloseStatus status,
        string description,
        CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open && socket.State != WebSocketState.CloseReceived)
        {
            return;
        }

        try
        {
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(TimeSpan.FromSeconds(2));
            await socket.CloseAsync(status, description, closeCts.Token);
        }
        catch
        {
            // Ignore close errors.
        }
    }

    private enum ReceiveStatus
    {
        Text,
        Closed,
        BinaryNotSupported,
        TooLarge
    }

    private sealed record ReceiveOutcome(ReceiveStatus Status, string? Text);
    private sealed record AuthIpFailureState(int FailureCount, DateTimeOffset CooldownUntilUtc);

    private sealed class PendingAuthChallenge
    {
        public PendingAuthChallenge(string nonceBase64, DateTimeOffset expiresAtUtc, string? expectedDeviceId)
        {
            NonceBase64 = nonceBase64;
            ExpiresAtUtc = expiresAtUtc;
            ExpectedDeviceId = expectedDeviceId;
        }

        public string NonceBase64 { get; }
        public DateTimeOffset ExpiresAtUtc { get; }
        public string? ExpectedDeviceId { get; }
        public bool Consumed { get; set; }
    }

    private static string ShortId(string? sessionId) =>
        string.IsNullOrEmpty(sessionId) ? "none" : (sessionId.Length <= 8 ? sessionId : sessionId[..8]);

    private string FormatLastMsg(SessionClient? client)
    {
        if (client is null || client.LastMessageReceivedUtc == default) return "none";
        var ageSec = Math.Max(0, (_utcNow() - client.LastMessageReceivedUtc).TotalSeconds);
        return $"{client.LastMessageReceivedUtc:HH:mm:ss.fff}({ageSec:F1}s_ago)";
    }

    private sealed class SessionClient
    {
        private readonly Channel<string> _outgoing = Channel.CreateBounded<string>(
            new BoundedChannelOptions(OutgoingQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });
        private readonly object _ctsLock = new();
        private bool _disposing;

        public SessionClient(string sessionId, WebSocket socket, CancellationTokenSource sessionCts)
        {
            SessionId = sessionId;
            Socket = socket;
            SessionCts = sessionCts;
        }

        public string SessionId { get; }
        public WebSocket Socket { get; }
        public CancellationTokenSource SessionCts { get; }
        public ConnectionState State { get; set; } = ConnectionState.Connecting;
        public string? ExpectedHelloDeviceId { get; set; }
        public IReadOnlyList<string> PeerCapabilities { get; set; } = Array.Empty<string>();
        public string? AuthenticatedDeviceId { get; set; }
        public string? AuthenticatedDeviceName { get; set; }
        public string? AuthenticatedDeviceKind { get; set; }
        public DateTimeOffset AuthenticatedAtUtc { get; set; }
        public DateTimeOffset LastMessageReceivedUtc { get; set; }
        public PendingAuthChallenge? PendingChallenge { get; set; }
        public bool ClipboardClosing { get; set; }
        public bool NotificationsClosing { get; set; }
        public bool TelemetryClosing { get; set; }
        public bool MediaClosing { get; set; }
        public bool DeviceControlsClosing { get; set; }
        public bool FindPhoneClosing { get; set; }
        public bool CallsClosing { get; set; }
        public bool PcRemoteClosing { get; set; }
        public bool CrossControlClosing { get; set; }

        private readonly ConcurrentDictionary<string, long> _pendingPings = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingDisconnectAcks = new();

        public TaskCompletionSource<bool> RegisterPendingDisconnectAck(string disconnectId)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingDisconnectAcks[disconnectId] = tcs;
            return tcs;
        }

        public bool TryCompletePendingDisconnectAck(string disconnectId) =>
            _pendingDisconnectAcks.TryRemove(disconnectId, out var tcs) && tcs.TrySetResult(true);

        public void RemovePendingDisconnectAck(string disconnectId) =>
            _pendingDisconnectAcks.TryRemove(disconnectId, out _);

        public void RecordPendingPing(string pingId, long timestamp)
        {
            if (_pendingPings.Count >= 32)
            {
                var expiredCutoff = TimeSpan.FromMinutes(2);
                foreach (var kvp in _pendingPings)
                {
                    if (Stopwatch.GetElapsedTime(kvp.Value) > expiredCutoff)
                    {
                        _pendingPings.TryRemove(kvp.Key, out _);
                    }
                }
                if (_pendingPings.Count >= 32)
                {
                    var oldest = _pendingPings.OrderBy(kvp => kvp.Value).FirstOrDefault();
                    if (!string.IsNullOrEmpty(oldest.Key))
                    {
                        _pendingPings.TryRemove(oldest.Key, out _);
                    }
                }
            }
            _pendingPings[pingId] = timestamp;
        }

        public void RemovePendingPing(string pingId) => _pendingPings.TryRemove(pingId, out _);

        public bool TryCompletePendingPing(string pingId, out long timestamp) =>
            _pendingPings.TryRemove(pingId, out timestamp);

        public void MarkDisposing()
        {
            lock (_ctsLock) { _disposing = true; }
            _pendingPings.Clear();
            foreach (var kvp in _pendingDisconnectAcks)
            {
                if (_pendingDisconnectAcks.TryRemove(kvp.Key, out var tcs))
                {
                    tcs.TrySetCanceled();
                }
            }
        }

        public void RequestCancelAfter(TimeSpan delay)
        {
            lock (_ctsLock)
            {
                if (_disposing) return;
                try { SessionCts.CancelAfter(delay); } catch (ObjectDisposedException) { }
            }
        }

        public bool TryEnqueue(string json) => _outgoing.Writer.TryWrite(json);

        public void EnqueueMessage<T>(string type, T payload)
        {
            var env = new ProtocolEnvelope(
                V: 1,
                Type: type,
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
            TryEnqueue(JsonSerializer.Serialize(env, ProtocolJson.Options));
        }

        public void EnqueueReply<T>(string type, string replyTo, T payload)
        {
            var env = new ProtocolEnvelope(
                V: 1,
                Type: type,
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Payload: payload is JsonElement je ? je : JsonSerializer.SerializeToElement(payload, ProtocolJson.Options),
                ReplyTo: replyTo);
            TryEnqueue(JsonSerializer.Serialize(env, ProtocolJson.Options));
        }

        public void EnqueueError(string? replyTo, string code, string message)
        {
            var errEnv = new ProtocolEnvelope(
                V: 1,
                Type: MessageTypes.Error,
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Payload: JsonSerializer.SerializeToElement(new ErrorPayload(code, message, Retryable: false), ProtocolJson.Options),
                ReplyTo: replyTo);
            TryEnqueue(JsonSerializer.Serialize(errEnv, ProtocolJson.Options));
        }

        public void CompleteOutgoing() => _outgoing.Writer.TryComplete();

        public async Task RunSendLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var json in _outgoing.Reader.ReadAllAsync(ct))
                {
                    if (Socket.State != WebSocketState.Open)
                    {
                        break;
                    }

                    var bytes = Encoding.UTF8.GetBytes(json);
                    await Socket.SendAsync(
                        new ArraySegment<byte>(bytes),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
            catch (WebSocketException)
            {
                // Expected on abrupt disconnect.
            }
        }
    }
}
