using System.Security.Cryptography;
using System.Text.Json;

namespace Nexus.Core.Protocol;

public static class MediaControlsProtocolBounds
{
    public const int MaxEnvelopeBytes = NotificationProtocolBounds.MaxEnvelopeBytes;
    public const int SafeTargetEnvelopeBytes = NotificationProtocolBounds.SafeSplitBudgetBytes;
    public const int MaxSessionsPerState = 8;
    public const int MaxSessionKeyLength = 64;
    public const int MaxPackageNameLength = 128;
    public const int MaxAppNameLength = 80;
    public const int MaxTitleLength = 256;
    public const int MaxArtistLength = 160;
    public const int MaxAlbumLength = 160;
    public const int MaxDetailLength = 128;
    public const int MaxReasonLength = 32;
    public const int MaxSupportedCommandsPerSession = 9;
    public const int MinArtworkDimensionPx = 16;
    public const int MaxArtworkDimensionPx = 256;
    public const int AndroidTargetArtworkDimensionPx = 96;
    public const int MaxEncodedArtworkBytes = 8 * 1024;
    public const int MaxArtworkBase64Length = 10_924;
    public const long MaxDecodedBitmapBytes = 256L * 1024L;
    public const int ArtworkHashHexLength = 64;
    public const long MaxPositionMs = 86_400_000L;
    public const long MaxDurationMs = 86_400_000L;
    public const long MinSeekDeltaMs = 1_000L;
    public const long MaxSeekDeltaMs = 300_000L;
    public const long DefaultSeekDeltaMs = 10_000L;
    public const double MaxPlaybackSpeed = 8.0;
}

public static class MediaSharingStatuses
{
    public const string Enabled = "enabled";
    public const string SharingPaused = "sharing_paused";
    public const string Disabled = "disabled";
    public const string PermissionDenied = "permission_denied";
    public const string ListenerDisconnected = "listener_disconnected";
}

public static class MediaSharingStatusReasons
{
    public const string SessionStart = "session_start";
    public const string SessionChanged = "session_changed";
    public const string UserDisabled = "user_disabled";
    public const string UserEnabled = "user_enabled";
    public const string PermissionRevoked = "permission_revoked";
    public const string ListenerReconnecting = "listener_reconnecting";
}

public static class MediaPlaybackStates
{
    public const string Playing = "playing";
    public const string Paused = "paused";
    public const string Stopped = "stopped";
    public const string Buffering = "buffering";
    public const string Connecting = "connecting";
    public const string Error = "error";
    public const string None = "none";
    public const string Unknown = "unknown";
}

public static class MediaCommands
{
    public const string Play = "play";
    public const string Pause = "pause";
    public const string TogglePlayPause = "toggle_play_pause";
    public const string Next = "next";
    public const string Previous = "previous";
    public const string Stop = "stop";
    public const string SeekTo = "seek_to";
    public const string SeekForward = "seek_forward";
    public const string SeekBackward = "seek_backward";
}

public static class MediaCommandAckStatuses
{
    public const string Executed = "executed";
    public const string Unsupported = "unsupported";
    public const string SessionNotFound = "session_not_found";
    public const string PermissionDenied = "permission_denied";
    public const string ListenerDisconnected = "listener_disconnected";
    public const string Disabled = "disabled";
    public const string SharingPaused = "sharing_paused";
    public const string RateLimited = "rate_limited";
    public const string InvalidParameter = "invalid_parameter";
    public const string Failed = "failed";
}

public static class MediaArtworkMimeTypes
{
    public const string Jpeg = "image/jpeg";
    public const string Png = "image/png";
}

public static class MediaRequestReasons
{
    public const string ManualRefresh = "manual_refresh";
    public const string Reconnect = "reconnect";
    public const string UserEnabled = "user_enabled";
    public const string ArtworkMissing = "artwork_missing";
}

public sealed record MediaStatusPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string SharingStatus,
    bool PermissionGranted,
    bool ListenerBound,
    bool SharingEnabled,
    bool SharingPaused,
    bool MetadataRedacted = false,
    string? Reason = null);

