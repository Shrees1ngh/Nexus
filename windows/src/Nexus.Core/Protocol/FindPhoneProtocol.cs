using System.Globalization;

namespace Nexus.Core.Protocol;

public static class FindPhoneProtocolBounds
{
    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int MinDurationSeconds = 5;
    public const int MaxDurationSeconds = 120;
    public const int MaxDetailLength = 160;
    public const int MaxReasonLength = 64;
    public const int MaxIdLength = 128;
}

public static class FindPhoneActions
{
    public const string Ring = "ring";
    public const string Stop = "stop";
}

public static class FindPhoneStates
{
    public const string Idle = "idle";
    public const string Ringing = "ringing";
    public const string Disabled = "disabled";
}

public static class FindPhoneAckStatuses
{
    public const string Executed = "executed";
    public const string AlreadyActive = "already_active";
    public const string Disabled = "disabled";
    public const string Unsupported = "unsupported";
    public const string RateLimited = "rate_limited";
    public const string InvalidParameter = "invalid_parameter";
    public const string Failed = "failed";
}

public sealed record FindPhoneCommandPayload(
    string SessionId,
    string Action,
    int DurationSeconds = 60,
    bool FlashTorch = false,
    string? CommandId = null);

public sealed record FindPhoneCommandAckPayload(
    string SessionId,
    string? CommandId,
    string Action,
    string Status,
    bool IsRinging,
    string? Detail = null);

public sealed record FindPhoneStatusPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string State,
    bool EnabledForHost,
    int RemainingSeconds = 0,
    string? Reason = null);

public static class FindPhoneProtocolValidator
{
    private static readonly HashSet<string> AllowedActions = new(StringComparer.Ordinal)
    {
        FindPhoneActions.Ring,
        FindPhoneActions.Stop
    };

    private static readonly HashSet<string> AllowedStates = new(StringComparer.Ordinal)
    {
        FindPhoneStates.Idle,
        FindPhoneStates.Ringing,
        FindPhoneStates.Disabled
    };

    private static readonly HashSet<string> AllowedAckStatuses = new(StringComparer.Ordinal)
    {
        FindPhoneAckStatuses.Executed,
        FindPhoneAckStatuses.AlreadyActive,
        FindPhoneAckStatuses.Disabled,
        FindPhoneAckStatuses.Unsupported,
        FindPhoneAckStatuses.RateLimited,
        FindPhoneAckStatuses.InvalidParameter,
        FindPhoneAckStatuses.Failed
    };

    public static ValidationResult ValidateCommand(FindPhoneCommandPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > FindPhoneProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Find phone command envelope exceeds 16 KB.");
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.SessionId) || payload.SessionId.Length > FindPhoneProtocolBounds.MaxIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Find phone command requires a valid sessionId.");
        }
        if (!AllowedActions.Contains(payload.Action))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported find phone action.");
        }
        if (payload.DurationSeconds < FindPhoneProtocolBounds.MinDurationSeconds ||
            payload.DurationSeconds > FindPhoneProtocolBounds.MaxDurationSeconds)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Find phone durationSeconds must be between 5 and 120.");
        }
        if (payload.CommandId is not null && payload.CommandId.Length > FindPhoneProtocolBounds.MaxIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Find phone commandId exceeds length limit.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateCommandAck(FindPhoneCommandAckPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > FindPhoneProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Find phone ack envelope exceeds 16 KB.");
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.SessionId) || payload.SessionId.Length > FindPhoneProtocolBounds.MaxIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Find phone ack requires a valid sessionId.");
        }
        if (!AllowedActions.Contains(payload.Action) || !AllowedAckStatuses.Contains(payload.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported find phone ack action or status.");
        }
        if (payload.Detail is not null && payload.Detail.Length > FindPhoneProtocolBounds.MaxDetailLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Find phone ack detail exceeds length limit.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateStatus(FindPhoneStatusPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > FindPhoneProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Find phone status envelope exceeds 16 KB.");
        }
        if (payload is null || payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Find phone status sequenceNumber must be >= 1.");
        }
        if (!DateTimeOffset.TryParse(
                payload.CapturedAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Find phone status capturedAtUtc must be valid ISO-8601.");
        }
        if (!AllowedStates.Contains(payload.State))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported find phone state.");
        }
        if (payload.RemainingSeconds < 0 || payload.RemainingSeconds > FindPhoneProtocolBounds.MaxDurationSeconds)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid remainingSeconds value.");
        }
        if (payload.Reason is not null && payload.Reason.Length > FindPhoneProtocolBounds.MaxReasonLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Reason exceeds maximum length.");
        }
        return ValidationResult.Ok();
    }
}
