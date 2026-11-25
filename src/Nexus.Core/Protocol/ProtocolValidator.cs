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
    public const int MaxCapabilitiesCount = 64;
    public const int MaxCapabilityNameLength = 64;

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
