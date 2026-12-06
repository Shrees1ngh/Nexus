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

/// <summary>
/// Thread-safe, loop-preventing, sequence-tracked, rate-limited universal clipboard sync engine.
/// Validates SHA-256 content hashes, binds origin identity to the authenticated session,
/// enforces per-device opt-in authorization with independent send/receive controls,
/// and never logs clipboard text or content hashes.
/// </summary>
public sealed class ClipboardSyncEngine
{
    public static readonly TimeSpan EchoSuppressionWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DuplicateSendWindow = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan ConflictClockSkewTolerance = TimeSpan.FromSeconds(2);
    public const int MaxSyncsPerWindow = 10;
    public static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(10);
    public const int MaxRecentSyncIds = 256;

    private sealed class PeerSessionState
    {
        public long NextSendSeq = 1;
        public long LastReceivedSeq = 0;
        public bool SupportsClipboard = true;
    }

    private readonly string _localDeviceId;
    private readonly Func<string, string, object, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Func<string, bool> _applyLocalClipboard;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _log;

    private readonly object _lock = new();
    private readonly HashSet<string> _syncEnabledDeviceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoSendDeviceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoReceiveDeviceIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeerSessionState> _peerSessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentSyncIds = new();
    private readonly HashSet<string> _recentSyncIdSet = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _outgoingTimestamps = new();
    private readonly Dictionary<string, DateTimeOffset> _sentAtBySyncId = new(StringComparer.Ordinal);

    private string? _pendingRemoteEchoHash;
    private bool _pendingRemoteEchoActive;
    private DateTimeOffset _lastRemoteAppliedAt;
    private string? _lastSentHash;
    private DateTimeOffset _lastSentAt;
    private long _localGeneration;
    private long _lastLocalUserCopyGeneration;
    private long _lastSyncedGeneration;
    private DateTimeOffset _lastLocalUserCopyUtc;
    private string? _pendingManualCopyText;
    private string? _pendingManualCopyPeerId;
    private ClipboardSyncSnapshot _snapshot = new(null, 0, null, null, null);

    public event Action<ClipboardSyncSnapshot>? ClipboardUpdated;

    public ClipboardSyncEngine(
        string localDeviceId,
        Func<string, string, object, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        Func<string, bool> applyLocalClipboard,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null)
    {
        _localDeviceId = localDeviceId;
        _sendControlMessage = sendControlMessage;
        _isDeviceAuthorized = isDeviceAuthorized;
        _applyLocalClipboard = applyLocalClipboard;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
    }

    public ClipboardSyncSnapshot CurrentSnapshot
    {
        get { lock (_lock) { return _snapshot; } }
    }

    public bool IsClipboardSyncEnabledForDevice(string deviceId)
    {
        lock (_lock) { return _syncEnabledDeviceIds.Contains(deviceId); }
    }

    public bool IsAutoSendEnabledForDevice(string deviceId)
    {
        lock (_lock) { return _syncEnabledDeviceIds.Contains(deviceId) && _autoSendDeviceIds.Contains(deviceId); }
    }

    public bool IsAutoReceiveEnabledForDevice(string deviceId)
    {
        lock (_lock) { return _syncEnabledDeviceIds.Contains(deviceId) && _autoReceiveDeviceIds.Contains(deviceId); }
    }

    public bool IsAutoSyncEnabledForDevice(string deviceId) => IsClipboardSyncEnabledForDevice(deviceId);

    public void SetClipboardSyncEnabledForDevice(string deviceId, bool enabled)
    {
        bool changed;
        lock (_lock)
        {
            changed = enabled ? _syncEnabledDeviceIds.Add(deviceId) : _syncEnabledDeviceIds.Remove(deviceId);
            if (!enabled)
            {
                ClearPendingManualCopyLocked(deviceId);
            }
        }
        if (changed && !enabled)
        {
            ClipboardUpdated?.Invoke(CurrentSnapshot);
        }
    }

    public void SetAutoSendForDevice(string deviceId, bool enabled)
    {
        lock (_lock)
        {
            if (enabled) _autoSendDeviceIds.Add(deviceId);
            else _autoSendDeviceIds.Remove(deviceId);
        }
    }

