namespace Nexus.Core.Protocol;

/// <summary>
/// Validation result for protocol envelopes and handshake payloads.
/// </summary>
public sealed record ValidationResult(bool IsValid, string? ErrorCode = null, string? ErrorMessage = null)
{
    public static ValidationResult Ok() => new(true);
    public static ValidationResult Fail(string code, string message) => new(false, code, message);
}

/// <summary>
/// Validates Nexus protocol envelopes and handshake payloads against structural and security bounds.
/// </summary>
public static class ProtocolValidator
{
    public const int MaxTypeLength = 64;
    public const int MaxIdLength = 64;
    public const int MaxDeviceIdLength = 128;
    public const int MaxDeviceNameLength = 64;
    public const int MaxDeviceKindLength = 32;
    public const int MaxChatTextLength = 2000;
    public const int MaxCapabilitiesCount = 64;
    public const int MaxCapabilityNameLength = 64;
    public const int MaxClipboardTextLength = 8 * 1024;
    public const int MaxClipboardUtf8Bytes = 12 * 1024;
    public const int MaxClipboardEnvelopeBytes = 16 * 1024;

    public static bool ContainsControlCharacters(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch)) return true;
        }
        return false;
    }

    public static string SanitizeForLog(string? value, int maxLength = 64)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new System.Text.StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value)
        {
            if (sb.Length >= maxLength) break;
            sb.Append(char.IsControl(ch) ? '?' : ch);
        }
        return sb.ToString();
    }

    public static ValidationResult ValidateChatMessage(ChatMessagePayload? chat)
    {
        if (chat is null || string.IsNullOrWhiteSpace(chat.Text) || chat.Text.Length > MaxChatTextLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Chat text must be 1..{MaxChatTextLength} characters.");
        }
        if (ContainsControlCharacters(chat.Sender))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Chat sender cannot contain control characters.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateSessionDisconnect(SessionDisconnectPayload? payload)
    {
        if (payload?.Reason is not null)
        {
            if (payload.Reason.Length > MaxTypeLength || ContainsControlCharacters(payload.Reason))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid disconnect reason.");
            }
        }
        return ValidationResult.Ok();
    }

    public static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 64) return false;
        foreach (var ch in hex)
        {
            var isHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    public static ValidationResult ValidateTransferId(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId) || transferId.Length > MaxIdLength || ContainsControlCharacters(transferId))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid transferId.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateFileOffer(FileOfferPayload? offer)
    {
        if (offer is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "File offer payload is required.");
        }
        var idCheck = ValidateTransferId(offer.TransferId);
        if (!idCheck.IsValid) return idCheck;
        if (string.IsNullOrWhiteSpace(offer.FileName) || offer.FileName.Length > 255 || ContainsControlCharacters(offer.FileName))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid file name.");
        }
        if (offer.FileSizeBytes < 0)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "File size cannot be negative.");
        }
        if (offer.IsDirectory && offer.FileSizeBytes != 0)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Directory offer must have zero byte size.");
        }
        if (offer.RelativePath is not null && !FileNameSanitizer.TrySanitizeRelativePath(offer.RelativePath, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid or unsafe relative path.");
        }
        if (offer.ResumeFromOffset is < 0)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Resume offset cannot be negative.");
        }
        if (offer.ResumeFromOffset.HasValue && offer.ResumeFromOffset.Value > offer.FileSizeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Resume offset cannot exceed file size.");
        }
        if (offer.SourceFingerprint is not null && (offer.SourceFingerprint.Length > 128 || ContainsControlCharacters(offer.SourceFingerprint)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid source fingerprint.");
        }
        if (offer.Sha256Hex is not null && !IsValidSha256Hex(offer.Sha256Hex))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid SHA-256 hex digest.");
        }
        if (offer.ClipboardAction is not null &&
            offer.ClipboardAction is not (ClipboardTransferActions.ClipboardImage or ClipboardTransferActions.ClipboardFiles))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid clipboardAction.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateFileAccept(FileAcceptPayload? accept)
    {
        if (accept is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "File accept payload is required.");
        }
        var idCheck = ValidateTransferId(accept.TransferId);
        if (!idCheck.IsValid) return idCheck;
        if (accept.ResumeOffsetBytes is < 0)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Resume offset cannot be negative.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateFilePause(FilePausePayload? pause)
    {
        if (pause is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "File pause payload is required.");
        }
        var idCheck = ValidateTransferId(pause.TransferId);
        if (!idCheck.IsValid) return idCheck;
        if (pause.Reason is not null && (pause.Reason.Length > MaxTypeLength || ContainsControlCharacters(pause.Reason)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid pause reason.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateFileResume(FileResumePayload? resume)
    {
        if (resume is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "File resume payload is required.");
        }
        var idCheck = ValidateTransferId(resume.TransferId);
        if (!idCheck.IsValid) return idCheck;
        if (resume.ExpectedOffsetBytes is < 0)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Expected offset cannot be negative.");
        }
        if (resume.SourceFingerprint is not null && (resume.SourceFingerprint.Length > 128 || ContainsControlCharacters(resume.SourceFingerprint)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid source fingerprint.");
        }
        return ValidationResult.Ok();
    }

    public static string ComputeUtf8Sha256Hex(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    public static ValidationResult ValidateClipboardSync(ClipboardSyncPayload? clipboard, int? serializedEnvelopeBytes = null)
    {
        if (clipboard is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Clipboard payload is required.");
        }
        if (serializedEnvelopeBytes is > MaxClipboardEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, $"Clipboard envelope exceeds {MaxClipboardEnvelopeBytes} bytes.");
        }
        var idCheck = ValidateTransferId(clipboard.SyncId);
        if (!idCheck.IsValid) return idCheck;
        if (clipboard.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Clipboard sequenceNumber must be >= 1.");
        }
        if (!string.Equals(clipboard.ContentType, "text/plain", StringComparison.Ordinal) &&
            !string.Equals(clipboard.ContentType, "text/html", StringComparison.Ordinal))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.UnsupportedType, "Unsupported clipboard contentType.");
        }
        if (clipboard.IsSensitive)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.Forbidden, "Sensitive clipboard content cannot be synced.");
        }
        if (string.IsNullOrEmpty(clipboard.Text) || clipboard.Text.Length > MaxClipboardTextLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, $"Clipboard text must be 1..{MaxClipboardTextLength} characters.");
        }
        var totalUtf8Bytes = System.Text.Encoding.UTF8.GetByteCount(clipboard.Text) +
            (clipboard.HtmlText is not null ? System.Text.Encoding.UTF8.GetByteCount(clipboard.HtmlText) : 0);
        if (totalUtf8Bytes > MaxClipboardUtf8Bytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, $"Clipboard UTF-8 payload exceeds {MaxClipboardUtf8Bytes} bytes.");
        }
        if (string.IsNullOrWhiteSpace(clipboard.OriginDeviceId) || clipboard.OriginDeviceId.Length > MaxDeviceIdLength || ContainsControlCharacters(clipboard.OriginDeviceId))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid originDeviceId.");
        }
        if (!IsValidSha256Hex(clipboard.ContentHash) ||
            !string.Equals(clipboard.ContentHash, ComputeUtf8Sha256Hex(clipboard.Text), StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Clipboard contentHash mismatch.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateClipboardAck(ClipboardAckPayload? ack)
    {
        if (ack is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Clipboard ack payload is required.");
        }
        var idCheck = ValidateTransferId(ack.SyncId);
        if (!idCheck.IsValid) return idCheck;
        if (ack.Status is not null)
        {
            var validStatus = ack.Status is ClipboardAckStatuses.Applied
                or ClipboardAckStatuses.PendingManualCopy
                or ClipboardAckStatuses.Rejected
                or ClipboardAckStatuses.Unsupported;
            if (!validStatus)
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid clipboard ack status.");
            }
            if (ack.Applied != string.Equals(ack.Status, ClipboardAckStatuses.Applied, StringComparison.Ordinal))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Clipboard ack applied flag must match its status.");
            }
        }
        if (ack.Reason is not null && (ack.Reason.Length > MaxTypeLength || ContainsControlCharacters(ack.Reason)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid clipboard ack reason.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateFileComplete(FileCompletePayload? complete)
    {
        if (complete is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "File complete payload is required.");
        }
        var idCheck = ValidateTransferId(complete.TransferId);
        if (!idCheck.IsValid) return idCheck;
        if (complete.BytesTransferred < 0 || !IsValidSha256Hex(complete.Sha256Hex))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid completion byte count or SHA-256 digest.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateEnvelope(ProtocolEnvelope? envelope)
    {
        if (envelope is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Envelope is required.");
        }

        if (envelope.V < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.IncompatibleVersion, "Envelope version 'v' must be >= 1.");
        }

        if (string.IsNullOrWhiteSpace(envelope.Type) || envelope.Type.Length > MaxTypeLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Envelope 'type' must be 1..{MaxTypeLength} characters.");
        }

        if (string.IsNullOrWhiteSpace(envelope.Id) || envelope.Id.Length > MaxIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Envelope 'id' must be 1..{MaxIdLength} characters.");
        }

        if (envelope.ReplyTo is not null && (string.IsNullOrWhiteSpace(envelope.ReplyTo) || envelope.ReplyTo.Length > MaxIdLength))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Envelope 'replyTo' must be 1..{MaxIdLength} characters when provided.");
        }

        if (envelope.TimestampUtc == default)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Envelope 'timestampUtc' is required.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateHello(HelloPayload? hello)
    {
        if (hello is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Hello payload is required.");
        }

        var range = new VersionRange(hello.ProtocolVersion, hello.MinProtocolVersion);
        if (!range.IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.IncompatibleVersion, "Invalid protocolVersion / minProtocolVersion range.");
        }

        return ValidatePeerMetadata(hello.DeviceId, hello.DeviceName, hello.Capabilities);
    }

    public static ValidationResult ValidateWelcome(WelcomePayload? welcome)
    {
        if (welcome is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Welcome payload is required.");
        }

        var range = new VersionRange(welcome.ProtocolVersion, welcome.MinProtocolVersion);
        if (!range.IsValid || welcome.SelectedVersion < welcome.MinProtocolVersion || welcome.SelectedVersion > welcome.ProtocolVersion)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.IncompatibleVersion, "Invalid selectedVersion or version range.");
        }

        return ValidatePeerMetadata(welcome.DeviceId, welcome.DeviceName, welcome.Capabilities);
    }

    private static ValidationResult ValidatePeerMetadata(
        string? deviceId,
        string? deviceName,
        IReadOnlyList<string>? capabilities)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > MaxDeviceIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"deviceId must be 1..{MaxDeviceIdLength} characters.");
        }

        if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > MaxDeviceNameLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"deviceName must be 1..{MaxDeviceNameLength} characters.");
        }

        if (capabilities is null || capabilities.Count > MaxCapabilitiesCount)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"capabilities must be non-null and <= {MaxCapabilitiesCount} entries.");
        }

        foreach (var cap in capabilities)
        {
            if (string.IsNullOrWhiteSpace(cap) || cap.Length > MaxCapabilityNameLength)
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Each capability must be 1..{MaxCapabilityNameLength} characters.");
            }
        }

        return ValidationResult.Ok();
    }
}
