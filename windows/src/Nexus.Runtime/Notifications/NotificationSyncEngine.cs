using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Host.Notifications;

public enum NotificationDismissState
{
    None,
    PendingAck,
    AwaitingRemoval,
    Failed
}

public sealed record MirroredNotificationItem(
    string Id,
    string DeviceId,
    string NotificationKey,
    string PackageName,
    string AppName,
    string? Title,
    string? Text,
    string? SubText,
    DateTimeOffset PostedAtUtc,
    DateTimeOffset ReceivedAtUtc,
    bool CanDismiss,
    string ContentHash,
    long SequenceNumber,
    NotificationDismissState DismissState = NotificationDismissState.None,
    string? DismissFailureReason = null,
    DateTimeOffset? AwaitingRemovalDeadlineUtc = null,
    string? PendingAction = null,
    bool CanReply = false,
    string? ReplyActionLabel = null,
    bool IsReplyPending = false,
    string? ReplyStatusText = null,
    bool IsReplyFailed = false);

public sealed record NotificationDeviceStatus(
    string DeviceId,
    string Status,
    bool ListenerBound,
    bool PermissionGranted,
    bool RemoteMirroringEnabled,
    bool RemotePaused,
    bool HideContentOnAndroid,
    bool WindowsMirrorEnabled,
    bool PeerSupportsNotifications,
    bool TruncatedBeyondCap,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? DisconnectedAtUtc = null);

public sealed record NotificationAlertEvent(
    string DeviceId,
    string NotificationKey,
    string AppName,
    string? Title,
    string? Text,
    DateTimeOffset PostedAtUtc,
    string NotificationId = "",
    bool CanDismiss = false,
    bool IsUpdate = false,
    bool CanReply = false,
    string? ReplyActionLabel = null,
    string? PackageName = null,
    string? AppIconBase64 = null);

public sealed record NotificationFeedSnapshot(
    IReadOnlyList<MirroredNotificationItem> Items,
    IReadOnlyDictionary<string, NotificationDeviceStatus> DeviceStatuses,
    bool IsWindowsPaused,
    string? LastError);

/// <summary>
/// RAM-only Windows notification synchronization engine managing atomic snapshots,
/// strict sequence ordering, two-phase dismiss state, pause fencing, and TTL expiry.
/// </summary>
public sealed class NotificationSyncEngine : IDisposable
{
    public static readonly TimeSpan DismissAckTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ReplyAckTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DismissRemovalTimeout = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan NotificationTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan OfflineRetentionGrace = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SnapshotSyncTimeout = TimeSpan.FromSeconds(15);
    private const int MaxDiscardedSyncHistoryPerPeer = 64;

    private sealed class PeerSession
    {
        public string SessionId;
        public bool Supported;
        public long LastSequence;
        public string RemoteStatus = NotificationMirrorStatuses.Disabled;
        public bool ListenerBound;
        public bool PermissionGranted;
        public bool RemoteMirroringEnabled;
        public bool RemotePaused;
        public bool HideContentOnAndroid;
        public bool TruncatedBeyondCap;
        public DateTimeOffset UpdatedAtUtc;
        public DateTimeOffset? DisconnectedAtUtc;
        public bool IsConnected;
        public PendingSnapshotBuffer? PendingSnapshot;
        public readonly Queue<string> DiscardedSyncOrder = new();
        public readonly HashSet<string> DiscardedSyncIds = new(StringComparer.Ordinal);

        public PeerSession(string sessionId, bool supported, DateTimeOffset now)
        {
            SessionId = sessionId;
            Supported = supported;
            UpdatedAtUtc = now;
        }
    }

    private sealed class PendingSnapshotBuffer
    {
        public readonly string SyncId;
        public readonly long BeginSequence;
        public readonly int ExpectedItemCount;
        public readonly int TotalSnapshotKeys;
        public readonly int TotalManifestChunks;
        public readonly bool TruncatedBeyondCap;
        public readonly DateTimeOffset StartedAtUtc;
        public readonly Dictionary<int, IReadOnlyList<string>> ManifestChunks = [];
        public readonly HashSet<string> UniqueManifestKeys = new(StringComparer.Ordinal);
        public readonly Dictionary<string, MirroredNotificationItem> BufferedItems = new(StringComparer.Ordinal);
        public readonly List<PendingLiveEvent> LiveEventsDuringSync = [];

        public PendingSnapshotBuffer(
            string syncId,
            long beginSequence,
            int expectedItemCount,
            int totalSnapshotKeys,
            int totalManifestChunks,
            bool truncatedBeyondCap,
            DateTimeOffset startedAtUtc)
        {
            SyncId = syncId;
            BeginSequence = beginSequence;
            ExpectedItemCount = expectedItemCount;
            TotalSnapshotKeys = totalSnapshotKeys;
            TotalManifestChunks = totalManifestChunks;
            TruncatedBeyondCap = truncatedBeyondCap;
            StartedAtUtc = startedAtUtc;
        }
    }

    private abstract record PendingLiveEvent(long SequenceNumber);
    private sealed record PendingLivePost(NotificationPostPayload Payload, DateTimeOffset PostedAtUtc, long SequenceNumber)
        : PendingLiveEvent(SequenceNumber);
    private sealed record PendingLiveRemove(IReadOnlyList<string> NotificationKeys, long SequenceNumber)
        : PendingLiveEvent(SequenceNumber);

    private sealed class PendingDismissChunk
    {
        public readonly string EnvelopeId;
        public readonly string DeviceId;
        public readonly string SessionId;
        public readonly HashSet<string> AllowedKeys;
        public readonly HashSet<string> RemainingKeys;
        public readonly DateTimeOffset AckDeadlineUtc;
        public readonly bool IsMarkRead;

        public PendingDismissChunk(
            string envelopeId,
            string deviceId,
            string sessionId,
            IEnumerable<string> keys,
            DateTimeOffset ackDeadlineUtc,
            bool isMarkRead = false)
        {
            EnvelopeId = envelopeId;
            DeviceId = deviceId;
            SessionId = sessionId;
            AllowedKeys = new HashSet<string>(keys, StringComparer.Ordinal);
            RemainingKeys = new HashSet<string>(AllowedKeys, StringComparer.Ordinal);
            AckDeadlineUtc = ackDeadlineUtc;
            IsMarkRead = isMarkRead;
        }
    }

    private sealed record PendingReplyRequest(
        string EnvelopeId,
        string DeviceId,
        string SessionId,
        string NotificationId,
        string NotificationKey,
        DateTimeOffset AckDeadlineUtc);

    private readonly Func<string, string, string, bool> _sendRawEnvelope;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, PeerSession> _peers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledDevices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MirroredNotificationItem> _feedById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingDismissChunk> _pendingDismissChunks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingReplyRequest> _pendingReplies = new(StringComparer.Ordinal);
    private readonly Timer _maintenanceTimer;
    private bool _windowsPaused;
    private string? _lastError;
    private bool _disposed;

    public event Action<NotificationFeedSnapshot>? NotificationsUpdated;
    public event Action<NotificationAlertEvent>? AlertRequested;

    public NotificationSyncEngine(
        Func<string, string, string, bool> sendRawEnvelope,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null,
        bool startBackgroundTimer = true)
    {
        _sendRawEnvelope = sendRawEnvelope ?? throw new ArgumentNullException(nameof(sendRawEnvelope));
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _maintenanceTimer = startBackgroundTimer
            ? new Timer(_ => RunMaintenanceTick(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))
            : new Timer(_ => { });
    }

    public NotificationFeedSnapshot CurrentSnapshot
    {
        get
        {
            lock (_gate)
            {
                return BuildSnapshotLocked();
            }
        }
    }

    public bool IsWindowsPaused
    {
        get
        {
            lock (_gate) return _windowsPaused;
        }
    }

    public bool IsNotificationMirrorEnabledForDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        lock (_gate) return _enabledDevices.Contains(deviceId);
    }

    public void SetNotificationMirrorEnabledForDevice(string deviceId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        string? requestSnapshotSessionId = null;
        string? requestRawJson = null;
        NotificationFeedSnapshot? snapshot = null;

        lock (_gate)
        {
            if (_disposed) return;
            var changed = enabled ? _enabledDevices.Add(deviceId) : _enabledDevices.Remove(deviceId);
            if (!changed) return;

            if (!enabled)
            {
                if (_peers.TryGetValue(deviceId, out var disabledPeer))
                {
                    DiscardPendingSnapshotLocked(disabledPeer, "windows_mirror_disabled");
                }
                RemoveDeviceNotificationsLocked(deviceId);
                CancelPendingDismissChunksForDeviceLocked(deviceId, markCardsFailed: false);
                CancelPendingRepliesForDeviceLocked(deviceId, markCardsFailed: false);
            }
            else if (_peers.TryGetValue(deviceId, out var enabledPeer) && enabledPeer.IsConnected && enabledPeer.Supported)
            {
                if (CanRequestSnapshotLocked(deviceId, enabledPeer))
                {
                    requestSnapshotSessionId = enabledPeer.SessionId;
                    requestRawJson = BuildRequestSnapshotJson();
                }
                else if (!enabledPeer.RemoteMirroringEnabled || !enabledPeer.PermissionGranted)
                {
                    requestSnapshotSessionId = enabledPeer.SessionId;
                    requestRawJson = BuildRequestEnableJson();
                }
            }

            snapshot = BuildSnapshotLocked();
        }

        if (requestSnapshotSessionId is not null && requestRawJson is not null)
        {
            TrySendSerializedEnvelope(deviceId, requestSnapshotSessionId, requestRawJson);
        }

        if (snapshot is not null)
        {
            RaiseNotificationsUpdated(snapshot);
        }
    }

    public void SetWindowsPaused(bool paused)
    {
        List<(string DeviceId, string SessionId, string RawJson)> snapshotRequests = [];
        NotificationFeedSnapshot? snapshot = null;

        lock (_gate)
        {
            if (_disposed || _windowsPaused == paused) return;
            _windowsPaused = paused;

            if (paused)
            {
                foreach (var peer in _peers.Values)
                {
                    DiscardPendingSnapshotLocked(peer, "windows_paused");
                }
            }
            else
            {
                foreach (var (devId, peer) in _peers)
                {
                    if (CanRequestSnapshotLocked(devId, peer))
                    {
                        var reqJson = BuildRequestSnapshotJson();
                        if (reqJson is not null)
                        {
                            snapshotRequests.Add((devId, peer.SessionId, reqJson));
                        }
                    }
                }
            }

            snapshot = BuildSnapshotLocked();
        }

        foreach (var (devId, sessionId, rawJson) in snapshotRequests)
        {
            TrySendSerializedEnvelope(devId, sessionId, rawJson);
        }

        if (snapshot is not null)
        {
            RaiseNotificationsUpdated(snapshot);
        }
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> peerCapabilities, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId)) return;

        var supported = peerCapabilities.Contains(Capabilities.NotificationsV1, StringComparer.Ordinal);
        NotificationFeedSnapshot? snapshot = null;

        lock (_gate)
        {
            if (_disposed) return;
            var now = _now();
            if (!_peers.TryGetValue(deviceId, out var peer))
            {
                peer = new PeerSession(sessionId, supported, now) { IsConnected = true };
                _peers[deviceId] = peer;
            }
            else if (!string.Equals(peer.SessionId, sessionId, StringComparison.Ordinal))
            {
                // Reset peer LastSequence and session-scoped remote capabilities strictly on a genuinely new authenticated SessionId.
                DiscardPendingSnapshotLocked(peer, "new_session");
                CancelPendingDismissChunksForDeviceLocked(deviceId, markCardsFailed: true, failureReason: "Session replaced before phone confirmed dismissal.");
                peer.SessionId = sessionId;
                peer.Supported = supported;
                peer.LastSequence = 0;
                peer.RemoteStatus = NotificationMirrorStatuses.Disabled;
                peer.ListenerBound = false;
                peer.PermissionGranted = false;
                peer.RemoteMirroringEnabled = false;
                peer.RemotePaused = false;
                peer.HideContentOnAndroid = false;
                peer.TruncatedBeyondCap = false;
                peer.IsConnected = true;
                peer.DisconnectedAtUtc = null;
                peer.UpdatedAtUtc = now;
            }
            else
            {
                peer.Supported = supported;
                peer.IsConnected = true;
                peer.DisconnectedAtUtc = null;
            }

            snapshot = BuildSnapshotLocked();
        }

        RaiseNotificationsUpdated(snapshot);
    }

    public void OnPeerDisconnected(string deviceId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        NotificationFeedSnapshot? snapshot = null;
        lock (_gate)
        {
            if (_disposed) return;
            if (_peers.TryGetValue(deviceId, out var peer))
            {
                peer.IsConnected = false;
                peer.DisconnectedAtUtc ??= _now();
                peer.UpdatedAtUtc = _now();
                DiscardPendingSnapshotLocked(peer, reason ?? "disconnected");
            }

            CancelPendingDismissChunksForDeviceLocked(
                deviceId,
                markCardsFailed: true,
                failureReason: reason ?? "Disconnected before phone confirmed dismissal.");
            CancelPendingRepliesForDeviceLocked(
                deviceId,
                markCardsFailed: true,
                failureReason: reason ?? "Disconnected before phone confirmed reply.");
            snapshot = BuildSnapshotLocked();
        }

        RaiseNotificationsUpdated(snapshot);
    }

    public void RevokePeer(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        NotificationFeedSnapshot? snapshot = null;
        lock (_gate)
        {
            if (_disposed) return;
            _enabledDevices.Remove(deviceId);
            if (_peers.TryGetValue(deviceId, out var peer))
            {
                DiscardPendingSnapshotLocked(peer, "device_revoked");
                _peers.Remove(deviceId);
            }
            CancelPendingDismissChunksForDeviceLocked(deviceId, markCardsFailed: false);
            CancelPendingRepliesForDeviceLocked(deviceId, markCardsFailed: false);
            RemoveDeviceNotificationsLocked(deviceId);
            snapshot = BuildSnapshotLocked();
        }

        RaiseNotificationsUpdated(snapshot);
    }

    public bool RequestSnapshot(string deviceId)
    {
        string? sessionId = null;
        string? rawJson = null;

        lock (_gate)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var peer)) return false;
            if (!CanRequestSnapshotLocked(deviceId, peer)) return false;
            sessionId = peer.SessionId;
            rawJson = BuildRequestSnapshotJson();
        }

        return sessionId is not null &&
               rawJson is not null &&
               TrySendSerializedEnvelope(deviceId, sessionId, rawJson);
    }

    public bool RequestEnable(string deviceId)
    {
        string? sessionId = null;
        string? rawJson = null;

        lock (_gate)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var peer)) return false;
            if (!peer.IsConnected || !peer.Supported) return false;
            sessionId = peer.SessionId;
            rawJson = BuildRequestEnableJson();
        }

        return sessionId is not null &&
               rawJson is not null &&
               TrySendSerializedEnvelope(deviceId, sessionId, rawJson);
    }

    public void ClearFeed(string? deviceId = null)
    {
        NotificationFeedSnapshot? snapshot = null;
        lock (_gate)
        {
            if (_disposed) return;
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                _feedById.Clear();
                _pendingDismissChunks.Clear();
                _pendingReplies.Clear();
            }
            else
            {
                RemoveDeviceNotificationsLocked(deviceId);
                CancelPendingDismissChunksForDeviceLocked(deviceId, markCardsFailed: false);
                CancelPendingRepliesForDeviceLocked(deviceId, markCardsFailed: false);
            }
            snapshot = BuildSnapshotLocked();
        }

        RaiseNotificationsUpdated(snapshot);
    }

    public (bool Sent, string? ErrorMessage) DismissNotification(string notificationId) =>
        SendSingleKeyAction(notificationId, isMarkRead: false);

    public (bool Sent, string? ErrorMessage) MarkNotificationAsRead(string notificationId) =>
        SendSingleKeyAction(notificationId, isMarkRead: true);

    public (bool Sent, string? ErrorMessage) ReplyToNotification(string notificationId, string replyText)
    {
        if (string.IsNullOrWhiteSpace(notificationId))
        {
            return (false, "Notification identifier is required.");
        }
        if (string.IsNullOrWhiteSpace(replyText))
        {
            return (false, "Reply message cannot be empty.");
        }
        var trimmed = replyText.Trim();
        if (trimmed.Length > NotificationProtocolBounds.MaxReplyTextLength ||
            Encoding.UTF8.GetByteCount(trimmed) > NotificationProtocolBounds.MaxReplyTextUtf8Bytes ||
            NotificationProtocolValidator.ContainsDisallowedTextControlCharacters(trimmed))
        {
            return (false, $"Reply must be <= {NotificationProtocolBounds.MaxReplyTextLength} characters and contain no invalid control characters.");
        }

        string deviceId;
        string sessionId;
        string envelopeId = Guid.NewGuid().ToString("N");
        string rawJson;
        NotificationFeedSnapshot snapshotAfterQueue;

        lock (_gate)
        {
            if (_disposed) return (false, "Host runtime is stopping.");
            if (!_feedById.TryGetValue(notificationId, out var item))
            {
                return (false, "Notification is no longer active.");
            }
            if (!item.CanReply)
            {
                return (false, "This notification does not support quick reply.");
            }
            if (item.IsReplyPending)
            {
                return (false, "A reply is already being sent for this notification.");
            }
            if (!_enabledDevices.Contains(item.DeviceId))
            {
                return (false, "Notification mirroring is disabled for this device.");
            }
            if (!_peers.TryGetValue(item.DeviceId, out var peer) || !peer.IsConnected || !peer.Supported)
            {
                return (false, "Phone is not currently connected with notifications support.");
            }

            deviceId = item.DeviceId;
            sessionId = peer.SessionId;

            var env = new ProtocolEnvelope(
                V: ProtocolNegotiator.CurrentProtocolVersion,
                Type: MessageTypes.NotificationReply,
                Id: envelopeId,
                TimestampUtc: _now(),
                Payload: JsonSerializer.SerializeToElement(
                    new NotificationReplyPayload(item.NotificationKey, trimmed),
                    ProtocolJson.Options));

            var serialized = ProtocolEnvelopeSerializer.SerializeAndValidate(env);
            if (!serialized.IsValid || serialized.RawJson is null)
            {
                return (false, serialized.ErrorMessage ?? "Failed to serialize notification reply.");
            }

            rawJson = serialized.RawJson;
            _pendingReplies[envelopeId] = new PendingReplyRequest(
                envelopeId,
                deviceId,
                sessionId,
                notificationId,
                item.NotificationKey,
                _now().Add(ReplyAckTimeout));

            _feedById[notificationId] = item with
            {
                IsReplyPending = true,
                IsReplyFailed = false,
                ReplyStatusText = "Sending reply..."
            };
            snapshotAfterQueue = BuildSnapshotLocked();
        }

        RaiseNotificationsUpdated(snapshotAfterQueue);

        if (TrySendSerializedEnvelope(deviceId, sessionId, rawJson))
        {
            return (true, null);
        }

        NotificationFeedSnapshot? snapshotOnFail = null;
        lock (_gate)
        {
            _pendingReplies.Remove(envelopeId);
            if (_feedById.TryGetValue(notificationId, out var current) && current.IsReplyPending)
            {
                _feedById[notificationId] = current with
                {
                    IsReplyPending = false,
                    IsReplyFailed = true,
                    ReplyStatusText = "Failed to send reply to phone."
                };
                snapshotOnFail = BuildSnapshotLocked();
            }
        }

        if (snapshotOnFail is not null) RaiseNotificationsUpdated(snapshotOnFail);
        return (false, "Failed to send reply to phone.");
    }

    private (bool Sent, string? ErrorMessage) SendSingleKeyAction(string notificationId, bool isMarkRead)
    {
        if (string.IsNullOrWhiteSpace(notificationId))
        {
            return (false, "Notification identifier is required.");
        }

        string deviceId;
        string sessionId;
        string notificationKey;
        string envelopeId = Guid.NewGuid().ToString("N");
        string rawJson;
        NotificationFeedSnapshot snapshotAfterQueue;
        var messageType = isMarkRead ? MessageTypes.NotificationMarkRead : MessageTypes.NotificationDismiss;
        var pendingAction = isMarkRead ? "mark_read" : "dismiss";

        lock (_gate)
        {
            if (_disposed) return (false, "Host runtime is stopping.");
            if (!_feedById.TryGetValue(notificationId, out var item))
            {
                return (false, "Notification is no longer in feed.");
            }
            if (!isMarkRead && !item.CanDismiss)
            {
                return (false, "Ongoing notifications cannot be dismissed.");
            }
            if (item.DismissState is NotificationDismissState.PendingAck or NotificationDismissState.AwaitingRemoval)
            {
                return (false, "Action is already in progress for this notification.");
            }
            if (!_enabledDevices.Contains(item.DeviceId))
            {
                return (false, "Notification mirroring is disabled for this device.");
            }
            if (!_peers.TryGetValue(item.DeviceId, out var peer) || !peer.IsConnected || !peer.Supported)
            {
                return (false, "Phone is not currently connected with notifications support.");
            }

            deviceId = item.DeviceId;
            sessionId = peer.SessionId;
            notificationKey = item.NotificationKey;

            var env = new ProtocolEnvelope(
                V: ProtocolNegotiator.CurrentProtocolVersion,
                Type: messageType,
                Id: envelopeId,
                TimestampUtc: _now(),
                Payload: JsonSerializer.SerializeToElement(new NotificationDismissPayload(notificationKey), ProtocolJson.Options));

            var serialized = ProtocolEnvelopeSerializer.SerializeAndValidate(env);
            if (!serialized.IsValid || serialized.RawJson is null)
            {
                return (false, serialized.ErrorMessage ?? "Failed to serialize notification request.");
            }

            rawJson = serialized.RawJson;
            var now = _now();
            _pendingDismissChunks[envelopeId] = new PendingDismissChunk(
                envelopeId,
                deviceId,
                sessionId,
                [notificationKey],
                now.Add(DismissAckTimeout),
                isMarkRead);

            _feedById[notificationId] = item with
            {
                DismissState = NotificationDismissState.PendingAck,
                DismissFailureReason = null,
                AwaitingRemovalDeadlineUtc = null,
                PendingAction = pendingAction
            };
            snapshotAfterQueue = BuildSnapshotLocked();
        }

        RaiseNotificationsUpdated(snapshotAfterQueue);

        if (TrySendSerializedEnvelope(deviceId, sessionId, rawJson))
        {
            return (true, null);
        }

        NotificationFeedSnapshot? snapshotOnFail = null;
        lock (_gate)
        {
            _pendingDismissChunks.Remove(envelopeId);
            if (_feedById.TryGetValue(notificationId, out var current) &&
                current.DismissState == NotificationDismissState.PendingAck)
            {
                _feedById[notificationId] = current with
                {
                    DismissState = NotificationDismissState.Failed,
                    DismissFailureReason = isMarkRead
                        ? "Failed to send mark-as-read request to phone."
                        : "Failed to send dismiss request to phone.",
                    PendingAction = null
                };
                snapshotOnFail = BuildSnapshotLocked();
            }
        }

        if (snapshotOnFail is not null) RaiseNotificationsUpdated(snapshotOnFail);
        return (false, isMarkRead ? "Failed to send mark-as-read request to phone." : "Failed to send dismiss request to phone.");
    }

    public (int QueuedCount, int ChunkCount, string? ErrorMessage) DismissAll(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return (0, 0, "Device is required.");
        }

        string sessionId;
        List<PackedNotificationBatch<string>> batches;
        NotificationFeedSnapshot snapshotAfterQueue;

        lock (_gate)
        {
            if (_disposed) return (0, 0, "Host runtime is stopping.");
            if (!_enabledDevices.Contains(deviceId))
            {
                return (0, 0, "Notification mirroring is disabled for this device.");
            }
            if (!_peers.TryGetValue(deviceId, out var peer) || !peer.IsConnected || !peer.Supported)
            {
                return (0, 0, "Phone is not currently connected with notifications support.");
            }

            var keys = _feedById.Values
                .Where(item => string.Equals(item.DeviceId, deviceId, StringComparison.Ordinal) && item.CanDismiss)
                .Select(item => item.NotificationKey)
                .ToList();

            if (keys.Count == 0)
            {
                return (0, 0, null);
            }

            var now = _now();
            if (!ProtocolEnvelopeSerializer.TryPackBatches(
                    keys,
                    NotificationProtocolBounds.MaxDismissBatchSize,
                    (envId, chunk) => new ProtocolEnvelope(
                        V: ProtocolNegotiator.CurrentProtocolVersion,
                        Type: MessageTypes.NotificationDismissAll,
                        Id: envId,
                        TimestampUtc: now,
                        Payload: JsonSerializer.SerializeToElement(new NotificationDismissAllPayload(chunk), ProtocolJson.Options)),
                    out batches,
                    out var packError))
            {
                return (0, 0, packError ?? "Failed to pack notification.dismiss_all batches.");
            }

            sessionId = peer.SessionId;
            var ackDeadline = now.Add(DismissAckTimeout);
            foreach (var batch in batches)
            {
                _pendingDismissChunks[batch.EnvelopeId] = new PendingDismissChunk(
                    batch.EnvelopeId,
                    deviceId,
                    sessionId,
                    batch.Items,
                    ackDeadline);

                foreach (var key in batch.Items)
                {
                    var id = MakeItemId(deviceId, key);
                    if (_feedById.TryGetValue(id, out var existing))
                    {
                        _feedById[id] = existing with
                        {
                            DismissState = NotificationDismissState.PendingAck,
                            DismissFailureReason = null,
                            AwaitingRemovalDeadlineUtc = null
                        };
                    }
                }
            }

            snapshotAfterQueue = BuildSnapshotLocked();
        }

        RaiseNotificationsUpdated(snapshotAfterQueue);

        var failedChunks = new List<PackedNotificationBatch<string>>();
        foreach (var batch in batches)
        {
            if (!TrySendSerializedEnvelope(deviceId, sessionId, batch.RawJson))
            {
                failedChunks.Add(batch);
            }
        }

        if (failedChunks.Count > 0)
        {
            NotificationFeedSnapshot? failSnapshot = null;
            lock (_gate)
            {
                foreach (var batch in failedChunks)
                {
                    _pendingDismissChunks.Remove(batch.EnvelopeId);
                    foreach (var key in batch.Items)
                    {
                        var id = MakeItemId(deviceId, key);
                        if (_feedById.TryGetValue(id, out var existing) &&
                            existing.DismissState == NotificationDismissState.PendingAck)
                        {
                            _feedById[id] = existing with
                            {
                                DismissState = NotificationDismissState.Failed,
                                DismissFailureReason = "Failed to send batch dismiss chunk."
                            };
                        }
                    }
                }
                failSnapshot = BuildSnapshotLocked();
            }
            RaiseNotificationsUpdated(failSnapshot);
            return (batches.Sum(b => b.Items.Count) - failedChunks.Sum(b => b.Items.Count), batches.Count - failedChunks.Count, "One or more dismiss_all chunks failed to send.");
        }

        return (batches.Sum(b => b.Items.Count), batches.Count, null);
    }

    public bool HandleIncomingControlMessage(
        string deviceId,
        string sessionId,
        string messageType,
        string? envelopeId,
        string? replyTo,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid)
        {
            RecordValidationFailure(deviceId, messageType, sizeCheck.ErrorMessage ?? "Envelope exceeds maximum size.");
            return false;
        }

        NotificationFeedSnapshot? snapshotToPublish = null;
        List<NotificationAlertEvent> alertsToEmit = [];
        string? snapshotRequestRaw = null;
        string? snapshotRequestSessionId = null;
        var accepted = false;

        lock (_gate)
        {
            if (_disposed) return false;
            if (!_peers.TryGetValue(deviceId, out var peer) ||
                !string.Equals(peer.SessionId, sessionId, StringComparison.Ordinal) ||
                !peer.Supported)
            {
                return false;
            }

            switch (messageType)
            {
                case MessageTypes.NotificationStatus:
                    accepted = HandleStatusLocked(deviceId, peer, payload, out snapshotToPublish, out snapshotRequestRaw, out snapshotRequestSessionId);
                    break;
                case MessageTypes.NotificationPost:
                    accepted = HandlePostLocked(deviceId, peer, payload, alertsToEmit, out snapshotToPublish);
                    break;
                case MessageTypes.NotificationRemove:
                    accepted = HandleRemoveLocked(deviceId, peer, payload, out snapshotToPublish);
                    break;
                case MessageTypes.NotificationSync:
                    accepted = HandleSyncLocked(deviceId, peer, payload, alertsToEmit, out snapshotToPublish);
                    break;
                case MessageTypes.NotificationDismissAck:
                    accepted = HandleKeyActionAckLocked(deviceId, peer, replyTo, payload, isMarkRead: false, out snapshotToPublish);
                    break;
                case MessageTypes.NotificationMarkReadAck:
                    accepted = HandleKeyActionAckLocked(deviceId, peer, replyTo, payload, isMarkRead: true, out snapshotToPublish);
                    break;
                case MessageTypes.NotificationReplyAck:
                    accepted = HandleReplyAckLocked(deviceId, peer, replyTo, payload, out snapshotToPublish);
                    break;
                default:
                    return false;
            }
        }

        if (snapshotRequestSessionId is not null && snapshotRequestRaw is not null)
        {
            TrySendSerializedEnvelope(deviceId, snapshotRequestSessionId, snapshotRequestRaw);
        }

        if (snapshotToPublish is not null)
        {
            RaiseNotificationsUpdated(snapshotToPublish);
        }

        foreach (var alert in alertsToEmit)
        {
            RaiseAlertRequested(alert);
        }

        return accepted;
    }

    public void RunMaintenanceTick()
    {
        NotificationFeedSnapshot? snapshot = null;

        lock (_gate)
        {
            if (_disposed) return;
            var now = _now();
            var changed = false;

            // 1. Ack timeout (10s) for pending dismiss chunks.
            var expiredChunkIds = _pendingDismissChunks.Values
                .Where(c => now >= c.AckDeadlineUtc)
                .Select(c => c.EnvelopeId)
                .ToList();
            foreach (var chunkId in expiredChunkIds)
            {
                if (!_pendingDismissChunks.Remove(chunkId, out var chunk)) continue;
                foreach (var key in chunk.RemainingKeys)
                {
                    var id = MakeItemId(chunk.DeviceId, key);
                    if (_feedById.TryGetValue(id, out var existing) &&
                        existing.DismissState == NotificationDismissState.PendingAck)
                    {
                        _feedById[id] = existing with
                        {
                            DismissState = NotificationDismissState.Failed,
                            DismissFailureReason = "Timed out waiting for phone acknowledgement.",
                            PendingAction = null
                        };
                        changed = true;
                    }
                }
            }

            // 1b. Ack timeout (10s) for pending replies.
            var expiredReplyIds = _pendingReplies.Values
                .Where(r => now >= r.AckDeadlineUtc)
                .Select(r => r.EnvelopeId)
                .ToList();
            foreach (var reqId in expiredReplyIds)
            {
                if (!_pendingReplies.Remove(reqId, out var pendingReply)) continue;
                if (_feedById.TryGetValue(pendingReply.NotificationId, out var existing) &&
                    existing.IsReplyPending)
                {
                    _feedById[pendingReply.NotificationId] = existing with
                    {
                        IsReplyPending = false,
                        IsReplyFailed = true,
                        ReplyStatusText = "Timed out waiting for phone reply confirmation."
                    };
                    changed = true;
                }
            }

            // 2. Removal timeout (8s) for accepted dismissals.
            foreach (var (id, item) in _feedById.ToList())
            {
                if (item.DismissState == NotificationDismissState.AwaitingRemoval &&
                    item.AwaitingRemovalDeadlineUtc is { } deadline &&
                    now >= deadline)
                {
                    _feedById[id] = item with
                    {
                        DismissState = NotificationDismissState.Failed,
                        DismissFailureReason = string.Equals(item.PendingAction, "mark_read", StringComparison.Ordinal)
                            ? "Phone did not confirm mark as read."
                            : "Phone did not confirm notification removal.",
                        AwaitingRemovalDeadlineUtc = null,
                        PendingAction = null
                    };
                    changed = true;
                }
            }

            // 3. Incomplete snapshot sync timeout (15s).
            foreach (var peer in _peers.Values)
            {
                if (peer.PendingSnapshot is { } pending &&
                    now >= pending.StartedAtUtc.Add(SnapshotSyncTimeout))
                {
                    DiscardPendingSnapshotLocked(peer, "snapshot_timeout");
                    changed = true;
                }
            }

            // 4. 24-hour notification TTL and 15-minute offline retention grace.
            var toDelete = new List<string>();
            foreach (var (id, item) in _feedById)
            {
                if (now >= item.ReceivedAtUtc.Add(NotificationTtl))
                {
                    toDelete.Add(id);
                    continue;
                }

                if (_peers.TryGetValue(item.DeviceId, out var peer) &&
                    !peer.IsConnected &&
                    peer.DisconnectedAtUtc is { } disconnectedAt &&
                    now >= disconnectedAt.Add(OfflineRetentionGrace))
                {
                    toDelete.Add(id);
                }
            }

            foreach (var id in toDelete)
            {
                if (_feedById.Remove(id, out var removed))
                {
                    RemoveKeyFromPendingChunksLocked(removed.DeviceId, removed.NotificationKey);
                    changed = true;
                }
            }

            if (changed)
            {
                snapshot = BuildSnapshotLocked();
            }
        }

        if (snapshot is not null)
        {
            RaiseNotificationsUpdated(snapshot);
        }
    }

    private bool HandleStatusLocked(
        string deviceId,
        PeerSession peer,
        JsonElement? payload,
        out NotificationFeedSnapshot? snapshot,
        out string? snapshotRequestRaw,
        out string? snapshotRequestSessionId)
    {
        snapshot = null;
        snapshotRequestRaw = null;
        snapshotRequestSessionId = null;

        NotificationStatusPayload? statusPayload;
        try
        {
            statusPayload = payload?.Deserialize<NotificationStatusPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            _lastError = "Malformed notification.status JSON.";
            return false;
        }

        var check = NotificationProtocolValidator.ValidateStatus(statusPayload);
        if (!check.IsValid || statusPayload is null)
        {
            _lastError = check.ErrorMessage;
            _log?.Invoke($"[Notifications] Rejected status from {ProtocolValidator.SanitizeForLog(deviceId, 32)}: {check.ErrorCode}");
            return false;
        }

        if (!TryValidateSequence(peer, statusPayload.SequenceNumber, MessageTypes.NotificationStatus, deviceId))
        {
            return false;
        }

        NotificationProtocolValidator.TryParseStrictUtcTimestamp(statusPayload.UpdatedAtUtc, out var updatedAtUtc);
        var wasDisabled = string.Equals(peer.RemoteStatus, NotificationMirrorStatuses.Disabled, StringComparison.Ordinal);
        var hideContentChanged = peer.HideContentOnAndroid != statusPayload.HideContent;

        var statusChanged = !string.Equals(peer.RemoteStatus, statusPayload.Status, StringComparison.Ordinal) ||
                            peer.ListenerBound != statusPayload.ListenerBound ||
                            peer.PermissionGranted != statusPayload.PermissionGranted ||
                            peer.RemoteMirroringEnabled != statusPayload.MirroringEnabled ||
                            peer.RemotePaused != statusPayload.Paused ||
                            hideContentChanged;

        peer.RemoteStatus = statusPayload.Status;
        peer.ListenerBound = statusPayload.ListenerBound;
        peer.PermissionGranted = statusPayload.PermissionGranted;
        peer.RemoteMirroringEnabled = statusPayload.MirroringEnabled;
        peer.RemotePaused = statusPayload.Paused;
        peer.HideContentOnAndroid = statusPayload.HideContent;
        peer.UpdatedAtUtc = updatedAtUtc;

        if (statusChanged)
        {
            _log?.Invoke($"[Notifications] Status for {ProtocolValidator.SanitizeForLog(deviceId, 32)}: {statusPayload.Status} (bound={statusPayload.ListenerBound}, perm={statusPayload.PermissionGranted}, enabled={statusPayload.MirroringEnabled}, paused={statusPayload.Paused}).");
        }

        if (!statusPayload.MirroringEnabled && !wasDisabled)
        {
            DiscardPendingSnapshotLocked(peer, "remote_disabled");
            RemoveDeviceNotificationsLocked(deviceId);
            CancelPendingDismissChunksForDeviceLocked(deviceId, markCardsFailed: true, failureReason: "Notification mirroring was disabled on phone.");
        }
        else if (!string.Equals(statusPayload.Status, NotificationMirrorStatuses.Connected, StringComparison.Ordinal))
        {
            DiscardPendingSnapshotLocked(peer, $"remote_status_{statusPayload.Status}");
        }

        if (CanRequestSnapshotLocked(deviceId, peer) && (peer.PendingSnapshot is null || hideContentChanged))
        {
            snapshotRequestSessionId = peer.SessionId;
            snapshotRequestRaw = BuildRequestSnapshotJson();
        }

        peer.LastSequence = statusPayload.SequenceNumber;
        snapshot = BuildSnapshotLocked();
        return true;
    }

    private bool HandlePostLocked(
        string deviceId,
        PeerSession peer,
        JsonElement? payload,
        List<NotificationAlertEvent> alertsToEmit,
        out NotificationFeedSnapshot? snapshot)
    {
        snapshot = null;

        NotificationPostPayload? post;
        try
        {
            post = payload?.Deserialize<NotificationPostPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            _lastError = "Malformed notification.post JSON.";
            return false;
        }

        var check = NotificationProtocolValidator.ValidatePost(post);
        if (!check.IsValid || post is null)
        {
            _lastError = check.ErrorMessage;
            _log?.Invoke($"[Notifications] Rejected post from {ProtocolValidator.SanitizeForLog(deviceId, 32)}: {check.ErrorMessage}");
            return false;
        }

        if (!TryValidateSequence(peer, post.SequenceNumber, MessageTypes.NotificationPost, deviceId))
        {
            return false;
        }

        NotificationProtocolValidator.TryParseStrictUtcTimestamp(post.PostedAtUtc, out var postedAtUtc);

        if (post.IsSnapshot)
        {
            var syncId = post.SyncId!;
            if (_windowsPaused || peer.DiscardedSyncIds.Contains(syncId))
            {
                peer.LastSequence = post.SequenceNumber;
                return true;
            }

            if (peer.PendingSnapshot is not { } pending ||
                !string.Equals(pending.SyncId, syncId, StringComparison.Ordinal))
            {
                _log?.Invoke($"[Notifications] Ignored unexpected snapshot post for unknown syncId.");
                return false;
            }

            if (pending.BufferedItems.Count >= pending.ExpectedItemCount ||
                pending.BufferedItems.ContainsKey(post.NotificationKey))
            {
                DiscardPendingSnapshotLocked(peer, "snapshot_post_overflow_or_duplicate");
                peer.LastSequence = post.SequenceNumber;
                _log?.Invoke($"[Notifications] Discarded snapshot due to overflow or duplicate key.");
                return true;
            }

            var item = new MirroredNotificationItem(
                Id: MakeItemId(deviceId, post.NotificationKey),
                DeviceId: deviceId,
                NotificationKey: post.NotificationKey,
                PackageName: post.PackageName,
                AppName: post.AppName,
                Title: post.Title,
                Text: post.Text,
                SubText: post.SubText,
                PostedAtUtc: postedAtUtc,
                ReceivedAtUtc: _now(),
                CanDismiss: post.CanDismiss,
                ContentHash: post.ContentHash,
                SequenceNumber: post.SequenceNumber,
                CanReply: post.CanReply,
                ReplyActionLabel: post.ReplyActionLabel);

            pending.BufferedItems[post.NotificationKey] = item;
            peer.LastSequence = post.SequenceNumber;
            return true;
        }

        // Live notification post
        if (_windowsPaused || !_enabledDevices.Contains(deviceId))
        {
            peer.LastSequence = post.SequenceNumber;
            return true;
        }

        if (peer.PendingSnapshot is { } activeSnapshot)
        {
            if (post.SequenceNumber <= activeSnapshot.BeginSequence)
            {
                DiscardPendingSnapshotLocked(peer, "out_of_order_live_during_snapshot");
                peer.LastSequence = post.SequenceNumber;
                ApplyLivePostLocked(deviceId, post, postedAtUtc, alertsToEmit);
                snapshot = BuildSnapshotLocked();
                return true;
            }

            if (activeSnapshot.LiveEventsDuringSync.Count >= 500)
            {
                DiscardPendingSnapshotLocked(peer, "live_event_buffer_overflow");
                peer.LastSequence = post.SequenceNumber;
                ApplyLivePostLocked(deviceId, post, postedAtUtc, alertsToEmit);
                snapshot = BuildSnapshotLocked();
                return true;
            }

            activeSnapshot.LiveEventsDuringSync.Add(new PendingLivePost(post, postedAtUtc, post.SequenceNumber));
            peer.LastSequence = post.SequenceNumber;
            return true;
        }

        ApplyLivePostLocked(deviceId, post, postedAtUtc, alertsToEmit);
        peer.LastSequence = post.SequenceNumber;
        _log?.Invoke($"[Notifications] Received live notification post seq={post.SequenceNumber} from {ProtocolValidator.SanitizeForLog(deviceId, 32)} (total={_feedById.Count}).");
        snapshot = BuildSnapshotLocked();
        return true;
    }

    private bool HandleRemoveLocked(
        string deviceId,
        PeerSession peer,
        JsonElement? payload,
        out NotificationFeedSnapshot? snapshot)
    {
        snapshot = null;

        NotificationRemovePayload? remove;
        try
        {
            remove = payload?.Deserialize<NotificationRemovePayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            _lastError = "Malformed notification.remove JSON.";
            return false;
        }

        var check = NotificationProtocolValidator.ValidateRemove(remove);
        if (!check.IsValid || remove is null)
        {
            _lastError = check.ErrorMessage;
            _log?.Invoke($"[Notifications] Rejected remove from {ProtocolValidator.SanitizeForLog(deviceId, 32)}: {check.ErrorMessage}");
            return false;
        }

        if (!TryValidateSequence(peer, remove.SequenceNumber, MessageTypes.NotificationRemove, deviceId))
        {
            return false;
        }

        if (peer.PendingSnapshot is { } pending && remove.SequenceNumber > pending.BeginSequence && !_windowsPaused)
        {
            if (pending.LiveEventsDuringSync.Count >= 500)
            {
                DiscardPendingSnapshotLocked(peer, "live_event_buffer_overflow");
            }
            else
            {
                pending.LiveEventsDuringSync.Add(new PendingLiveRemove(remove.NotificationKeys, remove.SequenceNumber));
            }
        }

        // Apply removals immediately so concurrent snapshot failure/timeout or removal-before-ack races never lose a removal.
        var changed = ApplyRemoveKeysLocked(deviceId, remove.NotificationKeys);
        peer.LastSequence = remove.SequenceNumber;
        if (changed)
        {
            snapshot = BuildSnapshotLocked();
        }
        return true;
    }

    private bool HandleSyncLocked(
        string deviceId,
        PeerSession peer,
        JsonElement? payload,
        List<NotificationAlertEvent> alertsToEmit,
        out NotificationFeedSnapshot? snapshot)
    {
        snapshot = null;

        NotificationSyncPayload? sync;
        try
        {
            sync = payload?.Deserialize<NotificationSyncPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            _lastError = "Malformed notification.sync JSON.";
            return false;
        }

        var check = NotificationProtocolValidator.ValidateSync(sync);
        if (!check.IsValid || sync is null)
        {
            _lastError = check.ErrorMessage;
            _log?.Invoke($"[Notifications] Rejected sync frame from {ProtocolValidator.SanitizeForLog(deviceId, 32)}: {check.ErrorMessage}");
            return false;
        }

        if (!string.Equals(sync.Action, NotificationSyncActions.Snapshot, StringComparison.Ordinal))
        {
            // Android does not issue request_snapshot to Windows.
            return false;
        }

        var seq = sync.SequenceNumber!.Value;
        var syncId = sync.SyncId!;
        if (!TryValidateSequence(peer, seq, MessageTypes.NotificationSync, deviceId))
        {
            return false;
        }

        if (_windowsPaused || !_enabledDevices.Contains(deviceId) || peer.DiscardedSyncIds.Contains(syncId))
        {
            if (string.Equals(sync.Stage, NotificationSyncStages.Begin, StringComparison.Ordinal))
            {
                RecordDiscardedSyncIdLocked(peer, syncId);
            }
            peer.LastSequence = seq;
            return true;
        }

        switch (sync.Stage)
        {
            case NotificationSyncStages.Begin:
                if (peer.PendingSnapshot is not null)
                {
                    DiscardPendingSnapshotLocked(peer, "superseded_by_new_snapshot");
                }
                peer.PendingSnapshot = new PendingSnapshotBuffer(
                    syncId: syncId,
                    beginSequence: seq,
                    expectedItemCount: sync.ExpectedItemCount!.Value,
                    totalSnapshotKeys: sync.TotalSnapshotKeys!.Value,
                    totalManifestChunks: sync.TotalManifestChunks!.Value,
                    truncatedBeyondCap: sync.TruncatedBeyondCap ?? false,
                    startedAtUtc: _now());
                peer.LastSequence = seq;
                return true;

            case NotificationSyncStages.ManifestChunk:
                if (peer.PendingSnapshot is not { } chunkPending ||
                    !string.Equals(chunkPending.SyncId, syncId, StringComparison.Ordinal))
                {
                    return false;
                }

                var chunkIdx = sync.ChunkIndex!.Value;
                if (sync.TotalManifestChunks!.Value != chunkPending.TotalManifestChunks ||
                    chunkIdx >= chunkPending.TotalManifestChunks ||
                    chunkPending.ManifestChunks.ContainsKey(chunkIdx))
                {
                    DiscardPendingSnapshotLocked(peer, "conflicting_or_duplicate_manifest_chunk");
                    peer.LastSequence = seq;
                    return true;
                }

                foreach (var key in sync.SnapshotKeys!)
                {
                    if (!chunkPending.UniqueManifestKeys.Add(key))
                    {
                        DiscardPendingSnapshotLocked(peer, "duplicate_manifest_key");
                        peer.LastSequence = seq;
                        return true;
                    }
                }

                chunkPending.ManifestChunks[chunkIdx] = sync.SnapshotKeys.ToList();
                peer.LastSequence = seq;
                return true;

            case NotificationSyncStages.End:
                if (peer.PendingSnapshot is not { } endPending ||
                    !string.Equals(endPending.SyncId, syncId, StringComparison.Ordinal))
                {
                    return false;
                }

                if (!ValidateCompleteSnapshotBuffer(endPending, sync))
                {
                    DiscardPendingSnapshotLocked(peer, "incomplete_or_mismatched_snapshot");
                    peer.LastSequence = seq;
                    _log?.Invoke($"[Notifications] Discarded invalid snapshot {syncId[..Math.Min(8, syncId.Length)]} for {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
                    return true;
                }

                CommitSnapshotAtomicallyLocked(deviceId, peer, endPending, alertsToEmit);
                peer.PendingSnapshot = null;
                peer.LastSequence = seq;
                snapshot = BuildSnapshotLocked();
                return true;

            case NotificationSyncStages.Abort:
                if (peer.PendingSnapshot is { } abortPending &&
                    string.Equals(abortPending.SyncId, syncId, StringComparison.Ordinal))
                {
                    var bufferedLive = abortPending.LiveEventsDuringSync.ToList();
                    DiscardPendingSnapshotLocked(peer, sync.Reason ?? "remote_aborted");
                    ReplayLiveEventsLocked(deviceId, bufferedLive, alertsToEmit);
                    peer.LastSequence = seq;
                    snapshot = BuildSnapshotLocked();
                    return true;
                }
                if (peer.DiscardedSyncIds.Contains(syncId))
                {
                    peer.LastSequence = seq;
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private bool HandleKeyActionAckLocked(
        string deviceId,
        PeerSession peer,
        string? replyTo,
        JsonElement? payload,
        bool isMarkRead,
        out NotificationFeedSnapshot? snapshot)
    {
        snapshot = null;
        var msgType = isMarkRead ? MessageTypes.NotificationMarkReadAck : MessageTypes.NotificationDismissAck;

        NotificationDismissAckPayload? ack;
        try
        {
            ack = payload?.Deserialize<NotificationDismissAckPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            _lastError = $"Malformed {msgType} JSON.";
            return false;
        }

        var check = isMarkRead
            ? NotificationProtocolValidator.ValidateMarkReadAck(ack, replyTo)
            : NotificationProtocolValidator.ValidateDismissAck(ack, replyTo);
        if (!check.IsValid || ack is null || replyTo is null)
        {
            _lastError = check.ErrorMessage;
            return false;
        }

        if (!TryValidateSequence(peer, ack.SequenceNumber, msgType, deviceId))
        {
            return false;
        }

        // Reject unknown, mismatched action type, duplicate/already-settled, or cross-session acknowledgements cleanly.
        if (!_pendingDismissChunks.TryGetValue(replyTo, out var chunk) ||
            chunk.IsMarkRead != isMarkRead ||
            !string.Equals(chunk.DeviceId, deviceId, StringComparison.Ordinal) ||
            !string.Equals(chunk.SessionId, peer.SessionId, StringComparison.Ordinal))
        {
            peer.LastSequence = ack.SequenceNumber;
            _log?.Invoke($"[Notifications] Ignored stale/cross-session {msgType} replyTo={ProtocolValidator.SanitizeForLog(replyTo, 16)}.");
            return true;
        }

        var now = _now();
        var removalDeadline = now.Add(DismissRemovalTimeout);
        var changed = false;

        foreach (var item in ack.Results)
        {
            if (!chunk.AllowedKeys.Contains(item.NotificationKey) ||
                !chunk.RemainingKeys.Remove(item.NotificationKey))
            {
                continue;
            }

            var id = MakeItemId(deviceId, item.NotificationKey);
            if (!_feedById.TryGetValue(id, out var existing))
            {
                // Removal arrived before acknowledgement: removal wins.
                continue;
            }

            if (existing.DismissState != NotificationDismissState.PendingAck)
            {
                // Timeout already transitioned state to Failed or another result settled it; never revive.
                continue;
            }

            switch (item.Status)
            {
                case NotificationDismissAckStatuses.Accepted:
                    _feedById[id] = existing with
                    {
                        DismissState = NotificationDismissState.AwaitingRemoval,
                        DismissFailureReason = null,
                        AwaitingRemovalDeadlineUtc = removalDeadline
                    };
                    changed = true;
                    break;

                case NotificationDismissAckStatuses.NotFound:
                    _feedById.Remove(id);
                    changed = true;
                    break;

                case NotificationDismissAckStatuses.NotClearable:
                    _feedById[id] = existing with
                    {
                        CanDismiss = false,
                        DismissState = NotificationDismissState.Failed,
                        DismissFailureReason = item.Reason ?? "Ongoing notifications cannot be dismissed.",
                        AwaitingRemovalDeadlineUtc = null,
                        PendingAction = null
                    };
                    changed = true;
                    break;

                default:
                    _feedById[id] = existing with
                    {
                        DismissState = NotificationDismissState.Failed,
                        DismissFailureReason = item.Reason ?? FormatAckFailureReason(item.Status, isMarkRead),
                        AwaitingRemovalDeadlineUtc = null,
                        PendingAction = null
                    };
                    changed = true;
                    break;
            }
        }

        if (chunk.RemainingKeys.Count == 0)
        {
            _pendingDismissChunks.Remove(replyTo);
        }

        peer.LastSequence = ack.SequenceNumber;
        if (changed)
        {
            snapshot = BuildSnapshotLocked();
        }
        return true;
    }

    private bool HandleReplyAckLocked(
        string deviceId,
        PeerSession peer,
        string? replyTo,
        JsonElement? payload,
        out NotificationFeedSnapshot? snapshot)
    {
        snapshot = null;

        NotificationReplyAckPayload? ack;
        try
        {
            ack = payload?.Deserialize<NotificationReplyAckPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            _lastError = "Malformed notification.reply.ack JSON.";
            return false;
        }

        var check = NotificationProtocolValidator.ValidateReplyAck(ack, replyTo);
        if (!check.IsValid || ack is null || replyTo is null)
        {
            _lastError = check.ErrorMessage;
            return false;
        }

        if (!TryValidateSequence(peer, ack.SequenceNumber, MessageTypes.NotificationReplyAck, deviceId))
        {
            return false;
        }

        if (!_pendingReplies.TryGetValue(replyTo, out var pending) ||
            !string.Equals(pending.DeviceId, deviceId, StringComparison.Ordinal) ||
            !string.Equals(pending.SessionId, peer.SessionId, StringComparison.Ordinal) ||
            !string.Equals(pending.NotificationKey, ack.NotificationKey, StringComparison.Ordinal))
        {
            peer.LastSequence = ack.SequenceNumber;
            _log?.Invoke($"[Notifications] Ignored stale/cross-session notification.reply.ack replyTo={ProtocolValidator.SanitizeForLog(replyTo, 16)}.");
            return true;
        }

        _pendingReplies.Remove(replyTo);
        peer.LastSequence = ack.SequenceNumber;

        if (_feedById.TryGetValue(pending.NotificationId, out var existing) && existing.IsReplyPending)
        {
            var sentOk = string.Equals(ack.Status, NotificationReplyAckStatuses.Sent, StringComparison.Ordinal);
            _feedById[pending.NotificationId] = existing with
            {
                CanReply = sentOk ? existing.CanReply : (ack.Status != NotificationReplyAckStatuses.NotReplyable && existing.CanReply),
                IsReplyPending = false,
                IsReplyFailed = !sentOk,
                ReplyStatusText = sentOk ? "Reply sent" : (ack.Reason ?? FormatReplyAckFailureReason(ack.Status))
            };
            snapshot = BuildSnapshotLocked();
        }

        return true;
    }

    private static bool ValidateCompleteSnapshotBuffer(PendingSnapshotBuffer pending, NotificationSyncPayload end)
    {
        if (end.TotalSnapshotKeys != pending.TotalSnapshotKeys ||
            end.ExpectedItemCount != pending.TotalSnapshotKeys ||
            end.SentItemCount != pending.TotalSnapshotKeys ||
            (end.TotalManifestChunks is not null && end.TotalManifestChunks.Value != pending.TotalManifestChunks))
        {
            return false;
        }

        if (pending.TotalSnapshotKeys == 0)
        {
            return pending.TotalManifestChunks == 0 &&
                   pending.ManifestChunks.Count == 0 &&
                   pending.UniqueManifestKeys.Count == 0 &&
                   pending.BufferedItems.Count == 0;
        }

        if (pending.ManifestChunks.Count != pending.TotalManifestChunks ||
            pending.UniqueManifestKeys.Count != pending.TotalSnapshotKeys ||
            pending.BufferedItems.Count != pending.TotalSnapshotKeys)
        {
            return false;
        }

        for (var idx = 0; idx < pending.TotalManifestChunks; idx++)
        {
            if (!pending.ManifestChunks.ContainsKey(idx))
            {
                return false;
            }
        }

        return pending.UniqueManifestKeys.SetEquals(pending.BufferedItems.Keys);
    }

    private void CommitSnapshotAtomicallyLocked(
        string deviceId,
        PeerSession peer,
        PendingSnapshotBuffer pending,
        List<NotificationAlertEvent> alertsToEmit)
    {
        var oldItemsByKey = _feedById.Values
            .Where(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal))
            .ToDictionary(x => x.NotificationKey, StringComparer.Ordinal);

        RemoveDeviceNotificationsLocked(deviceId);
        foreach (var (key, item) in pending.BufferedItems)
        {
            var id = item.Id;
            if (oldItemsByKey.TryGetValue(key, out var previous))
            {
                var updated = item;
                if (item.CanDismiss &&
                    previous.DismissState is NotificationDismissState.PendingAck or NotificationDismissState.AwaitingRemoval or NotificationDismissState.Failed)
                {
                    updated = updated with
                    {
                        DismissState = previous.DismissState,
                        DismissFailureReason = previous.DismissFailureReason,
                        AwaitingRemovalDeadlineUtc = previous.AwaitingRemovalDeadlineUtc
                    };
                }
                else if (!item.CanDismiss)
                {
                    RemoveKeyFromPendingChunksLocked(deviceId, key);
                }
                if (item.CanReply && previous.IsReplyPending)
                {
                    updated = updated with
                    {
                        IsReplyPending = true,
                        IsReplyFailed = false,
                        ReplyStatusText = previous.ReplyStatusText
                    };
                }
                _feedById[id] = updated;
            }
            else
            {
                _feedById[id] = item;
                if (!item.CanDismiss)
                {
                    RemoveKeyFromPendingChunksLocked(deviceId, key);
                }
            }
        }

        // Remove any pending dismiss keys that are already absent from the snapshot & didn't arrive in live events.
        var snapshotKeys = new HashSet<string>(pending.BufferedItems.Keys, StringComparer.Ordinal);
        foreach (var evt in pending.LiveEventsDuringSync)
        {
            if (evt is PendingLivePost livePost)
            {
                snapshotKeys.Add(livePost.Payload.NotificationKey);
            }
        }
        foreach (var chunk in _pendingDismissChunks.Values.Where(c => string.Equals(c.DeviceId, deviceId, StringComparison.Ordinal)).ToList())
        {
            var vanished = chunk.RemainingKeys.Where(k => !snapshotKeys.Contains(k)).ToList();
            foreach (var k in vanished)
            {
                chunk.RemainingKeys.Remove(k);
            }
            if (chunk.RemainingKeys.Count == 0)
            {
                _pendingDismissChunks.Remove(chunk.EnvelopeId);
            }
        }

        peer.TruncatedBeyondCap = pending.TruncatedBeyondCap;
        ReplayLiveEventsLocked(deviceId, pending.LiveEventsDuringSync, alertsToEmit);
        EnforcePerDeviceCapLocked(deviceId);

        _log?.Invoke($"[Notifications] Committed atomic snapshot of {pending.TotalSnapshotKeys} item(s) for {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
    }

    private void ReplayLiveEventsLocked(
        string deviceId,
        IReadOnlyList<PendingLiveEvent> events,
        List<NotificationAlertEvent> alertsToEmit)
    {
        foreach (var evt in events.OrderBy(e => e.SequenceNumber))
        {
            switch (evt)
            {
                case PendingLivePost postEvt when !_windowsPaused && _enabledDevices.Contains(deviceId):
                    ApplyLivePostLocked(deviceId, postEvt.Payload, postEvt.PostedAtUtc, alertsToEmit);
                    break;
                case PendingLiveRemove remEvt:
                    ApplyRemoveKeysLocked(deviceId, remEvt.NotificationKeys);
                    break;
            }
        }
    }

    private void ApplyLivePostLocked(
        string deviceId,
        NotificationPostPayload post,
        DateTimeOffset postedAtUtc,
        List<NotificationAlertEvent> alertsToEmit)
    {
        var id = MakeItemId(deviceId, post.NotificationKey);
        var hadExisting = _feedById.TryGetValue(id, out var existing);
        var isNewOrContentChanged = !hadExisting || !string.Equals(existing!.ContentHash, post.ContentHash, StringComparison.Ordinal);

        var preserveDismissState = hadExisting && post.CanDismiss;
        _feedById[id] = new MirroredNotificationItem(
            Id: id,
            DeviceId: deviceId,
            NotificationKey: post.NotificationKey,
            PackageName: post.PackageName,
            AppName: post.AppName,
            Title: post.Title,
            Text: post.Text,
            SubText: post.SubText,
            PostedAtUtc: postedAtUtc,
            ReceivedAtUtc: hadExisting ? existing!.ReceivedAtUtc : _now(),
            CanDismiss: post.CanDismiss,
            ContentHash: post.ContentHash,
            SequenceNumber: post.SequenceNumber,
            DismissState: preserveDismissState ? existing!.DismissState : NotificationDismissState.None,
            DismissFailureReason: preserveDismissState ? existing!.DismissFailureReason : null,
            AwaitingRemovalDeadlineUtc: preserveDismissState ? existing!.AwaitingRemovalDeadlineUtc : null,
            PendingAction: preserveDismissState ? existing!.PendingAction : null,
            CanReply: post.CanReply,
            ReplyActionLabel: post.ReplyActionLabel,
            IsReplyPending: hadExisting && post.CanReply && existing!.IsReplyPending,
            IsReplyFailed: hadExisting && post.CanReply && existing!.IsReplyPending ? false : (!isNewOrContentChanged && hadExisting && existing!.IsReplyFailed),
            ReplyStatusText: (hadExisting && post.CanReply && existing!.IsReplyPending)
                ? existing.ReplyStatusText
                : (!isNewOrContentChanged && hadExisting ? existing!.ReplyStatusText : null));
        if (!post.CanDismiss)
        {
            RemoveKeyFromPendingChunksLocked(deviceId, post.NotificationKey);
        }

        EnforcePerDeviceCapLocked(deviceId);

        if (isNewOrContentChanged && !_windowsPaused && _feedById.ContainsKey(id))
        {
            alertsToEmit.Add(new NotificationAlertEvent(
                deviceId,
                post.NotificationKey,
                post.AppName,
                post.Title,
                post.Text,
                postedAtUtc,
                id,
                post.CanDismiss,
                hadExisting,
                post.CanReply,
                post.ReplyActionLabel,
                post.PackageName,
                post.AppIconBase64));
        }
    }

    private bool ApplyRemoveKeysLocked(string deviceId, IReadOnlyList<string> notificationKeys)
    {
        var changed = false;
        foreach (var key in notificationKeys)
        {
            var id = MakeItemId(deviceId, key);
            if (_feedById.Remove(id))
            {
                changed = true;
            }
            RemoveKeyFromPendingChunksLocked(deviceId, key);
        }
        return changed;
    }

    private void RemoveKeyFromPendingChunksLocked(string deviceId, string notificationKey)
    {
        foreach (var chunk in _pendingDismissChunks.Values.ToList())
        {
            if (string.Equals(chunk.DeviceId, deviceId, StringComparison.Ordinal) &&
                chunk.RemainingKeys.Remove(notificationKey) &&
                chunk.RemainingKeys.Count == 0)
            {
                _pendingDismissChunks.Remove(chunk.EnvelopeId);
            }
        }
        foreach (var reply in _pendingReplies.Values.Where(r =>
                     string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal) &&
                     string.Equals(r.NotificationKey, notificationKey, StringComparison.Ordinal)).ToList())
        {
            _pendingReplies.Remove(reply.EnvelopeId);
        }
    }

    private void CancelPendingRepliesForDeviceLocked(
        string deviceId,
        bool markCardsFailed,
        string? failureReason = null)
    {
        foreach (var reply in _pendingReplies.Values
                     .Where(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal))
                     .ToList())
        {
            _pendingReplies.Remove(reply.EnvelopeId);
        }

        if (!markCardsFailed) return;

        foreach (var (id, item) in _feedById.ToList())
        {
            if (string.Equals(item.DeviceId, deviceId, StringComparison.Ordinal) && item.IsReplyPending)
            {
                _feedById[id] = item with
                {
                    IsReplyPending = false,
                    IsReplyFailed = true,
                    ReplyStatusText = failureReason ?? "Disconnected before phone confirmed reply."
                };
            }
        }
    }

    private void EnforcePerDeviceCapLocked(string deviceId)
    {
        var deviceItems = _feedById.Values
            .Where(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal))
            .OrderByDescending(x => x.PostedAtUtc)
            .ThenBy(x => x.NotificationKey, StringComparer.Ordinal)
            .ToList();

        if (deviceItems.Count <= NotificationProtocolBounds.MaxManagedNotificationsPerDevice) return;

        foreach (var evicted in deviceItems.Skip(NotificationProtocolBounds.MaxManagedNotificationsPerDevice))
        {
            _feedById.Remove(evicted.Id);
            RemoveKeyFromPendingChunksLocked(deviceId, evicted.NotificationKey);
        }
    }

    private bool TryValidateSequence(PeerSession peer, long incomingSeq, string msgType, string deviceId)
    {
        if (incomingSeq <= peer.LastSequence)
        {
            _lastError = $"Stale sequence {incomingSeq} <= {peer.LastSequence} for {msgType}.";
            _log?.Invoke($"[Notifications] Rejected {msgType} from {ProtocolValidator.SanitizeForLog(deviceId, 32)}: stale sequence ({incomingSeq} <= {peer.LastSequence}).");
            return false;
        }
        return true;
    }

    private bool CanRequestSnapshotLocked(string deviceId, PeerSession peer) =>
        peer.IsConnected &&
        peer.Supported &&
        _enabledDevices.Contains(deviceId) &&
        !_windowsPaused &&
        string.Equals(peer.RemoteStatus, NotificationMirrorStatuses.Connected, StringComparison.Ordinal);

    private string? BuildRequestSnapshotJson()
    {
        var env = new ProtocolEnvelope(
            V: ProtocolNegotiator.CurrentProtocolVersion,
            Type: MessageTypes.NotificationSync,
            Id: Guid.NewGuid().ToString("N"),
            TimestampUtc: _now(),
            Payload: JsonSerializer.SerializeToElement(
                new NotificationSyncPayload(NotificationSyncActions.RequestSnapshot),
                ProtocolJson.Options));
        var result = ProtocolEnvelopeSerializer.SerializeAndValidate(env);
        return result.IsValid ? result.RawJson : null;
    }

    private string? BuildRequestEnableJson()
    {
        var env = new ProtocolEnvelope(
            V: ProtocolNegotiator.CurrentProtocolVersion,
            Type: MessageTypes.NotificationSync,
            Id: Guid.NewGuid().ToString("N"),
            TimestampUtc: _now(),
            Payload: JsonSerializer.SerializeToElement(
                new NotificationSyncPayload(NotificationSyncActions.RequestEnable),
                ProtocolJson.Options));
        var result = ProtocolEnvelopeSerializer.SerializeAndValidate(env);
        return result.IsValid ? result.RawJson : null;
    }

    private void DiscardPendingSnapshotLocked(PeerSession peer, string reason)
    {
        if (peer.PendingSnapshot is not { } pending) return;
        peer.PendingSnapshot = null;
        RecordDiscardedSyncIdLocked(peer, pending.SyncId);
        _log?.Invoke($"[Notifications] Discarded pending snapshot ({reason}).");
    }

    private void RecordDiscardedSyncIdLocked(PeerSession peer, string syncId)
    {
        if (peer.DiscardedSyncIds.Add(syncId))
        {
            peer.DiscardedSyncOrder.Enqueue(syncId);
            while (peer.DiscardedSyncOrder.Count > MaxDiscardedSyncHistoryPerPeer)
            {
                var oldest = peer.DiscardedSyncOrder.Dequeue();
                peer.DiscardedSyncIds.Remove(oldest);
            }
        }
    }

    private void RemoveDeviceNotificationsLocked(string deviceId)
    {
        var toRemove = _feedById
            .Where(kvp => string.Equals(kvp.Value.DeviceId, deviceId, StringComparison.Ordinal))
            .Select(kvp => kvp.Key)
            .ToList();
        foreach (var id in toRemove)
        {
            _feedById.Remove(id);
        }
    }

    private void CancelPendingDismissChunksForDeviceLocked(
        string deviceId,
        bool markCardsFailed,
        string? failureReason = null)
    {
        foreach (var chunk in _pendingDismissChunks.Values
                     .Where(c => string.Equals(c.DeviceId, deviceId, StringComparison.Ordinal))
                     .ToList())
        {
            _pendingDismissChunks.Remove(chunk.EnvelopeId);
        }

        if (!markCardsFailed) return;

        foreach (var (id, item) in _feedById.ToList())
        {
            if (string.Equals(item.DeviceId, deviceId, StringComparison.Ordinal) &&
                item.DismissState is NotificationDismissState.PendingAck or NotificationDismissState.AwaitingRemoval)
            {
                _feedById[id] = item with
                {
                    DismissState = NotificationDismissState.Failed,
                    DismissFailureReason = failureReason ?? "Disconnected before phone confirmed action.",
                    AwaitingRemovalDeadlineUtc = null,
                    PendingAction = null
                };
            }
        }
    }

    private NotificationFeedSnapshot BuildSnapshotLocked()
    {
        var orderedItems = _feedById.Values
            .OrderByDescending(i => i.PostedAtUtc)
            .ThenBy(i => i.NotificationKey, StringComparer.Ordinal)
            .ToList();

        var statuses = new Dictionary<string, NotificationDeviceStatus>(StringComparer.Ordinal);
        foreach (var (devId, peer) in _peers)
        {
            var effectiveStatus = !peer.IsConnected
                ? "disconnected"
                : !peer.Supported
                    ? "unsupported"
                    : peer.RemoteStatus;
            statuses[devId] = new NotificationDeviceStatus(
                DeviceId: devId,
                Status: effectiveStatus,
                ListenerBound: peer.ListenerBound,
                PermissionGranted: peer.PermissionGranted,
                RemoteMirroringEnabled: peer.RemoteMirroringEnabled,
                RemotePaused: peer.RemotePaused,
                HideContentOnAndroid: peer.HideContentOnAndroid,
                WindowsMirrorEnabled: _enabledDevices.Contains(devId),
                PeerSupportsNotifications: peer.Supported,
                TruncatedBeyondCap: peer.TruncatedBeyondCap,
                UpdatedAtUtc: peer.UpdatedAtUtc,
                DisconnectedAtUtc: peer.DisconnectedAtUtc);
        }

        return new NotificationFeedSnapshot(orderedItems, statuses, _windowsPaused, _lastError);
    }

    private bool TrySendSerializedEnvelope(string deviceId, string sessionId, string rawJson)
    {
        try
        {
            return _sendRawEnvelope(deviceId, sessionId, rawJson);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[Notifications] Failed sending envelope ({ex.GetType().Name}).");
            return false;
        }
    }

    private void RecordValidationFailure(string deviceId, string messageType, string message)
    {
        lock (_gate)
        {
            _lastError = message;
        }
        _log?.Invoke($"[Notifications] Rejected {messageType} from {ProtocolValidator.SanitizeForLog(deviceId, 32)}: {message}");
    }

    private void RaiseNotificationsUpdated(NotificationFeedSnapshot snapshot)
    {
        try { NotificationsUpdated?.Invoke(snapshot); } catch { }
    }

    private void RaiseAlertRequested(NotificationAlertEvent alert)
    {
        try { AlertRequested?.Invoke(alert); } catch { }
    }

    private static string MakeItemId(string deviceId, string notificationKey) => $"{deviceId}::{notificationKey}";

    private static string FormatAckFailureReason(string status, bool isMarkRead = false) => status switch
    {
        NotificationDismissAckStatuses.ListenerDisconnected => "Notification listener disconnected on phone.",
        NotificationDismissAckStatuses.PermissionDenied => "Notification access permission revoked on phone.",
        NotificationDismissAckStatuses.SyncDisabled => "Notification mirroring is disabled on phone.",
        NotificationDismissAckStatuses.Paused => "Notification mirroring is paused on phone.",
        NotificationDismissAckStatuses.NotClearable => "Ongoing notifications cannot be dismissed.",
        _ => isMarkRead ? "Phone failed to mark notification as read." : "Phone failed to dismiss notification."
    };

    private static string FormatReplyAckFailureReason(string status) => status switch
    {
        NotificationReplyAckStatuses.ListenerDisconnected => "Notification listener disconnected on phone.",
        NotificationReplyAckStatuses.PermissionDenied => "Notification access permission revoked on phone.",
        NotificationReplyAckStatuses.SyncDisabled => "Notification mirroring is disabled on phone.",
        NotificationReplyAckStatuses.Paused => "Notification mirroring is paused on phone.",
        NotificationReplyAckStatuses.NotFound => "Notification is no longer active on phone.",
        NotificationReplyAckStatuses.NotReplyable => "This notification does not support quick reply.",
        _ => "Phone failed to send reply."
    };

    public void Dispose()
    {
        NotificationFeedSnapshot? snapshot = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _feedById.Clear();
            _pendingDismissChunks.Clear();
            _pendingReplies.Clear();
            _peers.Clear();
            snapshot = BuildSnapshotLocked();
        }
        try { _maintenanceTimer.Dispose(); } catch { }
        if (snapshot is not null) RaiseNotificationsUpdated(snapshot);
    }
}