    public void SetAutoReceiveForDevice(string deviceId, bool enabled)
    {
        lock (_lock)
        {
            if (enabled) _autoReceiveDeviceIds.Add(deviceId);
            else _autoReceiveDeviceIds.Remove(deviceId);
            if (!enabled)
            {
                ClearPendingManualCopyLocked(deviceId);
            }
        }
        if (!enabled)
        {
            ClipboardUpdated?.Invoke(CurrentSnapshot);
        }
    }

    public void SetAutoSyncForDevice(string deviceId, bool enabled)
    {
        lock (_lock)
        {
            if (enabled)
            {
                _syncEnabledDeviceIds.Add(deviceId);
                _autoSendDeviceIds.Add(deviceId);
                _autoReceiveDeviceIds.Add(deviceId);
            }
            else
            {
                _syncEnabledDeviceIds.Remove(deviceId);
                _autoSendDeviceIds.Remove(deviceId);
                _autoReceiveDeviceIds.Remove(deviceId);
                ClearPendingManualCopyLocked(deviceId);
            }
        }
        if (!enabled)
        {
            ClipboardUpdated?.Invoke(CurrentSnapshot);
        }
    }

    public void OnPeerConnected(string peerDeviceId, IReadOnlyList<string>? capabilities)
    {
        var supports = capabilities is not null &&
            (capabilities.Contains(Capabilities.ClipboardSyncV1, StringComparer.Ordinal) ||
             capabilities.Contains(Capabilities.ClipboardV1, StringComparer.Ordinal));

        lock (_lock)
        {
            var session = GetOrCreateSessionLocked(peerDeviceId);
            session.NextSendSeq = 1;
            session.LastReceivedSeq = 0;
            session.SupportsClipboard = supports;
            _snapshot = _snapshot with { PeerSupportsClipboard = supports };
        }
        ClipboardUpdated?.Invoke(CurrentSnapshot);
    }

    public void OnPeerDisconnected(string peerDeviceId)
    {
        lock (_lock)
        {
            _peerSessions.Remove(peerDeviceId);
            ClearPendingManualCopyLocked(peerDeviceId);
            _pendingRemoteEchoActive = false;
            _pendingRemoteEchoHash = null;
        }
        ClipboardUpdated?.Invoke(CurrentSnapshot);
    }

    public (bool Copied, string StatusMessage) CopyPendingReceivedText()
    {
        string? textToCopy;
        string? peerId;
        lock (_lock)
        {
            textToCopy = _pendingManualCopyText;
            peerId = _pendingManualCopyPeerId;
        }

        if (string.IsNullOrEmpty(textToCopy))
        {
            return (false, "No pending received clipboard text.");
        }

        var now = _utcNow();
        var hash = ProtocolValidator.ComputeUtf8Sha256Hex(textToCopy);
        lock (_lock)
        {
            _localGeneration++;
            _pendingRemoteEchoHash = hash;
            _pendingRemoteEchoActive = true;
            _lastRemoteAppliedAt = now;
        }

        var applied = false;
        try
        {
            applied = _applyLocalClipboard(textToCopy);
        }
        catch
        {
            applied = false;
        }

        if (!applied)
        {
            lock (_lock)
            {
                _pendingRemoteEchoActive = false;
                _pendingRemoteEchoHash = null;
                _snapshot = _snapshot with { LastStatus = "Clipboard still locked. Try Copy Received Text again." };
            }
            ClipboardUpdated?.Invoke(CurrentSnapshot);
            return (false, "Clipboard is currently locked by another app.");
        }

        lock (_lock)
        {
            _pendingManualCopyText = null;
            _pendingManualCopyPeerId = null;
            _lastSyncedGeneration = _localGeneration;
            _snapshot = new ClipboardSyncSnapshot(
                "Received",
                textToCopy.Length,
                peerId,
                now,
                $"Copied {textToCopy.Length} chars to clipboard",
                HasPendingManualCopy: false,
                PendingCharCount: 0,
                PeerSupportsClipboard: _snapshot.PeerSupportsClipboard,
                LastLatencyMs: _snapshot.LastLatencyMs);
        }
        ClipboardUpdated?.Invoke(CurrentSnapshot);
        return (true, $"Copied {textToCopy.Length} characters.");
    }

