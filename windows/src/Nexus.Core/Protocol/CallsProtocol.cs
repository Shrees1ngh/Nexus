using System.Globalization;

namespace Nexus.Core.Protocol;

public static class CallsProtocolBounds
{
    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int SafeChunkBudgetBytes = 15 * 1024;
    public const int MaxRecentItems = 100;
    public const int MaxContactItems = 400;
    public const int MaxChunkSizeRecents = 20;
    public const int MaxChunkSizeContacts = 25;
    public const int MaxChunksPerSync = 32;
    public const int MaxPhoneNumberLength = 40;
    public const int MaxDisplayNameLength = 128;
    public const int MaxIdLength = 128;
    public const int MaxDetailLength = 180;
}

public static class CallsSnapshotKinds
{
    public const string Recents = "recents";
    public const string Contacts = "contacts";
}

public static class CallEntryTypes
{
    public const string Incoming = "incoming";
    public const string Outgoing = "outgoing";
    public const string Missed = "missed";
    public const string Rejected = "rejected";
    public const string Blocked = "blocked";
    public const string Voicemail = "voicemail";
    public const string Unknown = "unknown";
}

public static class CallsLiveStates
{
    public const string Idle = "idle";
    public const string Ringing = "ringing";
    public const string Offhook = "offhook";
}

public static class CallsActions
{
    public const string Dial = "dial";
    public const string OpenSms = "open_sms";
    public const string Answer = "answer";
    public const string End = "end";
    public const string Refresh = "refresh";
}

public static class CallsProviders
{
    public const string Sim = "sim";
    public const string WhatsApp = "whatsapp";
}

public static class CallsAckStatuses
{
    public const string Executed = "executed";
    public const string DialerOpened = "dialer_opened";
    public const string Disabled = "disabled";
    public const string PermissionRequired = "permission_required";
    public const string InvalidParameter = "invalid_parameter";
    public const string Unsupported = "unsupported";
    public const string Failed = "failed";
}

public sealed record CallEntryDto(
    string Id,
    string Number,
    string DisplayName,
    string CallType,
    string TimestampUtc,
    long DurationSeconds);

public sealed record ContactEntryDto(
    string Id,
    string DisplayName,
    string Number,
    string NumberType);

public sealed record CallSimAccountDto(
    string Id,
    string Label,
    string CarrierName,
    int SlotIndex);

public sealed record CallsStatusPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    bool EnabledForHost,
    bool HasCallLogPermission,
    bool HasContactsPermission,
    bool HasCallPhonePermission,
    bool HasPhoneStatePermission,
    bool HasAnswerCallsPermission,
    bool HasTelephony,
    string Reason = "session_start",
    IReadOnlyList<CallSimAccountDto>? SimAccounts = null,
    bool HasWhatsApp = false,
    bool HasBluetoothConnectPermission = false,
    bool HasCallScreeningRole = false,
    string? BluetoothDeviceName = null);

public sealed record CallsSnapshotPayload(
    long SequenceNumber,
    string SyncId,
    string Kind,
    int ChunkIndex,
    int TotalChunks,
    int TotalItems,
    IReadOnlyList<CallEntryDto>? Recents = null,
    IReadOnlyList<ContactEntryDto>? Contacts = null);

public sealed record CallsLiveStatePayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string CallState,
    string? PhoneNumber = null,
    string? DisplayName = null,
    string? StartedAtUtc = null,
    bool CanAnswer = false,
    bool CanEnd = false);

public sealed record CallsCommandPayload(
    string CommandId,
    string Action,
    string? PhoneNumber = null,
    string? Provider = null,
    string? SimId = null);

public sealed record CallsCommandAckPayload(
    string CommandId,
    string Action,
    string Status,
    string? Detail = null);

public sealed record CallsRequestPayload(
    string Reason = "manual_refresh");

public static class CallsProtocolValidator
{
    private static readonly HashSet<string> AllowedKinds = new(StringComparer.Ordinal)
    {
        CallsSnapshotKinds.Recents, CallsSnapshotKinds.Contacts
    };

    private static readonly HashSet<string> AllowedCallTypes = new(StringComparer.Ordinal)
    {
        CallEntryTypes.Incoming, CallEntryTypes.Outgoing, CallEntryTypes.Missed,
        CallEntryTypes.Rejected, CallEntryTypes.Blocked, CallEntryTypes.Voicemail,
        CallEntryTypes.Unknown
    };

    private static readonly HashSet<string> AllowedLiveStates = new(StringComparer.Ordinal)
    {
        CallsLiveStates.Idle, CallsLiveStates.Ringing, CallsLiveStates.Offhook
    };

    private static readonly HashSet<string> AllowedActions = new(StringComparer.Ordinal)
    {
        CallsActions.Dial, CallsActions.OpenSms, CallsActions.Answer, CallsActions.End, CallsActions.Refresh
    };

    private static readonly HashSet<string> AllowedAckStatuses = new(StringComparer.Ordinal)
    {
        CallsAckStatuses.Executed, CallsAckStatuses.DialerOpened, CallsAckStatuses.Disabled,
        CallsAckStatuses.PermissionRequired, CallsAckStatuses.InvalidParameter,
        CallsAckStatuses.Unsupported, CallsAckStatuses.Failed
    };

