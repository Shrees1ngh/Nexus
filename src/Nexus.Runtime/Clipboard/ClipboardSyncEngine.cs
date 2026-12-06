using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Host.Clipboard;

public sealed record ClipboardSyncSnapshot(
    string? LastDirection,
    int LastCharCount,
    string? LastPeerDeviceId,
    DateTimeOffset? LastSyncedAtUtc,
    string? LastStatus);

/// <summary>
/// Thread-safe, loop-preventing, rate-limited universal clipboard sync engine.
/// Validates SHA-256 content hashes, blocks sensitive password-manager entries,
/// enforces per-device opt-in authorization, and never logs clipboard text.
/// </summary>
public sealed class ClipboardSyncEngine
{
    public static readonly TimeSpan EchoSuppressionWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DuplicateSendWindow = TimeSpan.FromSeconds(1);
    public const int MaxSyncsPerWindow = 10;
    public static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(10);

    private readonly string _localDeviceId;
    private readonly Func<string, string, object, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Func<string, bool> _applyLocalClipboard;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _log;

    private readonly object _lock = new();
    private readonly HashSet<string> _autoSyncDeviceIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentSyncIds = new();
    private readonly HashSet<string> _recentSyncIdSet = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _outgoingTimestamps = new();

    private string? _lastRemoteHash;
    private DateTimeOffset _lastRemoteAppliedAt;
    private string? _lastSentHash;
    private DateTimeOffset _lastSentAt;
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

    public bool IsAutoSyncEnabledForDevice(string deviceId)
    {
        lock (_lock) { return _autoSyncDeviceIds.Contains(deviceId); }
    }

    public void SetAutoSyncForDevice(string deviceId, bool enabled)
    {
        lock (_lock)
        {
            if (enabled) _autoSyncDeviceIds.Add(deviceId);
            else _autoSyncDeviceIds.Remove(deviceId);
        }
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
            System.Text.Encoding.UTF8.GetByteCount(text) > ProtocolValidator.MaxClipboardUtf8Bytes)
        {
            return (false, $"Clipboard text exceeds {ProtocolValidator.MaxClipboardTextLength} character limit.");
        }
        if (!_isDeviceAuthorized(peerDeviceId))
        {
            return (false, "Target device is not connected or authorized.");
        }

        var now = _utcNow();
        var hash = ProtocolValidator.ComputeUtf8Sha256Hex(text);

        lock (_lock)
        {
            if (requireAutoSyncEnabled && !_autoSyncDeviceIds.Contains(peerDeviceId))
            {
                return (false, "Clipboard sync is disabled for this device.");
            }
            if (string.Equals(hash, _lastRemoteHash, StringComparison.Ordinal) &&
                (now - _lastRemoteAppliedAt) < EchoSuppressionWindow)
            {
                return (false, "Suppressed echo of recently received clipboard.");
            }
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
        }

        var syncId = Guid.NewGuid().ToString("N");
        var payload = new ClipboardSyncPayload(
            SyncId: syncId,
            ContentType: "text/plain",
            Text: text,
            ContentHash: hash,
            OriginDeviceId: _localDeviceId,
            IsSensitive: false);

        if (!_sendControlMessage(peerDeviceId, MessageTypes.ClipboardSync, payload))
        {
            return (false, "Failed to send clipboard to peer.");
        }

        lock (_lock)
        {
            _snapshot = new ClipboardSyncSnapshot("Sent", text.Length, peerDeviceId, now, $"Sent {text.Length} chars");
        }
        _log?.Invoke($"[Clipboard] Sent {text.Length} chars (hash={hash[..12]}...) to {peerDeviceId}.");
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
                _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                    new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: check.ErrorCode ?? "invalid_clipboard"));
            }
            return;
        }

        var now = _utcNow();
        lock (_lock)
        {
            if (_recentSyncIdSet.Contains(sync.SyncId))
            {
                return; // Replay ignored
            }
            _recentSyncIds.Enqueue(sync.SyncId);
            _recentSyncIdSet.Add(sync.SyncId);
            if (_recentSyncIds.Count > 256)
            {
                var old = _recentSyncIds.Dequeue();
                _recentSyncIdSet.Remove(old);
            }

            if (!_autoSyncDeviceIds.Contains(peerDeviceId))
            {
                _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
                    new ClipboardAckPayload(sync.SyncId, Applied: false, Reason: "clipboard_sync_disabled"));
                return;
            }

            _lastRemoteHash = sync.ContentHash.ToLowerInvariant();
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

        _sendControlMessage(peerDeviceId, MessageTypes.ClipboardAck,
            new ClipboardAckPayload(sync.SyncId, Applied: applied, Reason: applied ? null : "clipboard_unavailable"));

        if (applied)
        {
            lock (_lock)
            {
                _snapshot = new ClipboardSyncSnapshot("Received", sync.Text.Length, peerDeviceId, now, $"Received {sync.Text.Length} chars");
            }
            _log?.Invoke($"[Clipboard] Applied {sync.Text.Length} chars (hash={sync.ContentHash[..12]}...) from {peerDeviceId}.");
            ClipboardUpdated?.Invoke(CurrentSnapshot);
        }
    }

    private void HandleRemoteAck(string peerDeviceId, JsonElement? payload)
    {
        ClipboardAckPayload? ack;
        try { ack = payload?.Deserialize<ClipboardAckPayload>(ProtocolJson.Options); }
        catch { return; }
        if (ack is null || !ProtocolValidator.ValidateClipboardAck(ack).IsValid) return;

        if (!ack.Applied && ack.Reason is not null)
        {
            lock (_lock)
            {
                _snapshot = _snapshot with { LastStatus = $"Peer skipped clipboard ({ack.Reason})" };
            }
            _log?.Invoke($"[Clipboard] Peer {peerDeviceId} did not apply sync {ack.SyncId}: {ack.Reason}.");
            ClipboardUpdated?.Invoke(CurrentSnapshot);
        }
    }
}