    public (bool Sent, string? StatusMessage) PublishLocalClipboard(
        string peerDeviceId,
        string? text,
        bool isSensitive = false,
        bool requireAutoSyncEnabled = false)
    {
        if (isSensitive)
        {
            return (false, "Skipped sensitive clipboard content.");
        }
        if (string.IsNullOrEmpty(text))
        {
            return (false, "Clipboard is empty.");
        }
        if (text.Length > ProtocolValidator.MaxClipboardTextLength ||
            Encoding.UTF8.GetByteCount(text) > ProtocolValidator.MaxClipboardUtf8Bytes)
        {
            return (false, $"Clipboard text exceeds {ProtocolValidator.MaxClipboardUtf8Bytes / 1024} KiB limit.");
        }
        if (!_isDeviceAuthorized(peerDeviceId))
        {
            return (false, "Target device is not connected or authorized.");
        }

        var now = _utcNow();
        var hash = ProtocolValidator.ComputeUtf8Sha256Hex(text);
        long seq;

        lock (_lock)
        {
            if (!_syncEnabledDeviceIds.Contains(peerDeviceId))
            {
                return (false, "Clipboard sync is disabled for this device.");
            }
            if (requireAutoSyncEnabled && !_autoSendDeviceIds.Contains(peerDeviceId))
            {
                return (false, "Automatic clipboard send is disabled for this device.");
            }

            var session = GetOrCreateSessionLocked(peerDeviceId);
            if (!session.SupportsClipboard)
            {
                return (false, "Peer does not advertise clipboard.sync.v1.");
            }

            if (_pendingRemoteEchoActive &&
                string.Equals(hash, _pendingRemoteEchoHash, StringComparison.Ordinal) &&
                (now - _lastRemoteAppliedAt) < EchoSuppressionWindow)
            {
                _pendingRemoteEchoActive = false;
                _pendingRemoteEchoHash = null;
                return (false, "Suppressed echo of recently received clipboard.");
            }

            // Genuine local clipboard change
            _localGeneration++;
            _lastLocalUserCopyGeneration = _localGeneration;
            _lastLocalUserCopyUtc = now;

            if (requireAutoSyncEnabled &&
                string.Equals(hash, _lastSentHash, StringComparison.Ordinal) &&
                (now - _lastSentAt) < DuplicateSendWindow)
            {
                return (false, "Duplicate clipboard change ignored.");
            }

            while (_outgoingTimestamps.Count > 0 && (now - _outgoingTimestamps.Peek()) > RateWindow)
            {
                _outgoingTimestamps.Dequeue();
            }
            if (_outgoingTimestamps.Count >= MaxSyncsPerWindow)
            {
                return (false, "Clipboard sync rate limit exceeded.");
            }
            _outgoingTimestamps.Enqueue(now);
            _lastSentHash = hash;
            _lastSentAt = now;
            seq = session.NextSendSeq++;
        }

        var syncId = Guid.NewGuid().ToString("N");
        var payload = new ClipboardSyncPayload(
            SyncId: syncId,
            ContentType: "text/plain",
            Text: text,
            ContentHash: hash,
            OriginDeviceId: _localDeviceId,
            IsSensitive: false,
            SequenceNumber: seq,
            CreatedAtUtc: now);

        var envelope = new ProtocolEnvelope(1, MessageTypes.ClipboardSync, Guid.NewGuid().ToString("N"), now,
            JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
        var envelopeBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, ProtocolJson.Options));
        if (envelopeBytes > ProtocolValidator.MaxClipboardEnvelopeBytes)
        {
            return (false, $"Clipboard message exceeds {ProtocolValidator.MaxClipboardEnvelopeBytes / 1024} KiB envelope limit.");
        }

        lock (_lock)
        {
            if (_sentAtBySyncId.Count >= 128) _sentAtBySyncId.Clear();
            _sentAtBySyncId[syncId] = now;
        }

        if (!_sendControlMessage(peerDeviceId, MessageTypes.ClipboardSync, payload))
        {
            lock (_lock) { _sentAtBySyncId.Remove(syncId); }
            return (false, "Failed to send clipboard to peer.");
        }

