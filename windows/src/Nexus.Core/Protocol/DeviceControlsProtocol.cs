namespace Nexus.Core.Protocol;

public static class DeviceControlsProtocolBounds
{
    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int MaxReasonLength = 64;
    public const int MaxDetailLength = 160;
    public const int MinPercent = 0;
    public const int MaxPercent = 100;
    public const int MaxVolumeSteps = 1000;
}

public static class DeviceControlsSharingStatuses
{
    public const string Enabled = "enabled";
    public const string Disabled = "disabled";
}

public static class DeviceControlsStatusReasons
{
    public const string SessionStart = "session_start";
    public const string UserEnabled = "user_enabled";
    public const string UserDisabled = "user_disabled";
    public const string PermissionsChanged = "permissions_changed";
    public const string StateChanged = "state_changed";
}

public static class DeviceControlTargets
{
    public const string MediaVolume = "media_volume";
    public const string Brightness = "brightness";
    public const string AudioRoute = "audio_route";
    public const string Dnd = "dnd";
    public const string Torch = "torch";
    public const string RingMode = "ring_mode";
}

public static class DeviceControlActions
{
    public const string SetPercent = "set_percent";
    public const string SetBool = "set_bool";
    public const string Toggle = "toggle";
    public const string SetMode = "set_mode";
    public const string CycleRing = "cycle_ring";
}

public static class DeviceAudioRoutes
{
    public const string Speaker = "speaker";
    public const string Bluetooth = "bluetooth";
    public const string WiredHeadset = "wired_headset";
    public const string UsbAudio = "usb_audio";
    public const string Earpiece = "earpiece";
    public const string DefaultRoute = "default";
    public const string Unknown = "unknown";
}

public static class DeviceRingModes
{
    public const string Normal = "normal";
    public const string Vibrate = "vibrate";
    public const string Silent = "silent";
    public const string Unknown = "unknown";
}

public static class DeviceControlAckStatuses
{
    public const string Executed = "executed";
    public const string PermissionDenied = "permission_denied";
    public const string Unsupported = "unsupported";
    public const string Busy = "busy";
    public const string Disabled = "disabled";
    public const string RateLimited = "rate_limited";
    public const string InvalidParameter = "invalid_parameter";
    public const string Failed = "failed";
}

public static class DeviceControlsRequestReasons
{
    public const string ManualRefresh = "manual_refresh";
    public const string UserEnabled = "user_enabled";
    public const string Reconnect = "reconnect";
}

public sealed record DeviceControlsStatusPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string Status,
    bool WriteSettingsGranted,
    bool DndAccessGranted,
    string? Reason = null);

public sealed record DeviceControlsStatePayload(
    long SequenceNumber,
    string CapturedAtUtc,
    int MediaVolume,
    int MediaVolumeMax,
    bool MediaMuted,
    int? BrightnessPercent,
    bool? BrightnessAuto,
    bool BrightnessWritable,
    string AudioRoute,
    bool InCallRoutingSupported,
    bool DndEnabled,
    bool DndAccessGranted,
    bool TorchSupported,
    bool TorchAvailable,
    bool TorchEnabled,
    string RingMode);

public sealed record DeviceControlsCommandPayload(
    string Target,
    string Action,
    int? IntValue = null,
    bool? BoolValue = null,
    string? ModeValue = null);

public sealed record DeviceControlsCommandAckPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string Target,
    string Status,
    string? Detail = null);

public sealed record DeviceControlsRequestPayload(
    string Reason);

/// <summary>
/// Parity validator for <c>device.controls.v1</c> envelopes and closed-enum control contracts.
/// </summary>
public static class DeviceControlsProtocolValidator
{
    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
    {
        DeviceControlsSharingStatuses.Enabled,
        DeviceControlsSharingStatuses.Disabled
    };

    private static readonly HashSet<string> AllowedStatusReasons = new(StringComparer.Ordinal)
    {
        DeviceControlsStatusReasons.SessionStart,
        DeviceControlsStatusReasons.UserEnabled,
        DeviceControlsStatusReasons.UserDisabled,
        DeviceControlsStatusReasons.PermissionsChanged,
        DeviceControlsStatusReasons.StateChanged
    };