    public static string? SanitizeDialableNumber(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var filtered = new System.Text.StringBuilder(raw.Length);
        var hasDialableDigit = false;
        foreach (var ch in raw.Trim())
        {
            if (ch is (>= '0' and <= '9') or '+' or '*' or '#' or '-' or ' ' or '(' or ')')
            {
                filtered.Append(ch);
                if (ch is (>= '0' and <= '9') or '*' or '#')
                {
                    hasDialableDigit = true;
                }
            }
            else
            {
                return null;
            }
        }
        var result = filtered.ToString().Trim();
        if (!hasDialableDigit || result.Length == 0 || result.Length > CallsProtocolBounds.MaxPhoneNumberLength)
        {
            return null;
        }
        return result;
    }

    public static ValidationResult ValidateStatus(CallsStatusPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Calls status exceeds 16 KB.");
        }
        if (payload is null || payload.SequenceNumber < 1 ||
            !DateTimeOffset.TryParse(payload.CapturedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid calls status payload.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateSnapshot(CallsSnapshotPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Calls snapshot exceeds 16 KB.");
        }
        if (payload is null ||
            payload.SequenceNumber < 1 ||
            string.IsNullOrWhiteSpace(payload.SyncId) ||
            payload.SyncId.Length > CallsProtocolBounds.MaxIdLength ||
            !AllowedKinds.Contains(payload.Kind) ||
            payload.TotalChunks < 1 ||
            payload.TotalChunks > CallsProtocolBounds.MaxChunksPerSync ||
            payload.ChunkIndex < 0 ||
            payload.ChunkIndex >= payload.TotalChunks ||
            payload.TotalItems < 0)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid calls snapshot envelope metadata.");
        }

        if (payload.Kind == CallsSnapshotKinds.Recents)
        {
            if (payload.TotalItems > CallsProtocolBounds.MaxRecentItems)
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Too many recent calls.");
            var recents = payload.Recents ?? [];
            if (recents.Count > CallsProtocolBounds.MaxChunkSizeRecents)
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Recents chunk exceeds limit.");
            foreach (var item in recents)
            {
                if (string.IsNullOrWhiteSpace(item.Id) || item.Id.Length > CallsProtocolBounds.MaxIdLength ||
                    item.Number.Length > CallsProtocolBounds.MaxPhoneNumberLength ||
                    item.DisplayName.Length > CallsProtocolBounds.MaxDisplayNameLength ||
                    !AllowedCallTypes.Contains(item.CallType) ||
                    item.DurationSeconds < 0 ||
                    !DateTimeOffset.TryParse(item.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid recent call entry.");
                }
            }
        }
        else
        {
            if (payload.TotalItems > CallsProtocolBounds.MaxContactItems)
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Too many contacts.");
            var contacts = payload.Contacts ?? [];
            if (contacts.Count > CallsProtocolBounds.MaxChunkSizeContacts)
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Contacts chunk exceeds limit.");
            foreach (var c in contacts)
            {
                if (string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > CallsProtocolBounds.MaxIdLength ||
                    string.IsNullOrWhiteSpace(c.Number) || c.Number.Length > CallsProtocolBounds.MaxPhoneNumberLength ||
                    c.DisplayName.Length > CallsProtocolBounds.MaxDisplayNameLength)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid contact entry.");
                }
            }
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateLiveState(CallsLiveStatePayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Calls live state exceeds 16 KB.");
        }
        if (payload is null || payload.SequenceNumber < 1 ||
            !AllowedLiveStates.Contains(payload.CallState) ||
            (payload.PhoneNumber is not null && payload.PhoneNumber.Length > CallsProtocolBounds.MaxPhoneNumberLength) ||
            (payload.DisplayName is not null && payload.DisplayName.Length > CallsProtocolBounds.MaxDisplayNameLength) ||
            !DateTimeOffset.TryParse(payload.CapturedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) ||
            (payload.StartedAtUtc is not null && !DateTimeOffset.TryParse(payload.StartedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid calls live state payload.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateCommand(CallsCommandPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Calls command exceeds 16 KB.");
        }
        if (payload is null ||
            string.IsNullOrWhiteSpace(payload.CommandId) ||
            payload.CommandId.Length > CallsProtocolBounds.MaxIdLength ||
            !AllowedActions.Contains(payload.Action))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid calls command payload.");
        }

        if ((payload.Action is CallsActions.Dial or CallsActions.OpenSms) &&
            SanitizeDialableNumber(payload.PhoneNumber) is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Enter a valid phone number.");
        }
        if (payload.Provider is not null && payload.Provider is not (CallsProviders.Sim or CallsProviders.WhatsApp))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported call provider.");
        }
        if (payload.SimId is not null && payload.SimId.Length > CallsProtocolBounds.MaxIdLength)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid SIM identifier.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateCommandAck(CallsCommandAckPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Calls ack exceeds 16 KB.");
        }
        if (payload is null ||
            string.IsNullOrWhiteSpace(payload.CommandId) ||
            !AllowedActions.Contains(payload.Action) ||
            !AllowedAckStatuses.Contains(payload.Status) ||
            (payload.Detail is not null && payload.Detail.Length > CallsProtocolBounds.MaxDetailLength))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid calls command ack payload.");
        }
        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateRequest(CallsRequestPayload? payload, int serializedEnvelopeBytes = 0)
    {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MaxEnvelopeBytes)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.PayloadTooLarge, "Calls request exceeds 16 KB.");
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.Reason) || payload.Reason.Length > 64)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid calls request payload.");
        }
        return ValidationResult.Ok();
    }
}
