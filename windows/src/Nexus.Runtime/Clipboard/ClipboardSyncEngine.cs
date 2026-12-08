using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Host.Clipboard;

public sealed record ClipboardSyncSnapshot(
    string? LastDirection,
    int LastCharCount,
    string? LastPeerDeviceId,
    DateTimeOffset? LastSyncedAtUtc,
    string? LastStatus,
    bool HasPendingManualCopy = false,
    int PendingCharCount = 0,
    bool PeerSupportsClipboard = true,
    double? LastLatencyMs = null);

public sealed class ClipboardSyncEngine : IDisposable
{
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DuplicateSendWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DuplicateImageWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConflictClockSkewTolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(10);
    private const int MaxSyncsPerWindow = 10;
    private const int MaxRecentSyncIds = 256;

    private sealed class PeerSession(bool sequenced, bool supported, string sessionId)
    {
        public readonly string SessionId = sessionId;
        public readonly bool Sequenced = sequenced;
        public readonly bool Supported = supported;
        public long NextSequence = 1;
        public long LastSequence;
        public readonly Queue<string> ReplayOrder = new();
        public readonly HashSet<string> ReplayIds = new(StringComparer.Ordinal);
        public readonly Queue<DateTimeOffset> Incoming = new();
        public readonly Queue<DateTimeOffset> Outgoing = new();
        public string? LastSentHash;
        public DateTimeOffset LastSentAt;
        public string? LastSentImageHash;
        public DateTimeOffset LastSentImageAt;
    }

    private sealed record PendingCopy(string PeerId, ClipboardSyncPayload Payload, DateTimeOffset ExpiresAt,
        Func<bool> IsCurrent, Func<Func<bool>, bool> Commit);
    private sealed record AwaitingAck(string PeerId, string SyncId, DateTimeOffset SentAt);

    private readonly string _localDeviceId;
    private readonly Func<string, string, string, object, bool> _send;
    private readonly Func<string, bool> _authorized;
    private readonly Func<string, uint?, string?, bool> _write;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly HashSet<string> _enabled = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoSend = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoReceive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeerSession> _peers = new(StringComparer.Ordinal);
    private readonly Timer _pendingTimer;
    private PendingCopy? _pending;
    private AwaitingAck? _awaiting;
    private DateTimeOffset? _lastLocalChange;
    private bool _disposed;
    private ClipboardSyncSnapshot _snapshot = new(null, 0, null, null, null);

    public event Action<ClipboardSyncSnapshot>? ClipboardUpdated;

    public ClipboardSyncEngine(
        string localDeviceId,
        Func<string, string, string, object, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        Func<string, uint?, string?, bool> applyLocalClipboard,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null)
    {
        _localDeviceId = localDeviceId;
        _send = sendControlMessage;
        _authorized = isDeviceAuthorized;
        _write = applyLocalClipboard;
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _pendingTimer = new Timer(_ => ExpirePending());
    }

    public bool IsPaused
    {
        get { lock (_gate) return _paused; }
    }