    private static readonly HashSet<string> AllowedTargets = new(StringComparer.Ordinal)
    {
        DeviceControlTargets.MediaVolume,
        DeviceControlTargets.Brightness,
        DeviceControlTargets.AudioRoute,
        DeviceControlTargets.Dnd,
        DeviceControlTargets.Torch,
        DeviceControlTargets.RingMode
    };

    private static readonly HashSet<string> AllowedActions = new(StringComparer.Ordinal)
    {
        DeviceControlActions.SetPercent,
        DeviceControlActions.SetBool,
        DeviceControlActions.Toggle,
        DeviceControlActions.SetMode,
        DeviceControlActions.CycleRing
    };

    private static readonly HashSet<string> AllowedAudioRoutes = new(StringComparer.Ordinal)
    {
        DeviceAudioRoutes.Speaker,
        DeviceAudioRoutes.Bluetooth,
        DeviceAudioRoutes.WiredHeadset,
        DeviceAudioRoutes.UsbAudio,
        DeviceAudioRoutes.Earpiece,
        DeviceAudioRoutes.Unknown
    };

    private static readonly HashSet<string> AllowedRingModes = new(StringComparer.Ordinal)
    {
        DeviceRingModes.Normal,
        DeviceRingModes.Vibrate,
        DeviceRingModes.Silent,
        DeviceRingModes.Unknown
    };

    private static readonly HashSet<string> AllowedMutableRingModes = new(StringComparer.Ordinal)
    {
        DeviceRingModes.Normal,
        DeviceRingModes.Vibrate,
        DeviceRingModes.Silent
    };

    private static readonly HashSet<string> AllowedAckStatuses = new(StringComparer.Ordinal)
    {
        DeviceControlAckStatuses.Executed,
        DeviceControlAckStatuses.PermissionDenied,
        DeviceControlAckStatuses.Unsupported,
        DeviceControlAckStatuses.Busy,
        DeviceControlAckStatuses.Disabled,
        DeviceControlAckStatuses.RateLimited,
        DeviceControlAckStatuses.InvalidParameter,
        DeviceControlAckStatuses.Failed
    };

    private static readonly HashSet<string> AllowedRequestReasons = new(StringComparer.Ordinal)
    {
        DeviceControlsRequestReasons.ManualRefresh,
        DeviceControlsRequestReasons.UserEnabled,
        DeviceControlsRequestReasons.Reconnect
    };