public sealed record MediaSessionItem(
    string SessionKey,
    string PackageName,
    string AppName,
    string PlaybackState,
    string? Title = null,
    string? Artist = null,
    string? Album = null,
    long? PositionMs = null,
    long? DurationMs = null,
    double? PlaybackSpeed = null,
    string? PositionUpdatedAtUtc = null,
    string? ArtworkHash = null,
    IReadOnlyList<string>? SupportedCommands = null);

public sealed record MediaStatePayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string? ActiveSessionKey = null,
    bool Truncated = false,
    IReadOnlyList<MediaSessionItem>? Sessions = null);

public sealed record MediaArtworkPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string SessionKey,
    string ArtworkHash,
    string MimeType,
    int Width,
    int Height,
    string DataBase64);

public sealed record MediaCommandPayload(
    string SessionKey,
    string Command,
    long? PositionMs = null,
    long? DeltaMs = null);

public sealed record MediaCommandAckPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string SessionKey,
    string Command,
    string Status,
    string? Detail = null);

public sealed record MediaRequestPayload(
    string Reason,
    string? SessionKey = null,
    string? ArtworkHash = null);

/// <summary>
/// Validates <c>media.controls.v1</c> payloads, status precedence invariants, bounded metadata,
/// command parameters, container headers, and SHA-256 hashes computed over encoded artwork bytes.
/// </summary>
public static class MediaControlsProtocolValidator
{
    private static readonly HashSet<string> AllowedSharingStatuses = new(StringComparer.Ordinal)
    {
        MediaSharingStatuses.Enabled,
        MediaSharingStatuses.SharingPaused,
        MediaSharingStatuses.Disabled,
        MediaSharingStatuses.PermissionDenied,
        MediaSharingStatuses.ListenerDisconnected
    };

    private static readonly HashSet<string> AllowedStatusReasons = new(StringComparer.Ordinal)
    {
        MediaSharingStatusReasons.SessionStart,
        MediaSharingStatusReasons.SessionChanged,
        MediaSharingStatusReasons.UserDisabled,
        MediaSharingStatusReasons.UserEnabled,
        MediaSharingStatusReasons.PermissionRevoked,
        MediaSharingStatusReasons.ListenerReconnecting
    };

    private static readonly HashSet<string> AllowedPlaybackStates = new(StringComparer.Ordinal)
    {
        MediaPlaybackStates.Playing,
        MediaPlaybackStates.Paused,
        MediaPlaybackStates.Stopped,
        MediaPlaybackStates.Buffering,
        MediaPlaybackStates.Connecting,
        MediaPlaybackStates.Error,
        MediaPlaybackStates.None,
        MediaPlaybackStates.Unknown
    };

    private static readonly HashSet<string> AllowedCommands = new(StringComparer.Ordinal)
    {
        MediaCommands.Play,
        MediaCommands.Pause,
        MediaCommands.TogglePlayPause,
        MediaCommands.Next,
        MediaCommands.Previous,
        MediaCommands.Stop,
        MediaCommands.SeekTo,
        MediaCommands.SeekForward,
        MediaCommands.SeekBackward
    };

    private static readonly HashSet<string> AllowedAckStatuses = new(StringComparer.Ordinal)
    {
        MediaCommandAckStatuses.Executed,
        MediaCommandAckStatuses.Unsupported,
        MediaCommandAckStatuses.SessionNotFound,
        MediaCommandAckStatuses.PermissionDenied,
        MediaCommandAckStatuses.ListenerDisconnected,
        MediaCommandAckStatuses.Disabled,
        MediaCommandAckStatuses.SharingPaused,
        MediaCommandAckStatuses.RateLimited,
        MediaCommandAckStatuses.InvalidParameter,
        MediaCommandAckStatuses.Failed
    };

    private static readonly HashSet<string> AllowedMimeTypes = new(StringComparer.Ordinal)
    {
        MediaArtworkMimeTypes.Jpeg,
        MediaArtworkMimeTypes.Png
    };

    private static readonly HashSet<string> AllowedRequestReasons = new(StringComparer.Ordinal)
    {
        MediaRequestReasons.ManualRefresh,
        MediaRequestReasons.Reconnect,
        MediaRequestReasons.UserEnabled,
        MediaRequestReasons.ArtworkMissing
    };