    private bool _paused;

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_paused == paused) return;
            _paused = paused;
            Update(_snapshot with { LastStatus = paused ? "Clipboard sync paused." : "Clipboard sync resumed." });
        }
    }

    public ClipboardSyncSnapshot CurrentSnapshot
    {
        get { lock (_gate) { ExpirePendingLocked(); return _snapshot; } }
    }

    public bool IsClipboardSyncEnabledForDevice(string id)
    {
        lock (_gate) return _enabled.Contains(id);
    }

    public bool IsAutoSendEnabledForDevice(string id)
    {
        lock (_gate) return _enabled.Contains(id) && _autoSend.Contains(id);
    }

    public bool IsAutoReceiveEnabledForDevice(string id)
    {
        lock (_gate) return _enabled.Contains(id) && _autoReceive.Contains(id);
    }

    public void SetClipboardSyncEnabledForDevice(string id, bool enabled)
    {
        lock (_gate)
        {
            SetFlag(_enabled, id, enabled);
            if (!enabled) ClearOperations(id);
        }
    }

    public void SetAutoSendForDevice(string id, bool enabled)
    {
        lock (_gate) SetFlag(_autoSend, id, enabled);
    }

    public void SetAutoReceiveForDevice(string id, bool enabled)
    {
        lock (_gate)
        {
            SetFlag(_autoReceive, id, enabled);
            if (!enabled && _pending?.PeerId == id) ClearPending("Pending clipboard cleared.");
        }
    }

    private static void SetFlag(HashSet<string> flags, string id, bool enabled)
    {
        if (enabled) flags.Add(id);
        else flags.Remove(id);
    }

    public void RecordLocalChange()
    {
        lock (_gate) _lastLocalChange = _now();
    }

    public void OnPeerConnected(string id, IReadOnlyList<string>? capabilities, string sessionId = "test")
    {
        var sequenced = capabilities?.Contains(Capabilities.ClipboardSyncV1, StringComparer.Ordinal) == true;
        var supported = sequenced || capabilities?.Contains(Capabilities.ClipboardV1, StringComparer.Ordinal) == true;
        lock (_gate)
        {
            if (_disposed || _peers.GetValueOrDefault(id)?.SessionId == sessionId) return;
            ClearOperations(id);
            _peers[id] = new PeerSession(sequenced, supported, sessionId);
            Update(_snapshot with { PeerSupportsClipboard = supported });
        }
    }

    public void OnPeerDisconnected(string id)
    {
        lock (_gate)
        {
            _peers.Remove(id);
            ClearOperations(id);
        }
    }

    public (bool Copied, string StatusMessage) CopyPendingReceivedText()
    {
        lock (_gate)
        {
            ExpirePendingLocked();
            if (_pending is not { } pending) return (false, "No pending received clipboard text.");
            if (!CanReceive(pending.PeerId) || !pending.IsCurrent())
            {
                ClearPending("Pending clipboard cleared.");
                return (false, "The sending device is unavailable.");
            }

            if (!pending.Commit(() => TryWrite(pending.Payload.Text, null, pending.Payload.HtmlText)))
                return (false, "Clipboard is currently unavailable.");

            Applied(pending.PeerId, pending.Payload);
            Ack(pending.PeerId, pending.Payload.SyncId, ClipboardAckStatuses.Applied);
            return (true, $"Copied {pending.Payload.Text.Length} characters.");
        }
    }

    public bool TryClaimImageSend(string peerDeviceId, string? sha256Hex, bool requireAutoSyncEnabled)
    {
        lock (_gate)
        {
            if (_paused || _disposed || !_authorized(peerDeviceId) || !_peers.TryGetValue(peerDeviceId, out var peer))
                return false;
            if (!_enabled.Contains(peerDeviceId) || requireAutoSyncEnabled && !_autoSend.Contains(peerDeviceId))
                return false;
            if (!peer.Supported) return false;
            var now = _now();
            if (requireAutoSyncEnabled && !string.IsNullOrEmpty(sha256Hex) &&
                string.Equals(sha256Hex, peer.LastSentImageHash, StringComparison.Ordinal) &&
                now - peer.LastSentImageAt < DuplicateImageWindow)
            {
                _log?.Invoke($"[Clipboard] Suppressed duplicate auto image send to {peerDeviceId}.");
                return false;
            }
            if (!TakeRateSlot(peer.Outgoing, now)) return false;
            peer.LastSentImageHash = sha256Hex;
            peer.LastSentImageAt = now;
            return true;
        }
    }

    public (bool Sent, string? StatusMessage) PublishLocalClipboard(
        string peerDeviceId, string? text, bool isSensitive = false, bool requireAutoSyncEnabled = false, string? htmlText = null)
    {
        if (isSensitive) return (false, "Skipped sensitive clipboard content.");
        if (string.IsNullOrEmpty(text)) return (false, "Clipboard is empty.");
        if (text.Length > ProtocolValidator.MaxClipboardTextLength ||
            Encoding.UTF8.GetByteCount(text) > ProtocolValidator.MaxClipboardUtf8Bytes)
            return (false, $"Clipboard text exceeds {ProtocolValidator.MaxClipboardUtf8Bytes / 1024} KiB limit.");

        lock (_gate)
        {
            if (_paused) return (false, "Clipboard synchronization is paused.");
            if (_disposed || !_authorized(peerDeviceId) || !_peers.TryGetValue(peerDeviceId, out var peer))
                return (false, "Target device is not connected or authorized.");
            if (!_enabled.Contains(peerDeviceId) || requireAutoSyncEnabled && !_autoSend.Contains(peerDeviceId))
                return (false, "Clipboard send is disabled for this device.");
            if (!peer.Supported) return (false, "Peer does not advertise clipboard support.");

            var now = _now();
            var hash = ProtocolValidator.ComputeUtf8Sha256Hex(text);
            if (requireAutoSyncEnabled && hash == peer.LastSentHash && now - peer.LastSentAt < DuplicateSendWindow)
                return (false, "Duplicate clipboard change ignored.");

            var textBytes = Encoding.UTF8.GetByteCount(text);
            var usableHtml = !string.IsNullOrWhiteSpace(htmlText) &&
                textBytes + Encoding.UTF8.GetByteCount(htmlText) <= ProtocolValidator.MaxClipboardUtf8Bytes
                ? htmlText : null;
            var contentType = usableHtml is not null ? "text/html" : "text/plain";
            var sync = new ClipboardSyncPayload(Guid.NewGuid().ToString("N"), contentType, text, hash,
                _localDeviceId, SequenceNumber: peer.NextSequence, CreatedAtUtc: now, HtmlText: usableHtml);
            var env = new ProtocolEnvelope(1, MessageTypes.ClipboardSync, Guid.NewGuid().ToString("N"), now,
                JsonSerializer.SerializeToElement(sync, ProtocolJson.Options));
            if (JsonSerializer.SerializeToUtf8Bytes(env, ProtocolJson.Options).Length > ProtocolValidator.MaxClipboardEnvelopeBytes)
                return (false, "Clipboard message exceeds the envelope limit.");
            if (!TakeRateSlot(peer.Outgoing, now)) return (false, "Clipboard sync rate limit exceeded.");
            if (!_send(peerDeviceId, peer.SessionId, MessageTypes.ClipboardSync, sync)) return (false, "Failed to send clipboard to peer.");

            peer.NextSequence++;
            peer.LastSentAt = now;
            peer.LastSentHash = hash;
            _awaiting = new AwaitingAck(peerDeviceId, sync.SyncId, now);
            Update(_snapshot with
            {
                LastDirection = "Sent", LastCharCount = text.Length, LastPeerDeviceId = peerDeviceId,
                LastSyncedAtUtc = now, LastStatus = $"Sent {text.Length} chars (awaiting peer ack)", LastLatencyMs = null
            });
            return (true, $"Sent {text.Length} characters.");
        }
    }

    public void HandleControlMessage(string id, string type, JsonElement? payload,
        Func<bool>? isCurrent = null, uint? expectedRevision = null, Func<Func<bool>, bool>? commit = null,
        string? sessionId = null)
    {
        lock (_gate)
        {
            if (_disposed || !_authorized(id) || !_peers.TryGetValue(id, out var peer) || !peer.Supported ||
                sessionId is not null && peer.SessionId != sessionId || isCurrent?.Invoke() == false) return;
            if (type == MessageTypes.ClipboardAck)
            {
                HandleAck(id, Read<ClipboardAckPayload>(payload));
                return;
            }
            if (type != MessageTypes.ClipboardSync || !TakeRateSlot(peer.Incoming, _now())) return;
            var sync = Read<ClipboardSyncPayload>(payload);
            if (sync is null || !ProtocolValidator.ValidateTransferId(sync.SyncId).IsValid) return;
            var check = ProtocolValidator.ValidateClipboardSync(sync);
            if (!check.IsValid)
            {
                _log?.Invoke($"[Clipboard] Rejected syncId={sync.SyncId} from {id}: {check.ErrorCode}");
                Ack(id, sync.SyncId, check.ErrorCode == ProtocolErrorCodes.UnsupportedType
                    ? ClipboardAckStatuses.Unsupported : ClipboardAckStatuses.Rejected, check.ErrorCode);
                return;
            }
            if (sync.OriginDeviceId != id)
            {
                _log?.Invoke($"[Clipboard] Rejected syncId={sync.SyncId} from {id}: origin_mismatch");
                Ack(id, sync.SyncId, ClipboardAckStatuses.Rejected, "origin_mismatch");
                return;
            }
            if (peer.Sequenced && (payload?.TryGetProperty("sequenceNumber", out _) != true ||
                sync.SequenceNumber <= peer.LastSequence))
            {
                _log?.Invoke($"[Clipboard] Rejected syncId={sync.SyncId} from {id}: stale_sequence (seq={sync.SequenceNumber}, last={peer.LastSequence})");
                Ack(id, sync.SyncId, ClipboardAckStatuses.Rejected, "stale_sequence");
                return;
            }
            if (!peer.ReplayIds.Add(sync.SyncId)) return;
            peer.ReplayOrder.Enqueue(sync.SyncId);
            if (peer.ReplayOrder.Count > MaxRecentSyncIds) peer.ReplayIds.Remove(peer.ReplayOrder.Dequeue());
            peer.LastSequence = sync.SequenceNumber;

            if (!CanReceive(id))
            {
                _log?.Invoke($"[Clipboard] Rejected syncId={sync.SyncId} from {id}: clipboard_receive_disabled");
                Ack(id, sync.SyncId, ClipboardAckStatuses.Rejected, "clipboard_receive_disabled");
                return;
            }

            var now = _now();
            var preserveLocal = ShouldPreserveLocal(id, sync.CreatedAtUtc, now);
            var commitWrite = commit ?? (operation => operation());
            if (isCurrent?.Invoke() == false || !_authorized(id)) return;
            if (!preserveLocal && commitWrite(() => TryWrite(sync.Text, expectedRevision, sync.HtmlText)))
            {
                _log?.Invoke($"[Clipboard] Applied syncId={sync.SyncId} from {id} chars={sync.Text.Length} seq={sync.SequenceNumber}");
                Applied(id, sync);
                Ack(id, sync.SyncId, ClipboardAckStatuses.Applied);
                return;
            }
            _log?.Invoke($"[Clipboard] Pending manual copy syncId={sync.SyncId} from {id} chars={sync.Text.Length} preserveLocal={preserveLocal}");

            if (isCurrent?.Invoke() == false) return;
            _pending = new PendingCopy(id, sync, now + PendingLifetime, isCurrent ?? (() => true), commitWrite);
            _pendingTimer.Change(PendingLifetime, Timeout.InfiniteTimeSpan);
            Update(_snapshot with
            {
                LastStatus = preserveLocal ? "Newer local clipboard preserved. Received text is ready to copy." :
                    "Clipboard unavailable. Received text is ready to copy.",
                HasPendingManualCopy = true, PendingCharCount = sync.Text.Length
            });
            Ack(id, sync.SyncId, ClipboardAckStatuses.PendingManualCopy,
                preserveLocal ? "newer_local_clipboard" : "clipboard_write_unavailable");
        }
    }

    private bool ShouldPreserveLocal(string id, DateTimeOffset? remote, DateTimeOffset now)
    {
        if (_lastLocalChange is not { } local || now - local >= PendingLifetime || remote is null) return false;
        var difference = local - remote.Value;
        return difference > ConflictClockSkewTolerance ||
            difference >= -ConflictClockSkewTolerance && string.CompareOrdinal(_localDeviceId, id) > 0;
    }

    private bool CanReceive(string id) => !_paused && _authorized(id) && _enabled.Contains(id) && _autoReceive.Contains(id);
    private bool TryWrite(string text, uint? expectedRevision, string? htmlText)
    {
        try { return _write(text, expectedRevision, htmlText); }
        catch { return false; }
    }

    private void Applied(string id, ClipboardSyncPayload sync)
    {
        ClearPending();
        _lastLocalChange = null;
        _awaiting = null;
        Update(_snapshot with
        {
            LastDirection = "Received", LastCharCount = sync.Text.Length, LastPeerDeviceId = id,
            LastSyncedAtUtc = _now(), LastStatus = $"Received {sync.Text.Length} chars", LastLatencyMs = null
        });
    }

    private void HandleAck(string id, ClipboardAckPayload? ack)
    {
        if (ack is null || !ProtocolValidator.ValidateClipboardAck(ack).IsValid || _awaiting is not { } sent ||
            id != sent.PeerId || ack.SyncId != sent.SyncId) return;
        var elapsed = _now() - sent.SentAt;
        if (elapsed >= PendingLifetime) { _awaiting = null; return; }

        var status = ack.Status ?? (ack.Applied ? ClipboardAckStatuses.Applied : ClipboardAckStatuses.Rejected);
        if (status != ClipboardAckStatuses.PendingManualCopy) _awaiting = null;
        Update(_snapshot with
        {
            LastLatencyMs = elapsed.TotalMilliseconds,
            LastStatus = status switch
            {
                ClipboardAckStatuses.Applied => "Delivered to peer clipboard",
                ClipboardAckStatuses.PendingManualCopy when ack.Reason == "clipboard_write_unverified" =>
                    "Background write could not be verified. Manual copy available on peer.",
                ClipboardAckStatuses.PendingManualCopy => "Peer waiting for manual copy",
                ClipboardAckStatuses.Unsupported => "Peer does not support this clipboard format",
                _ => "Peer rejected clipboard"
            }
        });
    }

    private void Ack(string id, string syncId, string status, string? reason = null) =>
        _send(id, _peers[id].SessionId, MessageTypes.ClipboardAck,
            new ClipboardAckPayload(syncId, status == ClipboardAckStatuses.Applied, reason, status));

    private static T? Read<T>(JsonElement? payload) where T : class
    {
        try { return payload?.Deserialize<T>(ProtocolJson.Options); }
        catch (JsonException) { return null; }
    }

    private static bool TakeRateSlot(Queue<DateTimeOffset> timestamps, DateTimeOffset now)
    {
        while (timestamps.TryPeek(out var oldest) && now - oldest >= RateWindow) timestamps.Dequeue();
        if (timestamps.Count >= MaxSyncsPerWindow) return false;
        timestamps.Enqueue(now);
        return true;
    }

    private void ExpirePending()
    {
        lock (_gate) ExpirePendingLocked();
    }

    private void ExpirePendingLocked()
    {
        if (_pending is { } pending && _now() >= pending.ExpiresAt) ClearPending("Received clipboard expired.");
    }

    private void ClearOperations(string id)
    {
        if (_awaiting?.PeerId == id) _awaiting = null;
        if (_pending?.PeerId == id) ClearPending("Pending clipboard cleared.");
    }

    private void ClearPending(string? status = null)
    {
        if (_pending is null) return;
        _pending = null;
        _pendingTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var snapshot = _snapshot with
        {
            HasPendingManualCopy = false, PendingCharCount = 0, LastStatus = status ?? _snapshot.LastStatus
        };
        if (status is null) _snapshot = snapshot;
        else Update(snapshot);
    }

    private void Update(ClipboardSyncSnapshot snapshot)
    {
        _snapshot = snapshot;
        ClipboardUpdated?.Invoke(snapshot);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pending = null;
            _awaiting = null;
            _peers.Clear();
            _pendingTimer.Dispose();
        }
    }
}
