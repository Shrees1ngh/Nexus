namespace Nexus.Core.Protocol;

public static class DeviceInfoProtocolBounds
{
    public const int MaxEnvelopeBytes = NotificationProtocolBounds.MaxEnvelopeBytes;
    public const int MaxDeviceNameLength = ProtocolValidator.MaxDeviceNameLength;
    public const int MaxManufacturerLength = 64;
    public const int MaxModelLength = 64;
    public const int MaxAndroidVersionLength = 32;
    public const int MaxReasonLength = 32;
    public const int MinSupportedSdkInt = 26;
    public const int MaxSupportedSdkInt = 100;
    public const double MinBatteryTempCelsius = -40.0;
    public const double MaxBatteryTempCelsius = 120.0;
}

public static class DeviceChargingStates
{
    public const string Charging = "charging";
    public const string Discharging = "discharging";
    public const string Full = "full";
    public const string NotCharging = "not_charging";
    public const string Unknown = "unknown";
}

public static class DevicePowerSources
{
    public const string Ac = "ac";
    public const string Usb = "usb";
    public const string Wireless = "wireless";
    public const string Dock = "dock";
    public const string None = "none";
    public const string Unknown = "unknown";
}

public static class DeviceBatteryHealthStates
{
    public const string Good = "good";
    public const string Overheat = "overheat";
    public const string Dead = "dead";
    public const string OverVoltage = "over_voltage";
    public const string UnspecifiedFailure = "unspecified_failure";
    public const string Cold = "cold";
    public const string Unknown = "unknown";
}

public static class DeviceNetworkTransports
{
    public const string Wifi = "wifi";
    public const string Cellular = "cellular";
    public const string Ethernet = "ethernet";
    public const string Other = "other";
    public const string None = "none";
    public const string Unknown = "unknown";
}

public static class DeviceInfoStatuses
{
    public const string Enabled = "enabled";
    public const string Disabled = "disabled";
}

public static class DeviceInfoStatusReasons
{
    public const string SessionStart = "session_start";
    public const string UserDisabled = "user_disabled";
    public const string UserEnabled = "user_enabled";
}

public static class DeviceInfoRequestReasons
{
    public const string ManualRefresh = "manual_refresh";
    public const string Reconnect = "reconnect";
}

public sealed record DeviceInfoPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string DeviceName,
    string? Manufacturer = null,
    string? Model = null,
    string AndroidVersion = "",
    int SdkInt = 0,
    bool? BatteryPresent = null,
    int? BatteryPercent = null,
    string ChargingState = DeviceChargingStates.Unknown,
    string PowerSource = DevicePowerSources.Unknown,
    string BatteryHealth = DeviceBatteryHealthStates.Unknown,
    double? BatteryTemperatureCelsius = null,
    bool? PowerSaveMode = null,
    string? NetworkTransport = null,
    long? StorageTotalBytes = null,
    long? StorageAvailableBytes = null);

public sealed record DeviceInfoStatusPayload(
    long SequenceNumber,
    string CapturedAtUtc,
    string Status,
    string? Reason = null);

public sealed record DeviceInfoRequestPayload(
    string Reason);

/// <summary>
/// Validates <c>device.info.v1</c> payloads while reusing shared envelope, UTF-8 size,
/// control-character, and strict UTC parsing helpers from <see cref="ProtocolValidator"/>
/// and <see cref="NotificationProtocolValidator"/>.
/// </summary>
public static class DeviceInfoProtocolValidator
{
    private static readonly HashSet<string> AllowedChargingStates = new(StringComparer.Ordinal)
    {
        DeviceChargingStates.Charging,
        DeviceChargingStates.Discharging,
        DeviceChargingStates.Full,
        DeviceChargingStates.NotCharging,
        DeviceChargingStates.Unknown
    };

    private static readonly HashSet<string> AllowedPowerSources = new(StringComparer.Ordinal)
    {
        DevicePowerSources.Ac,
        DevicePowerSources.Usb,
        DevicePowerSources.Wireless,
        DevicePowerSources.Dock,
        DevicePowerSources.None,
        DevicePowerSources.Unknown
    };

    private static readonly HashSet<string> AllowedBatteryHealthStates = new(StringComparer.Ordinal)
    {
        DeviceBatteryHealthStates.Good,
        DeviceBatteryHealthStates.Overheat,
        DeviceBatteryHealthStates.Dead,
        DeviceBatteryHealthStates.OverVoltage,
        DeviceBatteryHealthStates.UnspecifiedFailure,
        DeviceBatteryHealthStates.Cold,
        DeviceBatteryHealthStates.Unknown
    };

    private static readonly HashSet<string> AllowedNetworkTransports = new(StringComparer.Ordinal)
    {
        DeviceNetworkTransports.Wifi,
        DeviceNetworkTransports.Cellular,
        DeviceNetworkTransports.Ethernet,
        DeviceNetworkTransports.Other,
        DeviceNetworkTransports.None,
        DeviceNetworkTransports.Unknown
    };

    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
    {
        DeviceInfoStatuses.Enabled,
        DeviceInfoStatuses.Disabled
    };

    private static readonly HashSet<string> AllowedStatusReasons = new(StringComparer.Ordinal)
    {
        DeviceInfoStatusReasons.SessionStart,
        DeviceInfoStatusReasons.UserDisabled,
        DeviceInfoStatusReasons.UserEnabled
    };

    private static readonly HashSet<string> AllowedRequestReasons = new(StringComparer.Ordinal)
    {
        DeviceInfoRequestReasons.ManualRefresh,
        DeviceInfoRequestReasons.Reconnect
    };

