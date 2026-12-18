using System.Globalization;

namespace Nexus.Core.Protocol;

public static class PcRemoteProtocolBounds
{
    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int MaxPointerDelta = 2000;
    public const int MaxScrollDelta = 1000;
    public const int MaxTextLength = 256;
    public const int MaxDetailLength = 160;
    public const int MaxHostNameLength = 128;
    public const int MaxIdLength = 128;
}

public static class PcRemoteActions
{
    public const string PointerMove = "pointer_move";
    public const string PointerClick = "pointer_click";
    public const string PointerDown = "pointer_down";
    public const string PointerUp = "pointer_up";
    public const string PointerScroll = "pointer_scroll";
    public const string TypeText = "type_text";
    public const string KeyTap = "key_tap";
    public const string Presentation = "presentation";
    public const string SetVolume = "set_volume";
    public const string ToggleMute = "toggle_mute";
    public const string LockPc = "lock_pc";
    public const string FindPc = "find_pc";
    public const string RingPc = "ring_pc";
    public const string StopRingPc = "stop_ring_pc";
    public const string SleepPc = "sleep_pc";
    public const string HibernatePc = "hibernate_pc";
    public const string RestartPc = "restart_pc";
    public const string ShutdownPc = "shutdown_pc";
}

public static class PcRemoteButtons
{
    public const string Left = "left";
    public const string Right = "right";
    public const string Middle = "middle";
}

public static class PcRemotePresentationCommands
{
    public const string StartCurrent = "start_current";
    public const string StartBeginning = "start_beginning";
    public const string Next = "next";
    public const string Previous = "previous";
    public const string BlackScreen = "black_screen";
    public const string Exit = "exit";
}

public static class PcRemoteAckStatuses
{
    public const string Executed = "executed";
    public const string Disabled = "disabled";
    public const string RateLimited = "rate_limited";
    public const string ConfirmationRequired = "confirmation_required";
    public const string Unsupported = "unsupported";
    public const string InvalidParameter = "invalid_parameter";
    public const string Failed = "failed";
}

public sealed record PcRemoteStatusPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    bool EnabledForDevice,
    string Reason = "session_start");

public sealed record PcRemoteStatePayload(
    long SequenceNumber,
    string CapturedAtUtc,
    int VolumePercent,
    bool IsMuted,
    bool CanControlInput,
    string HostName,
    bool AllowPowerActions = true,
    bool IsRinging = false,
    bool CanHibernate = false,
    string? EndpointHint = null);

public sealed record PcRemoteCommandPayload(
    string SessionId,
    string Action,
    int Dx = 0,
    int Dy = 0,
    string? Button = null,
    bool DoubleClick = false,
    string? Text = null,
    string? Key = null,
    int? Percent = null,
    bool Confirmed = false);

public sealed record PcRemoteCommandAckPayload(
    string SessionId,
    string Action,
    string Status,
    int? VolumePercent = null,
    bool? IsMuted = null,
    string? Detail = null);

public sealed record PcRemoteRequestPayload(
    string SessionId,
    string Reason = "manual_refresh");