    public static string ResolveExpectedSharingStatus(
        bool sharingEnabled,
        bool permissionGranted,
        bool sharingPaused,
        bool listenerBound)
    {
        if (!sharingEnabled) return MediaSharingStatuses.Disabled;
        if (!permissionGranted) return MediaSharingStatuses.PermissionDenied;
        if (!listenerBound) return MediaSharingStatuses.ListenerDisconnected;
        if (sharingPaused) return MediaSharingStatuses.SharingPaused;
        return MediaSharingStatuses.Enabled;
    }

    public static bool IsValidSessionKey(string? sessionKey)
    {
        if (string.IsNullOrEmpty(sessionKey) ||
            sessionKey.Length > MediaControlsProtocolBounds.MaxSessionKeyLength)
        {
            return false;
        }
        foreach (var ch in sessionKey)
        {
            var ok = (ch >= 'a' && ch <= 'z') ||
                     (ch >= 'A' && ch <= 'Z') ||
                     (ch >= '0' && ch <= '9') ||
                     ch == '_' ||
                     ch == '-';
            if (!ok) return false;
        }
        return true;
    }

    public static bool IsValidLowercaseSha256Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != MediaControlsProtocolBounds.ArtworkHashHexLength)
        {
            return false;
        }
        foreach (var ch in hex)
        {
            var isHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!isHex) return false;
        }
        return true;
    }

    public static string ComputeEncodedArtworkSha256Hex(ReadOnlySpan<byte> encodedBytes)
    {
        var hash = SHA256.HashData(encodedBytes);
        return Convert.ToHexStringLower(hash);
    }

    public static ValidationResult ValidateStatus(MediaStatusPayload? payload, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.status payload is required.");
        }
        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }
        if (!AllowedSharingStatuses.Contains(payload.SharingStatus))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid sharingStatus.");
        }
        if (!payload.PermissionGranted && payload.ListenerBound)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "listenerBound cannot be true when permissionGranted is false.");
        }
        var expected = ResolveExpectedSharingStatus(
            payload.SharingEnabled,
            payload.PermissionGranted,
            payload.SharingPaused,
            payload.ListenerBound);
        if (!string.Equals(payload.SharingStatus, expected, StringComparison.Ordinal))
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"sharingStatus '{payload.SharingStatus}' disagrees with precedence status '{expected}'.");
        }
        if (payload.Reason is not null &&
            (payload.Reason.Length > MediaControlsProtocolBounds.MaxReasonLength ||
             ProtocolValidator.ContainsControlCharacters(payload.Reason) ||
             !AllowedStatusReasons.Contains(payload.Reason)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid media.status reason.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateState(MediaStatePayload? payload, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.state payload is required.");
        }
        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }
        if (payload.Sessions is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sessions array is required.");
        }
        if (payload.Sessions.Count > MediaControlsProtocolBounds.MaxSessionsPerState)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"sessions cannot exceed {MediaControlsProtocolBounds.MaxSessionsPerState}.");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in payload.Sessions)
        {
            var itemCheck = ValidateSessionItem(item);
            if (!itemCheck.IsValid) return itemCheck;
            if (!seenKeys.Add(item.SessionKey))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Duplicate sessionKey in media.state.");
            }
        }

        if (payload.ActiveSessionKey is not null &&
            (!IsValidSessionKey(payload.ActiveSessionKey) || !seenKeys.Contains(payload.ActiveSessionKey)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "activeSessionKey must match a session in sessions.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateSessionItem(MediaSessionItem? item)
    {
        if (item is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Media session item cannot be null.");
        }
        if (!IsValidSessionKey(item.SessionKey))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid sessionKey.");
        }
        if (string.IsNullOrWhiteSpace(item.PackageName) ||
            item.PackageName.Length > MediaControlsProtocolBounds.MaxPackageNameLength ||
            ProtocolValidator.ContainsControlCharacters(item.PackageName))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid packageName.");
        }
        if (string.IsNullOrWhiteSpace(item.AppName) ||
            item.AppName.Length > MediaControlsProtocolBounds.MaxAppNameLength ||
            ProtocolValidator.ContainsControlCharacters(item.AppName))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid appName.");
        }
        if (!AllowedPlaybackStates.Contains(item.PlaybackState))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid playbackState.");
        }
        if (item.Title is not null &&
            (item.Title.Length > MediaControlsProtocolBounds.MaxTitleLength ||
             ProtocolValidator.ContainsControlCharacters(item.Title)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid media title.");
        }
        if (item.Artist is not null &&
            (item.Artist.Length > MediaControlsProtocolBounds.MaxArtistLength ||
             ProtocolValidator.ContainsControlCharacters(item.Artist)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid media artist.");
        }
        if (item.Album is not null &&
            (item.Album.Length > MediaControlsProtocolBounds.MaxAlbumLength ||
             ProtocolValidator.ContainsControlCharacters(item.Album)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid media album.");
        }
        if (item.PositionMs is < 0 or > MediaControlsProtocolBounds.MaxPositionMs)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "positionMs is out of range.");
        }
        if (item.DurationMs is < 0 or > MediaControlsProtocolBounds.MaxDurationMs)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "durationMs is out of range.");
        }
        if (item.PlaybackSpeed is { } speed &&
            (!double.IsFinite(speed) || speed < 0.0 || speed > MediaControlsProtocolBounds.MaxPlaybackSpeed))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "playbackSpeed is out of range.");
        }
        if (item.PositionUpdatedAtUtc is not null &&
            !NotificationProtocolValidator.TryParseStrictUtcTimestamp(item.PositionUpdatedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "positionUpdatedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }
        if (item.ArtworkHash is not null && !IsValidLowercaseSha256Hex(item.ArtworkHash))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "artworkHash must be 64 lowercase hex characters.");
        }
        if (item.SupportedCommands is not null)
        {
            if (item.SupportedCommands.Count > MediaControlsProtocolBounds.MaxSupportedCommandsPerSession)
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "supportedCommands exceeds bound.");
            }
            var uniqueCmds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cmd in item.SupportedCommands)
            {
                if (!AllowedCommands.Contains(cmd) || !uniqueCmds.Add(cmd))
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "supportedCommands contains invalid or duplicate entry.");
                }
            }
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateArtwork(
        MediaArtworkPayload? payload,
        out byte[]? encodedBytes,
        int? serializedEnvelopeBytes = null)
    {
        encodedBytes = null;
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.artwork payload is required.");
        }
        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }
        if (!IsValidSessionKey(payload.SessionKey))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid media.artwork sessionKey.");
        }
        if (!IsValidLowercaseSha256Hex(payload.ArtworkHash))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "artworkHash must be 64 lowercase hex characters.");
        }
        if (!AllowedMimeTypes.Contains(payload.MimeType))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported artwork mimeType.");
        }
        if (payload.Width < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
            payload.Width > MediaControlsProtocolBounds.MaxArtworkDimensionPx ||
            payload.Height < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
            payload.Height > MediaControlsProtocolBounds.MaxArtworkDimensionPx)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Artwork dimensions must be within 16..256 px.");
        }
        if ((long)payload.Width * payload.Height * 4L > MediaControlsProtocolBounds.MaxDecodedBitmapBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Artwork decoded memory footprint exceeds bound.");
        }
        if (string.IsNullOrWhiteSpace(payload.DataBase64) ||
            payload.DataBase64.Length > MediaControlsProtocolBounds.MaxArtworkBase64Length ||
            ProtocolValidator.ContainsControlCharacters(payload.DataBase64))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid or oversized artwork dataBase64.");
        }

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(payload.DataBase64);
        }
        catch (FormatException)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Malformed artwork dataBase64.");
        }

        if (decoded.Length == 0 || decoded.Length > MediaControlsProtocolBounds.MaxEncodedArtworkBytes)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.PayloadTooLarge,
                $"Encoded artwork bytes ({decoded.Length}) must be 1..{MediaControlsProtocolBounds.MaxEncodedArtworkBytes}.");
        }

        var actualHash = ComputeEncodedArtworkSha256Hex(decoded);
        if (!string.Equals(actualHash, payload.ArtworkHash, StringComparison.Ordinal))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "artworkHash does not match SHA-256 of encoded artwork bytes.");
        }

        if (!TryInspectImageHeaderDimensions(decoded, payload.MimeType, out var actualWidth, out var actualHeight, out var dimError))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, dimError ?? "Malformed image header.");
        }

        if (actualWidth != payload.Width || actualHeight != payload.Height)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"Declared artwork dimensions ({payload.Width}x{payload.Height}) do not match image header ({actualWidth}x{actualHeight}).");
        }

        encodedBytes = decoded;
        return ValidationResult.Ok();
    }

    public static bool TryInspectImageHeaderDimensions(
        ReadOnlySpan<byte> encodedBytes,
        string mimeType,
        out int width,
        out int height,
        out string? error)
    {
        width = 0;
        height = 0;
        error = null;

        if (string.Equals(mimeType, MediaArtworkMimeTypes.Png, StringComparison.Ordinal))
        {
            if (encodedBytes.Length < 24 ||
                encodedBytes[0] != 0x89 || encodedBytes[1] != 0x50 || encodedBytes[2] != 0x4E || encodedBytes[3] != 0x47 ||
                encodedBytes[4] != 0x0D || encodedBytes[5] != 0x0A || encodedBytes[6] != 0x1A || encodedBytes[7] != 0x0A)
            {
                error = "Invalid PNG magic header.";
                return false;
            }
            var chunkLen = ReadUInt32BigEndian(encodedBytes, 8);
            if (chunkLen != 13 ||
                encodedBytes[12] != (byte)'I' || encodedBytes[13] != (byte)'H' ||
                encodedBytes[14] != (byte)'D' || encodedBytes[15] != (byte)'R')
            {
                error = "PNG missing IHDR header.";
                return false;
            }
            var w = ReadUInt32BigEndian(encodedBytes, 16);
            var h = ReadUInt32BigEndian(encodedBytes, 20);
            if (w < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
                w > MediaControlsProtocolBounds.MaxArtworkDimensionPx ||
                h < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
                h > MediaControlsProtocolBounds.MaxArtworkDimensionPx)
            {
                error = $"PNG header dimensions ({w}x{h}) outside allowed 16..256 px bounds.";
                return false;
            }
            width = (int)w;
            height = (int)h;
            return (long)width * height * 4L <= MediaControlsProtocolBounds.MaxDecodedBitmapBytes;
        }

        if (string.Equals(mimeType, MediaArtworkMimeTypes.Jpeg, StringComparison.Ordinal))
        {
            if (encodedBytes.Length < 4 || encodedBytes[0] != 0xFF || encodedBytes[1] != 0xD8 || encodedBytes[2] != 0xFF)
            {
                error = "Invalid JPEG magic header.";
                return false;
            }

            var pos = 2;
            while (pos < encodedBytes.Length)
            {
                while (pos < encodedBytes.Length && encodedBytes[pos] != 0xFF) pos++;
                while (pos < encodedBytes.Length && encodedBytes[pos] == 0xFF) pos++;
                if (pos >= encodedBytes.Length) break;

                var marker = encodedBytes[pos++];
                if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
                {
                    continue;
                }
                if (marker == 0xD9 || marker == 0xDA)
                {
                    break;
                }
                if (pos + 2 > encodedBytes.Length) break;
                var segmentLen = (encodedBytes[pos] << 8) | encodedBytes[pos + 1];
                if (segmentLen < 2 || pos + segmentLen > encodedBytes.Length)
                {
                    error = "Truncated JPEG segment header.";
                    return false;
                }

                var isSof = marker is 0xC0 or 0xC1 or 0xC2 or 0xC3
                    or 0xC5 or 0xC6 or 0xC7
                    or 0xC9 or 0xCA or 0xCB
                    or 0xCD or 0xCE or 0xCF;
                if (isSof)
                {
                    if (segmentLen < 8 || pos + 7 > encodedBytes.Length)
                    {
                        error = "Malformed JPEG SOF header.";
                        return false;
                    }
                    var h = (encodedBytes[pos + 3] << 8) | encodedBytes[pos + 4];
                    var w = (encodedBytes[pos + 5] << 8) | encodedBytes[pos + 6];
                    if (w < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
                        w > MediaControlsProtocolBounds.MaxArtworkDimensionPx ||
                        h < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
                        h > MediaControlsProtocolBounds.MaxArtworkDimensionPx)
                    {
                        error = $"JPEG header dimensions ({w}x{h}) outside allowed 16..256 px bounds.";
                        return false;
                    }
                    width = w;
                    height = h;
                    return (long)width * height * 4L <= MediaControlsProtocolBounds.MaxDecodedBitmapBytes;
                }

                pos += segmentLen;
            }

            error = "JPEG SOF frame header not found.";
            return false;
        }

        error = "Unsupported artwork MIME type.";
        return false;
    }

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> bytes, int offset) =>
        ((uint)bytes[offset] << 24) |
        ((uint)bytes[offset + 1] << 16) |
        ((uint)bytes[offset + 2] << 8) |
        bytes[offset + 3];

    public static ValidationResult ValidateCommand(
        MediaCommandPayload? payload,
        string? envelopeId,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.command requires a valid envelope id.");
        }
        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.command payload is required.");
        }
        if (!IsValidSessionKey(payload.SessionKey))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid media.command sessionKey.");
        }
        if (!AllowedCommands.Contains(payload.Command))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Unsupported media command '{payload.Command}'.");
        }

        switch (payload.Command)
        {
            case MediaCommands.SeekTo:
                if (payload.PositionMs is null ||
                    payload.PositionMs < 0 ||
                    payload.PositionMs > MediaControlsProtocolBounds.MaxPositionMs ||
                    payload.DeltaMs is not null)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "seek_to requires valid positionMs and null deltaMs.");
                }
                break;

            case MediaCommands.SeekForward:
            case MediaCommands.SeekBackward:
                if (payload.PositionMs is not null)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"{payload.Command} must have null positionMs.");
                }
                if (payload.DeltaMs is { } delta &&
                    (delta < MediaControlsProtocolBounds.MinSeekDeltaMs || delta > MediaControlsProtocolBounds.MaxSeekDeltaMs))
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "deltaMs must be within 1,000..300,000 ms.");
                }
                break;

            default:
                if (payload.PositionMs is not null || payload.DeltaMs is not null)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"{payload.Command} does not accept positionMs or deltaMs.");
                }
                break;
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateCommandAck(
        MediaCommandAckPayload? payload,
        string? replyTo,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (!ProtocolValidator.ValidateTransferId(replyTo).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.command.ack requires valid replyTo.");
        }
        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.command.ack payload is required.");
        }
        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }
        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }
        if (!IsValidSessionKey(payload.SessionKey))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid sessionKey in media.command.ack.");
        }
        if (!AllowedCommands.Contains(payload.Command))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid command in media.command.ack.");
        }
        if (!AllowedAckStatuses.Contains(payload.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid status in media.command.ack.");
        }
        if (payload.Detail is not null &&
            (payload.Detail.Length > MediaControlsProtocolBounds.MaxDetailLength ||
             ProtocolValidator.ContainsControlCharacters(payload.Detail)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid detail in media.command.ack.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateRequest(
        MediaRequestPayload? payload,
        string? envelopeId,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media.request requires a valid envelope id.");
        }
        if (payload is null || !AllowedRequestReasons.Contains(payload.Reason))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid media.request reason.");
        }
        if (string.Equals(payload.Reason, MediaRequestReasons.ArtworkMissing, StringComparison.Ordinal))
        {
            if (!IsValidSessionKey(payload.SessionKey) || !IsValidLowercaseSha256Hex(payload.ArtworkHash))
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "artwork_missing request requires valid sessionKey and 64-hex artworkHash.");
            }
        }
        else if (payload.SessionKey is not null || payload.ArtworkHash is not null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Non-artwork request must have null sessionKey and artworkHash.");
        }

        return ValidationResult.Ok();
    }
}
