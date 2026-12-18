using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nexus.Core.Protocol;

public static class NotificationProtocolBounds
{
    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int SafeSplitBudgetBytes = 15 * 1024;
    public const int MaxManagedNotificationsPerDevice = 100;
    public const int MaxDismissBatchSize = 32;
    public const int MaxManifestChunkKeys = 25;
    public const int MaxKeyLength = 256;
    public const int MaxPackageLength = 255;
    public const int MaxAppNameLength = 128;
    public const int MaxTitleLength = 200;
    public const int MaxTextLength = 1500;
    public const int MaxSubTextLength = 200;
    public const int MaxReasonLength = 128;
    public const int MaxReplyActionLabelLength = 48;
    public const int MaxReplyTextLength = 1000;
    public const int MaxReplyTextUtf8Bytes = 4096;
    public const int MaxCombinedFieldsUtf8Bytes = 12 * 1024;
}

public sealed record SerializedEnvelopeResult(
    bool IsValid,
    string? RawJson,
    int Utf8ByteCount,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record PackedNotificationBatch<T>(
    string EnvelopeId,
    string RawJson,
    int Utf8ByteCount,
    IReadOnlyList<T> Items);

public static class ProtocolEnvelopeSerializer
{
    public static SerializedEnvelopeResult SerializeAndValidate(
        ProtocolEnvelope envelope,
        int maxBytes = NotificationProtocolBounds.MaxEnvelopeBytes)
    {
        var envCheck = ProtocolValidator.ValidateEnvelope(envelope);
        if (!envCheck.IsValid)
        {
            return new SerializedEnvelopeResult(false, null, 0, envCheck.ErrorCode, envCheck.ErrorMessage);
        }

        var rawJson = JsonSerializer.Serialize(envelope, ProtocolJson.Options);
        var utf8Bytes = Encoding.UTF8.GetByteCount(rawJson);
        if (utf8Bytes > maxBytes)
        {
            return new SerializedEnvelopeResult(
                false,
                null,
                utf8Bytes,
                ProtocolErrorCodes.PayloadTooLarge,
                $"Serialized envelope ({utf8Bytes} UTF-8 bytes) exceeds {maxBytes} byte limit.");
        }

        return new SerializedEnvelopeResult(true, rawJson, utf8Bytes);
    }

    public static bool TryPackBatches<T>(
        IReadOnlyList<T> items,
        int maxCountPerBatch,
        Func<string, IReadOnlyList<T>, ProtocolEnvelope> buildEnvelope,
        out List<PackedNotificationBatch<T>> batches,
        out string? errorMessage,
        int safeBudgetBytes = NotificationProtocolBounds.SafeSplitBudgetBytes)
    {
        batches = [];
        errorMessage = null;
        if (maxCountPerBatch <= 0)
        {
            errorMessage = "maxCountPerBatch must be >= 1.";
            return false;
        }
        if (items.Count == 0) return true;

        var current = new List<T>();
        for (var i = 0; i < items.Count; i++)
        {
            var next = items[i];
            current.Add(next);
            var probeId = Guid.NewGuid().ToString("N");
            var probeEnv = buildEnvelope(probeId, current);
            var serialized = SerializeAndValidate(probeEnv, safeBudgetBytes);

            if (serialized.IsValid && current.Count <= maxCountPerBatch)
            {
                if (current.Count == maxCountPerBatch || i == items.Count - 1)
                {
                    batches.Add(new PackedNotificationBatch<T>(probeId, serialized.RawJson!, serialized.Utf8ByteCount, [.. current]));
                    current.Clear();
                }
                continue;
            }

            if (current.Count == 1)
            {
                var hardFit = SerializeAndValidate(probeEnv, NotificationProtocolBounds.MaxEnvelopeBytes);
                if (!hardFit.IsValid)
                {
                    errorMessage = hardFit.ErrorMessage ?? "Single item exceeds maximum envelope size.";
                    return false;
                }
                batches.Add(new PackedNotificationBatch<T>(probeId, hardFit.RawJson!, hardFit.Utf8ByteCount, [.. current]));
                current.Clear();
                continue;
            }

            // Commit chunk without 'next', then re-process 'next' as first item of next chunk.
            current.RemoveAt(current.Count - 1);
            var commitId = Guid.NewGuid().ToString("N");
            var commitEnv = buildEnvelope(commitId, current);
            var committed = SerializeAndValidate(commitEnv, NotificationProtocolBounds.MaxEnvelopeBytes);
            if (!committed.IsValid)
            {
                errorMessage = committed.ErrorMessage ?? "Failed to serialize batch chunk within envelope limit.";
                return false;
            }
            batches.Add(new PackedNotificationBatch<T>(commitId, committed.RawJson!, committed.Utf8ByteCount, [.. current]));
            current.Clear();
            i--;
        }

        if (current.Count > 0)
        {
            var tailId = Guid.NewGuid().ToString("N");
            var tailEnv = buildEnvelope(tailId, current);
            var serializedTail = SerializeAndValidate(tailEnv, NotificationProtocolBounds.MaxEnvelopeBytes);
            if (!serializedTail.IsValid)
            {
                errorMessage = serializedTail.ErrorMessage ?? "Failed to serialize trailing batch chunk.";
                return false;
            }
            batches.Add(new PackedNotificationBatch<T>(tailId, serializedTail.RawJson!, serializedTail.Utf8ByteCount, [.. current]));
        }

        return true;
    }
}

public static class NotificationProtocolValidator
{
    private static readonly HashSet<string> AllowedRemoveReasons = new(StringComparer.Ordinal)
    {
        NotificationRemoveReasons.UserDismissed,
        NotificationRemoveReasons.MarkedRead,
        NotificationRemoveReasons.Canceled,
        NotificationRemoveReasons.AppBlocked,
        NotificationRemoveReasons.CapEvicted,
        NotificationRemoveReasons.Expired
    };

    private static readonly HashSet<string> AllowedDismissAckStatuses = new(StringComparer.Ordinal)
    {
        NotificationDismissAckStatuses.Accepted,
        NotificationDismissAckStatuses.NotFound,
        NotificationDismissAckStatuses.NotClearable,
        NotificationDismissAckStatuses.ListenerDisconnected,
        NotificationDismissAckStatuses.PermissionDenied,
        NotificationDismissAckStatuses.SyncDisabled,
        NotificationDismissAckStatuses.Paused,
        NotificationDismissAckStatuses.Failed
    };

    private static readonly HashSet<string> AllowedReplyAckStatuses = new(StringComparer.Ordinal)
    {
        NotificationReplyAckStatuses.Sent,
        NotificationReplyAckStatuses.NotFound,
        NotificationReplyAckStatuses.NotReplyable,
        NotificationReplyAckStatuses.ListenerDisconnected,
        NotificationReplyAckStatuses.PermissionDenied,
        NotificationReplyAckStatuses.SyncDisabled,
        NotificationReplyAckStatuses.Paused,
        NotificationReplyAckStatuses.Failed
    };

    public static string ResolveExpectedStatus(bool mirroringEnabled, bool permissionGranted, bool paused, bool listenerBound)
    {
        if (!mirroringEnabled) return NotificationMirrorStatuses.Disabled;
        if (!permissionGranted) return NotificationMirrorStatuses.PermissionDenied;
        if (paused) return NotificationMirrorStatuses.Paused;
        if (!listenerBound) return NotificationMirrorStatuses.ListenerDisconnected;
        return NotificationMirrorStatuses.Connected;
    }

    public static bool ContainsStrictControlCharacters(string? value) =>
        ProtocolValidator.ContainsControlCharacters(value);

    public static bool ContainsDisallowedTextControlCharacters(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var ch in value)
        {
            var code = (int)ch;
            if ((code < 0x20 && ch != '\n' && ch != '\t') || (code >= 0x7F && code <= 0x9F))
            {
                return true;
            }
        }
        return false;
    }

    public static bool TryParseStrictUtcTimestamp(string? raw, out DateTimeOffset utcInstant)
    {
        utcInstant = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64 || ContainsStrictControlCharacters(raw))
        {
            return false;
        }

        if ((!raw.EndsWith("Z", StringComparison.Ordinal) && !raw.EndsWith("+00:00", StringComparison.Ordinal))
            || raw.Length < 20
            || raw[4] != '-'
            || raw[7] != '-'
            || raw[10] != 'T')
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return false;
        }

        if (parsed.Offset != TimeSpan.Zero)
        {
            return false;
        }

        utcInstant = DateTimeOffset.FromUnixTimeMilliseconds(parsed.ToUnixTimeMilliseconds());
        return true;
    }

    public static string FormatCanonicalUtcTimestamp(DateTimeOffset instant) =>
        DateTimeOffset.FromUnixTimeMilliseconds(instant.ToUnixTimeMilliseconds())
            .ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string TruncateSurrogateSafe(string value, int maxUtf16Chars, int maxUtf8Bytes)
    {
        if (string.IsNullOrEmpty(value) || maxUtf16Chars <= 0 || maxUtf8Bytes <= 0)
        {
            return string.Empty;
        }

        var limit = Math.Min(value.Length, maxUtf16Chars);
        if (limit < value.Length && limit > 0 && char.IsHighSurrogate(value[limit - 1]) && char.IsLowSurrogate(value[limit]))
        {
            limit--;
        }

        while (limit > 0)
        {
            var candidate = value[..limit];
            if (Encoding.UTF8.GetByteCount(candidate) <= maxUtf8Bytes)
            {
                return candidate;
            }
            limit--;
            if (limit > 0 && char.IsHighSurrogate(value[limit - 1]) && char.IsLowSurrogate(value[limit]))
            {
                limit--;
            }
        }

        return string.Empty;
    }

    public static string ComputeCanonicalContentHash(
        string notificationKey,
        string packageName,
        string appName,
        string? title,
        string? text,
        string? subText,
        DateTimeOffset postedAtUtc,
        bool canDismiss)
    {
        var normTitle = title ?? string.Empty;
        var normText = text ?? string.Empty;
        var normSubText = subText ?? string.Empty;
        var canonicalTs = FormatCanonicalUtcTimestamp(postedAtUtc);
        var canDismissLiteral = canDismiss ? "true" : "false";

        static string LenPart(string value)
        {
            var len = Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture);
            return $"{len}:{value}";
        }

        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{LenPart(notificationKey)}|{LenPart(packageName)}|{LenPart(appName)}|{LenPart(normTitle)}|{LenPart(normText)}|{LenPart(normSubText)}|{canonicalTs}|{canDismissLiteral}");

        var bytes = Encoding.UTF8.GetBytes(canonical);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static ValidationResult ValidateEnvelopeByteSize(int? serializedEnvelopeBytes)
    {
        if (serializedEnvelopeBytes is > NotificationProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.PayloadTooLarge,
                $"Serialized envelope exceeds {NotificationProtocolBounds.MaxEnvelopeBytes} UTF-8 bytes.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateNotificationKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) ||
            key.Length > NotificationProtocolBounds.MaxKeyLength ||
            ContainsStrictControlCharacters(key))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid notificationKey.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateStatus(NotificationStatusPayload? status, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (status is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Notification status payload is required.");
        }
        if (status.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (!TryParseStrictUtcTimestamp(status.UpdatedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "updatedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }
        if (string.IsNullOrWhiteSpace(status.Status) || ContainsStrictControlCharacters(status.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid notification status string.");
        }

        if (!status.PermissionGranted && status.ListenerBound)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "listenerBound cannot be true when permissionGranted is false.");
        }

        var expected = ResolveExpectedStatus(
            status.MirroringEnabled,
            status.PermissionGranted,
            status.Paused,
            status.ListenerBound);

        if (!string.Equals(status.Status, expected, StringComparison.Ordinal))
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"Notification status '{status.Status}' is inconsistent with flags (expected '{expected}').");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidatePost(NotificationPostPayload? post, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (post is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Notification post payload is required.");
        }
        var keyCheck = ValidateNotificationKey(post.NotificationKey);
        if (!keyCheck.IsValid) return keyCheck;
        if (post.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (string.IsNullOrWhiteSpace(post.PackageName) ||
            post.PackageName.Length > NotificationProtocolBounds.MaxPackageLength ||
            ContainsStrictControlCharacters(post.PackageName))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid packageName.");
        }
        if (string.IsNullOrWhiteSpace(post.AppName) ||
            post.AppName.Length > NotificationProtocolBounds.MaxAppNameLength ||
            ContainsStrictControlCharacters(post.AppName))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid appName.");
        }
        if (post.Title is not null &&
            (post.Title.Length > NotificationProtocolBounds.MaxTitleLength || ContainsDisallowedTextControlCharacters(post.Title)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid notification title.");
        }
        if (post.Text is not null &&
            (post.Text.Length > NotificationProtocolBounds.MaxTextLength || ContainsDisallowedTextControlCharacters(post.Text)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid notification text.");
        }
        if (post.SubText is not null &&
            (post.SubText.Length > NotificationProtocolBounds.MaxSubTextLength || ContainsDisallowedTextControlCharacters(post.SubText)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid notification subText.");
        }
        if (post.ReplyActionLabel is not null &&
            (post.ReplyActionLabel.Length > NotificationProtocolBounds.MaxReplyActionLabelLength || ContainsStrictControlCharacters(post.ReplyActionLabel)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid replyActionLabel.");
        }

        var combinedUtf8 =
            Encoding.UTF8.GetByteCount(post.NotificationKey) +
            Encoding.UTF8.GetByteCount(post.PackageName) +
            Encoding.UTF8.GetByteCount(post.AppName) +
            Encoding.UTF8.GetByteCount(post.Title ?? string.Empty) +
            Encoding.UTF8.GetByteCount(post.Text ?? string.Empty) +
            Encoding.UTF8.GetByteCount(post.SubText ?? string.Empty);
        if (combinedUtf8 > NotificationProtocolBounds.MaxCombinedFieldsUtf8Bytes)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.PayloadTooLarge,
                $"Combined notification fields ({combinedUtf8} UTF-8 bytes) exceed {NotificationProtocolBounds.MaxCombinedFieldsUtf8Bytes} byte limit.");
        }

        if (!TryParseStrictUtcTimestamp(post.PostedAtUtc, out var postedAt))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "postedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }

        if (post.IsSnapshot)
        {
            if (!ProtocolValidator.ValidateTransferId(post.SyncId).IsValid)
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Snapshot post requires a valid syncId.");
            }
        }
        else if (post.SyncId is not null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Live notification post must not specify syncId.");
        }

        if (!ProtocolValidator.IsValidSha256Hex(post.ContentHash))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid notification contentHash format.");
        }

        var expectedHash = ComputeCanonicalContentHash(
            post.NotificationKey,
            post.PackageName,
            post.AppName,
            post.Title,
            post.Text,
            post.SubText,
            postedAt,
            post.CanDismiss);
        if (!string.Equals(post.ContentHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Notification contentHash mismatch.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateRemove(NotificationRemovePayload? remove, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (remove is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Notification remove payload is required.");
        }
        if (remove.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (!AllowedRemoveReasons.Contains(remove.Reason))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid notification removal reason.");
        }
        if (remove.NotificationKeys is null ||
            remove.NotificationKeys.Count == 0 ||
            remove.NotificationKeys.Count > NotificationProtocolBounds.MaxDismissBatchSize)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"notificationKeys must contain 1..{NotificationProtocolBounds.MaxDismissBatchSize} entries.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in remove.NotificationKeys)
        {
            var keyCheck = ValidateNotificationKey(key);
            if (!keyCheck.IsValid) return keyCheck;
            if (!seen.Add(key))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Duplicate notificationKey in notification.remove.");
            }
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateSync(NotificationSyncPayload? sync, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (sync is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Notification sync payload is required.");
        }
        if (string.Equals(sync.Action, NotificationSyncActions.RequestSnapshot, StringComparison.Ordinal) ||
            string.Equals(sync.Action, NotificationSyncActions.RequestEnable, StringComparison.Ordinal))
        {
            return ValidationResult.Ok();
        }
        if (!string.Equals(sync.Action, NotificationSyncActions.Snapshot, StringComparison.Ordinal))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported notification.sync action.");
        }
        if (sync.SequenceNumber is null || sync.SequenceNumber.Value < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Snapshot sync frames require sequenceNumber >= 1.");
        }
        if (!ProtocolValidator.ValidateTransferId(sync.SyncId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Snapshot sync frames require a valid syncId.");
        }

        switch (sync.Stage)
        {
            case NotificationSyncStages.Begin:
                if (sync.TotalSnapshotKeys is null ||
                    sync.TotalSnapshotKeys.Value < 0 ||
                    sync.TotalSnapshotKeys.Value > NotificationProtocolBounds.MaxManagedNotificationsPerDevice)
                {
                    return ValidationResult.Fail(
                        ProtocolErrorCodes.InvalidEnvelope,
                        $"totalSnapshotKeys must be 0..{NotificationProtocolBounds.MaxManagedNotificationsPerDevice}.");
                }
                if (sync.ExpectedItemCount != sync.TotalSnapshotKeys.Value)
                {
                    return ValidationResult.Fail(
                        ProtocolErrorCodes.InvalidEnvelope,
                        "expectedItemCount must equal totalSnapshotKeys in snapshot begin.");
                }
                if (sync.TotalManifestChunks is null)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "totalManifestChunks is required in snapshot begin.");
                }
                if (sync.TotalSnapshotKeys.Value == 0)
                {
                    if (sync.TotalManifestChunks.Value != 0)
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Empty snapshot must declare totalManifestChunks = 0.");
                    }
                }
                else if (sync.TotalManifestChunks.Value < 1 || sync.TotalManifestChunks.Value > sync.TotalSnapshotKeys.Value)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid totalManifestChunks for non-empty snapshot.");
                }
                return ValidationResult.Ok();

            case NotificationSyncStages.ManifestChunk:
                if (sync.TotalManifestChunks is null ||
                    sync.TotalManifestChunks.Value < 1 ||
                    sync.TotalManifestChunks.Value > NotificationProtocolBounds.MaxManagedNotificationsPerDevice ||
                    sync.ChunkIndex is null ||
                    sync.ChunkIndex.Value < 0 ||
                    sync.ChunkIndex.Value >= sync.TotalManifestChunks.Value)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid manifest chunk index or count.");
                }
                if (sync.SnapshotKeys is null ||
                    sync.SnapshotKeys.Count == 0 ||
                    sync.SnapshotKeys.Count > NotificationProtocolBounds.MaxManifestChunkKeys)
                {
                    return ValidationResult.Fail(
                        ProtocolErrorCodes.InvalidEnvelope,
                        $"snapshotKeys must contain 1..{NotificationProtocolBounds.MaxManifestChunkKeys} entries.");
                }
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in sync.SnapshotKeys)
                {
                    var keyCheck = ValidateNotificationKey(key);
                    if (!keyCheck.IsValid) return keyCheck;
                    if (!seenKeys.Add(key))
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Duplicate notificationKey in manifest_chunk.");
                    }
                }
                return ValidationResult.Ok();

            case NotificationSyncStages.End:
                if (sync.Complete != true)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Snapshot end stage requires complete = true.");
                }
                if (sync.TotalSnapshotKeys is null ||
                    sync.TotalSnapshotKeys.Value < 0 ||
                    sync.TotalSnapshotKeys.Value > NotificationProtocolBounds.MaxManagedNotificationsPerDevice ||
                    sync.ExpectedItemCount != sync.TotalSnapshotKeys.Value ||
                    sync.SentItemCount != sync.TotalSnapshotKeys.Value)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Snapshot end counts are inconsistent.");
                }
                if (sync.TotalManifestChunks is { } endChunks)
                {
                    if (sync.TotalSnapshotKeys.Value == 0 && endChunks != 0)
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Empty snapshot end cannot declare non-zero totalManifestChunks.");
                    }
                    if (sync.TotalSnapshotKeys.Value > 0 && (endChunks < 1 || endChunks > sync.TotalSnapshotKeys.Value))
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Snapshot end totalManifestChunks out of range.");
                    }
                }
                return ValidationResult.Ok();

            case NotificationSyncStages.Abort:
                if (sync.Complete == true)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Snapshot abort stage cannot declare complete = true.");
                }
                if (sync.Reason is not null &&
                    (sync.Reason.Length > NotificationProtocolBounds.MaxReasonLength || ContainsStrictControlCharacters(sync.Reason)))
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid snapshot abort reason.");
                }
                return ValidationResult.Ok();

            default:
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported notification.sync stage.");
        }
    }

    public static ValidationResult ValidateDismiss(
        NotificationDismissPayload? dismiss,
        string? envelopeId,
        int? serializedEnvelopeBytes = null) =>
        ValidateSingleKeyAction(dismiss, envelopeId, serializedEnvelopeBytes, MessageTypes.NotificationDismiss);

    public static ValidationResult ValidateMarkRead(
        NotificationDismissPayload? markRead,
        string? envelopeId,
        int? serializedEnvelopeBytes = null) =>
        ValidateSingleKeyAction(markRead, envelopeId, serializedEnvelopeBytes, MessageTypes.NotificationMarkRead);

    private static ValidationResult ValidateSingleKeyAction(
        NotificationDismissPayload? payload,
        string? envelopeId,
        int? serializedEnvelopeBytes,
        string messageTypeLabel)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"{messageTypeLabel} requires valid envelope id.");
        }
        return payload is null
            ? ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Payload for {messageTypeLabel} is required.")
            : ValidateNotificationKey(payload.NotificationKey);
    }

    public static ValidationResult ValidateDismissAll(
        NotificationDismissAllPayload? dismissAll,
        string? envelopeId,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "notification.dismiss_all requires valid envelope id.");
        }
        if (dismissAll is null ||
            dismissAll.NotificationKeys is null ||
            dismissAll.NotificationKeys.Count == 0 ||
            dismissAll.NotificationKeys.Count > NotificationProtocolBounds.MaxDismissBatchSize)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"notificationKeys must contain 1..{NotificationProtocolBounds.MaxDismissBatchSize} entries.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in dismissAll.NotificationKeys)
        {
            var keyCheck = ValidateNotificationKey(key);
            if (!keyCheck.IsValid) return keyCheck;
            if (!seen.Add(key))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Duplicate notificationKey in notification.dismiss_all.");
            }
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateDismissAck(
        NotificationDismissAckPayload? ack,
        string? replyTo,
        int? serializedEnvelopeBytes = null) =>
        ValidateKeyActionAck(ack, replyTo, serializedEnvelopeBytes, MessageTypes.NotificationDismissAck);

    public static ValidationResult ValidateMarkReadAck(
        NotificationDismissAckPayload? ack,
        string? replyTo,
        int? serializedEnvelopeBytes = null) =>
        ValidateKeyActionAck(ack, replyTo, serializedEnvelopeBytes, MessageTypes.NotificationMarkReadAck);

    private static ValidationResult ValidateKeyActionAck(
        NotificationDismissAckPayload? ack,
        string? replyTo,
        int? serializedEnvelopeBytes,
        string ackTypeLabel)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (!ProtocolValidator.ValidateTransferId(replyTo).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"{ackTypeLabel} requires envelope replyTo.");
        }
        if (ack is null ||
            ack.Results is null ||
            ack.Results.Count == 0 ||
            ack.Results.Count > NotificationProtocolBounds.MaxDismissBatchSize)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"{ackTypeLabel} results must contain 1..{NotificationProtocolBounds.MaxDismissBatchSize} entries.");
        }
        if (ack.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in ack.Results)
        {
            if (item is null)
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Ack result item cannot be null.");
            }
            var keyCheck = ValidateNotificationKey(item.NotificationKey);
            if (!keyCheck.IsValid) return keyCheck;
            if (!seen.Add(item.NotificationKey))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Duplicate notificationKey in {ackTypeLabel}.");
            }
            if (!AllowedDismissAckStatuses.Contains(item.Status))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Invalid ack status '{item.Status}'.");
            }
            if (item.Reason is not null &&
                (item.Reason.Length > NotificationProtocolBounds.MaxReasonLength || ContainsStrictControlCharacters(item.Reason)))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid ack reason.");
            }
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateReply(
        NotificationReplyPayload? reply,
        string? envelopeId,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "notification.reply requires valid envelope id.");
        }
        if (reply is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Payload for notification.reply is required.");
        }
        var keyCheck = ValidateNotificationKey(reply.NotificationKey);
        if (!keyCheck.IsValid) return keyCheck;
        if (string.IsNullOrWhiteSpace(reply.ReplyText) ||
            reply.ReplyText.Length > NotificationProtocolBounds.MaxReplyTextLength ||
            Encoding.UTF8.GetByteCount(reply.ReplyText) > NotificationProtocolBounds.MaxReplyTextUtf8Bytes ||
            ContainsDisallowedTextControlCharacters(reply.ReplyText))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid replyText.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateReplyAck(
        NotificationReplyAckPayload? ack,
        string? replyTo,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;
        if (!ProtocolValidator.ValidateTransferId(replyTo).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "notification.reply.ack requires envelope replyTo.");
        }
        if (ack is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Payload for notification.reply.ack is required.");
        }
        var keyCheck = ValidateNotificationKey(ack.NotificationKey);
        if (!keyCheck.IsValid) return keyCheck;
        if (ack.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (!AllowedReplyAckStatuses.Contains(ack.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Invalid reply ack status '{ack.Status}'.");
        }
        if (ack.Reason is not null &&
            (ack.Reason.Length > NotificationProtocolBounds.MaxReasonLength || ContainsStrictControlCharacters(ack.Reason)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid reply ack reason.");
        }
        return ValidationResult.Ok();
    }
}