    public static ValidationResult ValidateDeviceInfo(DeviceInfoPayload? payload, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.info payload is required.");
        }

        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }

        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }

        if (string.IsNullOrWhiteSpace(payload.DeviceName) ||
            payload.DeviceName.Length > DeviceInfoProtocolBounds.MaxDeviceNameLength ||
            ProtocolValidator.ContainsControlCharacters(payload.DeviceName))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"deviceName must be 1..{DeviceInfoProtocolBounds.MaxDeviceNameLength} non-control characters.");
        }

        if (payload.Manufacturer is not null &&
            (payload.Manufacturer.Length > DeviceInfoProtocolBounds.MaxManufacturerLength ||
             ProtocolValidator.ContainsControlCharacters(payload.Manufacturer)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid manufacturer.");
        }

        if (payload.Model is not null &&
            (payload.Model.Length > DeviceInfoProtocolBounds.MaxModelLength ||
             ProtocolValidator.ContainsControlCharacters(payload.Model)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid model.");
        }

        if (string.IsNullOrWhiteSpace(payload.AndroidVersion) ||
            payload.AndroidVersion.Length > DeviceInfoProtocolBounds.MaxAndroidVersionLength ||
            ProtocolValidator.ContainsControlCharacters(payload.AndroidVersion))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, $"androidVersion must be 1..{DeviceInfoProtocolBounds.MaxAndroidVersionLength} non-control characters.");
        }

        if (payload.SdkInt < DeviceInfoProtocolBounds.MinSupportedSdkInt ||
            payload.SdkInt > DeviceInfoProtocolBounds.MaxSupportedSdkInt)
        {
            return ValidationResult.Fail(
                ProtocolErrorCodes.InvalidEnvelope,
                $"sdkInt must be {DeviceInfoProtocolBounds.MinSupportedSdkInt}..{DeviceInfoProtocolBounds.MaxSupportedSdkInt}.");
        }

        if (payload.BatteryPresent == false && payload.BatteryPercent is not null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "batteryPercent must be null when batteryPresent is false.");
        }

        if (payload.BatteryPresent == false && payload.BatteryTemperatureCelsius is not null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "batteryTemperatureCelsius must be null when batteryPresent is false.");
        }

        if (payload.BatteryPercent is < 0 or > 100)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "batteryPercent must be 0..100 when present.");
        }

        if (!AllowedChargingStates.Contains(payload.ChargingState))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid chargingState.");
        }

        if (!AllowedPowerSources.Contains(payload.PowerSource))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid powerSource.");
        }

        if (!AllowedBatteryHealthStates.Contains(payload.BatteryHealth))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid batteryHealth.");
        }

        if (payload.BatteryTemperatureCelsius is { } temp)
        {
            if (!double.IsFinite(temp) ||
                temp < DeviceInfoProtocolBounds.MinBatteryTempCelsius ||
                temp > DeviceInfoProtocolBounds.MaxBatteryTempCelsius)
            {
                return ValidationResult.Fail(
                    ProtocolErrorCodes.InvalidEnvelope,
                    $"batteryTemperatureCelsius must be within [{DeviceInfoProtocolBounds.MinBatteryTempCelsius}, {DeviceInfoProtocolBounds.MaxBatteryTempCelsius}].");
            }
        }

        if (payload.NetworkTransport is not null && !AllowedNetworkTransports.Contains(payload.NetworkTransport))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid networkTransport.");
        }

        if (payload.StorageTotalBytes is { } totalBytes && totalBytes <= 0)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "storageTotalBytes must be > 0 when present.");
        }

        if (payload.StorageAvailableBytes is { } availBytes)
        {
            if (payload.StorageTotalBytes is null)
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "storageAvailableBytes requires storageTotalBytes.");
            }
            if (availBytes < 0 || availBytes > payload.StorageTotalBytes.Value)
            {
                return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "storageAvailableBytes must be within [0, storageTotalBytes].");
            }
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateStatus(DeviceInfoStatusPayload? payload, int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (payload is null)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.info.status payload is required.");
        }

        if (payload.SequenceNumber < 1)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "sequenceNumber must be >= 1.");
        }

        if (!NotificationProtocolValidator.TryParseStrictUtcTimestamp(payload.CapturedAtUtc, out _))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.");
        }

        if (!AllowedStatuses.Contains(payload.Status))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid device.info.status status.");
        }

        if (payload.Reason is not null &&
            (payload.Reason.Length > DeviceInfoProtocolBounds.MaxReasonLength ||
             ProtocolValidator.ContainsControlCharacters(payload.Reason) ||
             !AllowedStatusReasons.Contains(payload.Reason)))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid device.info.status reason.");
        }

        return ValidationResult.Ok();
    }

    public static ValidationResult ValidateRequest(
        DeviceInfoRequestPayload? payload,
        string? envelopeId,
        int? serializedEnvelopeBytes = null)
    {
        var sizeCheck = NotificationProtocolValidator.ValidateEnvelopeByteSize(serializedEnvelopeBytes);
        if (!sizeCheck.IsValid) return sizeCheck;

        if (!ProtocolValidator.ValidateTransferId(envelopeId).IsValid)
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "device.info.request requires a valid envelope id.");
        }

        if (payload is null ||
            string.IsNullOrWhiteSpace(payload.Reason) ||
            payload.Reason.Length > DeviceInfoProtocolBounds.MaxReasonLength ||
            ProtocolValidator.ContainsControlCharacters(payload.Reason) ||
            !AllowedRequestReasons.Contains(payload.Reason))
        {
            return ValidationResult.Fail(ProtocolErrorCodes.InvalidEnvelope, "Invalid device.info.request reason.");
        }

        return ValidationResult.Ok();
    }
}