        lock (_lock)
        {
            _lastSyncedGeneration = _localGeneration;
            _snapshot = _snapshot with
            {
                LastDirection = "Sent",
                LastCharCount = text.Length,
                LastPeerDeviceId = peerDeviceId,
                LastSyncedAtUtc = now,
                LastStatus = $"Sent {text.Length} chars (awaiting peer ack)"
            };
        }
        _log?.Invoke($"[Clipboard] Sent {text.Length} chars to {peerDeviceId} (seq={seq}).");
        ClipboardUpdated?.Invoke(CurrentSnapshot);
        return (true, $"Sent {text.Length} characters.");
    }

    public void HandleControlMessage(string peerDeviceId, string messageType, JsonElement? payload)
    {
        if (!_isDeviceAuthorized(peerDeviceId)) return;

        switch (messageType)
        {
            case MessageTypes.ClipboardSync:
                HandleRemoteSync(peerDeviceId, payload);
                break;
            case MessageTypes.ClipboardAck:
                HandleRemoteAck(peerDeviceId, payload);
                break;
        }
    }

    private void HandleRemoteSync(string peerDeviceId, JsonElement? payload)
    {
        ClipboardSyncPayload? sync;
        try { sync = payload?.Deserialize<ClipboardSyncPayload>(ProtocolJson.Options); }
        catch { return; }

        var check = ProtocolValidator.ValidateClipboardSync(sync);
        if (!check.IsValid || sync is null)
        {
            if (sync is not null && ProtocolValidator.ValidateTransferId(sync.SyncId).IsValid)
            {
                var status = string.Equals(check.ErrorCode, ProtocolErrorCodes.UnsupportedType, StringComparison.Ordinal)
                    ? ClipboardAckStatuses.Unsupported
                    : ClipboardAckStatuses.Rejected;
                _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                    new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: check.ErrorCode ?? "invalid_clipboard", Status: status));
            }
            return;
        }

        if (!string.Equals(sync.OriginDeviceId, peerDeviceId, StringComparison.Ordinal))
        {
            _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: "origin_mismatch", Status: ClipboardAckStatuses.Rejected));
            return;
        }

        var now = _utcNow();
        lock (_lock)
        {
            if (_recentSyncIdSet.Contains(sync.SyncId))
            {
                return;
            }
            _recentSyncIds.Enqueue(sync.SyncId);
            _recentSyncIdSet.Add(sync.SyncId);
            if (_recentSyncIds.Count > MaxRecentSyncIds)
            {
                var old = _recentSyncIds.Dequeue();
                _recentSyncIdSet.Remove(old);
            }

            var session = GetOrCreateSessionLocked(peerDeviceId);
            if (sync.SequenceNumber <= session.LastReceivedSeq)
            {
                _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                    new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: "stale_sequence", Status: ClipboardAckStatuses.Rejected));
                return;
            }
            session.LastReceivedSeq = sync.SequenceNumber;

            if (!_syncEnabledDeviceIds.Contains(peerDeviceId) || !_autoReceiveDeviceIds.Contains(peerDeviceId))
            {
                _snapshot = _snapshot with
                {
                    LastStatus = "Incoming clipboard blocked (enable Universal Clipboard Sync & Auto-receive)"
                };
                _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                    new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: "clipboard_receive_disabled", Status: ClipboardAckStatuses.Rejected));
                ClipboardUpdated?.Invoke(CurrentSnapshot);
                return;
            }

            if (sync.CreatedAtUtc.HasValue &&
                _lastLocalUserCopyGeneration > _lastSyncedGeneration &&
                _lastLocalUserCopyUtc > sync.CreatedAtUtc.Value + ConflictClockSkewTolerance)
            {
                _pendingManualCopyText = sync.Text;
                _pendingManualCopyPeerId = peerDeviceId;
                _snapshot = _snapshot with
                {
                    LastStatus = $"Held remote clipboard ({sync.Text.Length} chars) — newer local copy preserved",
                    HasPendingManualCopy = true,
                    PendingCharCount = sync.Text.Length
                };
                _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                    new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: "newer_local_clipboard", Status: ClipboardAckStatuses.PendingManualCopy));
                ClipboardUpdated?.Invoke(CurrentSnapshot);
                return;
            }

            _localGeneration++;
            _pendingRemoteEchoHash = sync.ContentHash.ToLowerInvariant();
            _pendingRemoteEchoActive = true;
            _lastRemoteAppliedAt = now;
        }

        var applied = false;
        try
        {
            applied = _applyLocalClipboard(sync.Text);
        }
        catch
        {
            applied = false;
        }

        if (applied)
        {
            _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                new ClipboardAckPayload(sync.SyncId, Applied: true, Reason: null, Status: ClipboardAckStatuses.Applied));
            lock (_lock)
            {
                _pendingManualCopyText = null;
                _pendingManualCopyPeerId = null;
                _lastSyncedGeneration = _localGeneration;
                _snapshot = _snapshot with
                {
                    LastDirection = "Received",
                    LastCharCount = sync.Text.Length,
                    LastPeerDeviceId = peerDeviceId,
                    LastSyncedAtUtc = now,
                    LastStatus = $"Received {sync.Text.Length} chars",
                    HasPendingManualCopy = false,
                    PendingCharCount = 0
                };
            }
            _log?.Invoke($"[Clipboard] Applied {sync.Text.Length} chars from {peerDeviceId} (seq={sync.SequenceNumber}).");
        }
        else
        {
            lock (_lock)
            {
                _pendingRemoteEchoActive = false;
                _pendingRemoteEchoHash = null;
                _pendingManualCopyText = sync.Text;
                _pendingManualCopyPeerId = peerDeviceId;
                _snapshot = _snapshot with
                {
                    LastStatus = $"Clipboard unavailable ({sync.Text.Length} chars ready for manual copy)",
                    HasPendingManualCopy = true,
                    PendingCharCount = sync.Text.Length
                };
            }
            _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: "clipboard_write_unavailable", Status: ClipboardAckStatuses.PendingManualCopy));
            _log?.Invoke($"[Clipboard] Stored {sync.Text.Length} chars for manual copy from {peerDeviceId}.");
        }
        ClipboardUpdated?.Invoke(CurrentSnapshot);
    }

    private void HandleRemoteAck(string peerDeviceId, JsonElement? payload)
    {
        ClipboardAckPayload? ack;
        try { ack = payload?.Deserialize<ClipboardAckPayload>(ProtocolJson.Options); }
        catch { return; }
        if (ack is null || !ProtocolValidator.ValidateClipboardAck(ack).IsValid) return;

        var now = _utcNow();
        double? latencyMs = null;
        lock (_lock)
        {
            if (_sentAtBySyncId.Remove(ack.SyncId, out var sentAt))
            {
                latencyMs = Math.Max(0, (now - sentAt).TotalMilliseconds);
            }
            var effectiveStatus = ack.Status ?? (ack.Applied ? ClipboardAckStatuses.Applied : ClipboardAckStatuses.Rejected);
            var statusMsg = effectiveStatus switch
            {
                ClipboardAckStatuses.Applied => latencyMs.HasValue
                    ? $"Delivered to peer ({latencyMs.Value:F0} ms)"
                    : "Delivered to peer",
                ClipboardAckStatuses.PendingManualCopy => "Peer waiting for manual copy",
                ClipboardAckStatuses.Unsupported => "Peer does not support this clipboard format",
                _ => $"Peer rejected clipboard ({ack.Reason ?? "rejected"})"
            };
            _snapshot = _snapshot with
            {
                LastStatus = statusMsg,
                LastLatencyMs = latencyMs ?? _snapshot.LastLatencyMs
            };
        }
        _log?.Invoke($"[Clipboard] Ack from {peerDeviceId} for {ack.SyncId}: applied={ack.Applied}, status={ack.Status ?? (ack.Applied ? "applied" : "rejected")}.");
        ClipboardUpdated?.Invoke(CurrentSnapshot);
    }

    private PeerSessionState GetOrCreateSessionLocked(string peerDeviceId)
    {
        if (!_peerSessions.TryGetValue(peerDeviceId, out var session))
        {
            session = new PeerSessionState();
            _peerSessions[peerDeviceId] = session;
        }
        return session;
    }

    private void ClearPendingManualCopyLocked(string peerDeviceId)
    {
        if (string.Equals(_pendingManualCopyPeerId, peerDeviceId, StringComparison.Ordinal))
        {
            _pendingManualCopyText = null;
            _pendingManualCopyPeerId = null;
            _snapshot = _snapshot with
            {
                HasPendingManualCopy = false,
                PendingCharCount = 0
            };
        }
    }
}