public static class PcRemoteProtocolValidator
{
    public static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "enter", "backspace", "tab", "escape", "space",
        "up", "down", "left", "right", "home", "end",
        "page_up", "page_down", "f5", "b",
        "media_play_pause", "media_next", "media_prev", "media_stop",
        "volume_up", "volume_down", "volume_mute"
    };

    private static readonly HashSet<string> AllowedButtons = new(StringComparer.Ordinal)
    {
        PcRemoteButtons.Left,
        PcRemoteButtons.Right,
        PcRemoteButtons.Middle
    };

    private static readonly HashSet<string> AllowedPresentationCommands = new(StringComparer.Ordinal)
    {
        PcRemotePresentationCommands.StartCurrent,
        PcRemotePresentationCommands.StartBeginning,
        PcRemotePresentationCommands.Next,
        PcRemotePresentationCommands.Previous,
        PcRemotePresentationCommands.BlackScreen,
        PcRemotePresentationCommands.Exit
    };

    private static readonly HashSet<string> AllowedAckStatuses = new(StringComparer.Ordinal)
    {
        PcRemoteAckStatuses.Executed,
        PcRemoteAckStatuses.Disabled,
        PcRemoteAckStatuses.RateLimited,
        PcRemoteAckStatuses.ConfirmationRequired,
        PcRemoteAckStatuses.Unsupported,
        PcRemoteAckStatuses.InvalidParameter,
        PcRemoteAckStatuses.Failed
    };

    public static ValidationResult ValidateCommand(PcRemoteCommandPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "PC remote command exceeds 16 KB.");
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.SessionId) || payload.SessionId.Length > PcRemoteProtocolBounds.MaxIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "PC remote command requires valid sessionId.");
        }

        switch (payload.Action)
        {
            case PcRemoteActions.PointerMove:
                if (Math.Abs(payload.Dx) > PcRemoteProtocolBounds.MaxPointerDelta ||
                    Math.Abs(payload.Dy) > PcRemoteProtocolBounds.MaxPointerDelta)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Pointer delta out of range.");
                }
                return ValidationResult.Ok();

            case PcRemoteActions.PointerClick:
            case PcRemoteActions.PointerDown:
            case PcRemoteActions.PointerUp:
                var btn = payload.Button ?? PcRemoteButtons.Left;
                if (!AllowedButtons.Contains(btn))
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid mouse button.");
                }
                return ValidationResult.Ok();

            case PcRemoteActions.PointerScroll:
                if (Math.Abs(payload.Dx) > PcRemoteProtocolBounds.MaxScrollDelta ||
                    Math.Abs(payload.Dy) > PcRemoteProtocolBounds.MaxScrollDelta)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Scroll delta out of range.");
                }
                return ValidationResult.Ok();

            case PcRemoteActions.TypeText:
                if (string.IsNullOrEmpty(payload.Text) || payload.Text.Length > PcRemoteProtocolBounds.MaxTextLength)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Text must be 1..256 characters.");
                }
                return ValidationResult.Ok();

            case PcRemoteActions.KeyTap:
                if (string.IsNullOrWhiteSpace(payload.Key) || !AllowedKeys.Contains(payload.Key))
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Key is not in the permitted remote key whitelist.");
                }
                return ValidationResult.Ok();

            case PcRemoteActions.Presentation:
                if (string.IsNullOrWhiteSpace(payload.Text) || !AllowedPresentationCommands.Contains(payload.Text))
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid presentation command.");
                }
                return ValidationResult.Ok();

            case PcRemoteActions.SetVolume:
                if (payload.Percent is null or < 0 or > 100)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Volume percent must be 0..100.");
                }
                return ValidationResult.Ok();

            case PcRemoteActions.ToggleMute:
            case PcRemoteActions.LockPc:
            case PcRemoteActions.FindPc:
            case PcRemoteActions.RingPc:
            case PcRemoteActions.StopRingPc:
            case PcRemoteActions.SleepPc:
            case PcRemoteActions.HibernatePc:
            case PcRemoteActions.RestartPc:
            case PcRemoteActions.ShutdownPc:
                return ValidationResult.Ok();

            default:
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported PC remote action.");
        }
    }

    public static ValidationResult ValidateStatus(PcRemoteStatusPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "PC remote status exceeds 16 KB.");
        }
        if (payload is null || payload.SequenceNumber < 1 ||
            !DateTimeOffset.TryParse(payload.CapturedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid PC remote status payload.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateState(PcRemoteStatePayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "PC remote state exceeds 16 KB.");
        }
        if (payload is null || payload.SequenceNumber < 1 ||
            payload.VolumePercent < 0 || payload.VolumePercent > 100 ||
            string.IsNullOrWhiteSpace(payload.HostName) || payload.HostName.Length > PcRemoteProtocolBounds.MaxHostNameLength ||
            (payload.EndpointHint is not null && payload.EndpointHint.Length > PcRemoteProtocolBounds.MaxHostNameLength) ||
            !DateTimeOffset.TryParse(payload.CapturedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid PC remote state payload.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateCommandAck(PcRemoteCommandAckPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "PC remote ack exceeds 16 KB.");
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.SessionId) ||
            !AllowedAckStatuses.Contains(payload.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid PC remote ack payload.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateRequest(PcRemoteRequestPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "PC remote request exceeds 16 KB.");
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.SessionId) || payload.SessionId.Length > PcRemoteProtocolBounds.MaxIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "PC remote request requires valid sessionId.");
        }
        return ValidationResult.Ok();
    }
}