    public static ValidationResult ValidateStatus(
        DeviceControlsStatusPayload? payload,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.controls.status payload is required.");
        }
        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be positive.");
        }
        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid capturedAtUtc.");
        }
        if (!AllowedStatuses.Contains(payload.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid device.controls.status value.");
        }
        if (payload.Reason is not null &&
            (!AllowedStatusReasons.Contains(payload.Reason) || payload.Reason.Length > DeviceControlsProtocolBounds.MaxReasonLength))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid device.controls.status reason.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateState(
        DeviceControlsStatePayload? payload,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.controls.state payload is required.");
        }
        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be positive.");
        }
        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid capturedAtUtc.");
        }
        if (payload.MediaVolumeMax < 1 ||
            payload.MediaVolumeMax > DeviceControlsProtocolBounds.MaxVolumeSteps ||
            payload.MediaVolume < 0 ||
            payload.MediaVolume > payload.MediaVolumeMax)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid mediaVolume or mediaVolumeMax range.");
        }
        if (payload.BrightnessPercent is { } b &&
            (b < DeviceControlsProtocolBounds.MinPercent || b > DeviceControlsProtocolBounds.MaxPercent))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "brightnessPercent must be 0..100.");
        }
        if (!AllowedAudioRoutes.Contains(payload.AudioRoute))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid audioRoute value.");
        }
        if (!AllowedRingModes.Contains(payload.RingMode))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid ringMode value.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateCommand(
        DeviceControlsCommandPayload? payload,
        string? envelopeId,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.controls.command requires valid envelope id.");
        }
        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.controls.command payload is required.");
        }
        if (!AllowedTargets.Contains(payload.Target) || !AllowedActions.Contains(payload.Action))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unsupported target or action.");
        }

        switch (payload.Target)
        {
            case DeviceControlTargets.MediaVolume:
                if (payload.Action == DeviceControlActions.SetPercent)
                {
                    if (payload.IntValue is null ||
                        payload.IntValue < DeviceControlsProtocolBounds.MinPercent ||
                        payload.IntValue > DeviceControlsProtocolBounds.MaxPercent ||
                        payload.BoolValue is not null ||
                        payload.ModeValue is not null)
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media_volume set_percent requires intValue 0..100.");
                    }
                    return ValidationResult.Ok();
                }
                if (payload.Action == DeviceControlActions.SetBool)
                {
                    if (payload.BoolValue is null || payload.IntValue is not null || payload.ModeValue is not null)
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "media_volume set_bool requires boolValue.");
                    }
                    return ValidationResult.Ok();
                }
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid action for media_volume.");

            case DeviceControlTargets.Brightness:
                if (payload.Action != DeviceControlActions.SetPercent ||
                    payload.IntValue is null ||
                    payload.IntValue < DeviceControlsProtocolBounds.MinPercent ||
                    payload.IntValue > DeviceControlsProtocolBounds.MaxPercent ||
                    payload.BoolValue is not null ||
                    payload.ModeValue is not null)
                {
                    return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "brightness requires set_percent with intValue 0..100.");
                }
                return ValidationResult.Ok();

            case DeviceControlTargets.Dnd:
            case DeviceControlTargets.Torch:
                if (payload.Action == DeviceControlActions.SetBool)
                {
                    if (payload.BoolValue is null || payload.IntValue is not null || payload.ModeValue is not null)
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"{payload.Target} set_bool requires boolValue.");
                    }
                    return ValidationResult.Ok();
                }
                if (payload.Action == DeviceControlActions.Toggle &&
                    payload.IntValue is null && payload.BoolValue is null && payload.ModeValue is null)
                {
                    return ValidationResult.Ok();
                }
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"Invalid parameters for {payload.Target}.");

            case DeviceControlTargets.RingMode:
                if (payload.Action == DeviceControlActions.SetMode)
                {
                    if (string.IsNullOrWhiteSpace(payload.ModeValue) ||
                        !AllowedMutableRingModes.Contains(payload.ModeValue) ||
                        payload.IntValue is not null ||
                        payload.BoolValue is not null)
                    {
                        return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "ring_mode set_mode requires normal, vibrate, or silent.");
                    }
                    return ValidationResult.Ok();
                }
                if (payload.Action == DeviceControlActions.CycleRing &&
                    payload.IntValue is null && payload.BoolValue is null && payload.ModeValue is null)
                {
                    return ValidationResult.Ok();
                }
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid action for ring_mode.");

            case DeviceControlTargets.AudioRoute:
                if (payload.Action == DeviceControlActions.Toggle &&
                    payload.IntValue is null && payload.BoolValue is null && payload.ModeValue is null)
                {
                    return ValidationResult.Ok();
                }
                if (payload.Action == DeviceControlActions.SetMode &&
                    payload.ModeValue is DeviceAudioRoutes.Speaker or DeviceAudioRoutes.DefaultRoute &&
                    payload.IntValue is null && payload.BoolValue is null)
                {
                    return ValidationResult.Ok();
                }
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid action for audio_route.");

            default:
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Unknown control target.");
        }
    }

    public static ValidationResult ValidateCommandAck(
        DeviceControlsCommandAckPayload? payload,
        string? replyTo,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (!ProtocolValidator.ValidateTransferId(replyTo).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.controls.command.ack requires valid replyTo.");
        }
        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.controls.command.ack payload is required.");
        }
        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be positive.");
        }
        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid capturedAtUtc.");
        }
        if (!AllowedTargets.Contains(payload.Target) || !AllowedAckStatuses.Contains(payload.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid command ack target or status.");
        }
        if (payload.Detail is not null &&
            (payload.Detail.Length > DeviceControlsProtocolBounds.MaxDetailLength ||
             ProtocolValidator.ContainsControlCharacters(payload.Detail)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid ack detail text.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateRequest(
        DeviceControlsRequestPayload? payload,
        string? envelopeId,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.controls.request requires valid envelope id.");
        }
        if (payload is null || !AllowedRequestReasons.Contains(payload.Reason))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid device.controls.request reason.");
        }

        return ValidationResult.Ok();
    }
}
