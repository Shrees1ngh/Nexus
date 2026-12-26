using System.Text.Json;
using Nexus.Core.Protocol;

internal static class DeviceInfoProtocolTests
{
    public static void RunAll(Action<string, Action> runTest, Action<bool, string> assert)
    {
        runTest("device.info.v1 camelCase round-trip and nullable serialization parity", () =>
        {
            var payload = new DeviceInfoPayload(
                SequenceNumber: 1,
                CapturedAtUtc: "2026-12-11T07:00:00.000Z",
                DeviceName: "Galaxy A16",
                Manufacturer: "samsung",
                Model: "SM-A166P",
                AndroidVersion: "15",
                SdkInt: 35,
                BatteryPresent: true,
                BatteryPercent: 84,
                ChargingState: DeviceChargingStates.Charging,
                PowerSource: DevicePowerSources.Usb,
                BatteryHealth: DeviceBatteryHealthStates.Good,
                BatteryTemperatureCelsius: 31.4,
                PowerSaveMode: false,
                NetworkTransport: DeviceNetworkTransports.Wifi);

            var env = new ProtocolEnvelope(
                V: 1,
                Type: MessageTypes.DeviceInfoSnapshot,
                Id: "di-env-1",
                TimestampUtc: DateTimeOffset.Parse("2026-12-11T07:00:00.000Z"),
                Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));

            var packed = ProtocolEnvelopeSerializer.SerializeAndValidate(env);
            assert(packed.IsValid && packed.RawJson is not null, "device.info.snapshot must serialize within 16 KB limit");
            assert(packed.RawJson!.Contains("\"batteryPercent\":84", StringComparison.Ordinal), "Expected camelCase batteryPercent");
            assert(packed.RawJson.Contains("\"networkTransport\":\"wifi\"", StringComparison.Ordinal), "Expected networkTransport wifi");

            var parsedEnv = JsonSerializer.Deserialize<ProtocolEnvelope>(packed.RawJson, ProtocolJson.Options);
            var parsedPayload = parsedEnv!.Payload!.Value.Deserialize<DeviceInfoPayload>(ProtocolJson.Options);
            assert(DeviceInfoProtocolValidator.ValidateDeviceInfo(parsedPayload, packed.Utf8ByteCount).IsValid, "Round-tripped payload must validate");
        });

        runTest("device.info.v1 rejects invalid fields, out-of-range metrics, non-UTC timestamps, and >16KB envelopes", () =>
        {
            var valid = new DeviceInfoPayload(
                SequenceNumber: 2,
                CapturedAtUtc: "2026-12-11T07:05:00Z",
                DeviceName: "Pixel 9",
                Manufacturer: "Google",
                Model: "Pixel 9",
                AndroidVersion: "15",
                SdkInt: 35,
                BatteryPresent: true,
                BatteryPercent: 72,
                ChargingState: DeviceChargingStates.Discharging,
                PowerSource: DevicePowerSources.None,
                BatteryHealth: DeviceBatteryHealthStates.Good,
                BatteryTemperatureCelsius: 28.5,
                PowerSaveMode: false,
                NetworkTransport: DeviceNetworkTransports.Cellular);

            assert(DeviceInfoProtocolValidator.ValidateDeviceInfo(valid).IsValid, "Baseline valid payload must pass");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { SequenceNumber = 0 }).IsValid, "Sequence 0 must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { CapturedAtUtc = "2026-12-11T07:05:00+05:30" }).IsValid, "Non-UTC offset must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { SdkInt = 25 }).IsValid, "SdkInt < 26 must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { BatteryPercent = 101 }).IsValid, "Battery > 100 must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { BatteryPercent = -1 }).IsValid, "Negative battery must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { BatteryPresent = false, BatteryPercent = 50 }).IsValid, "Absent battery cannot carry percentage");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { BatteryPresent = false, BatteryTemperatureCelsius = 25.0 }).IsValid, "Absent battery cannot carry temp");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { BatteryTemperatureCelsius = double.NaN }).IsValid, "NaN temperature must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { BatteryTemperatureCelsius = 150.0 }).IsValid, "Temp > 120C must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { ChargingState = "turbo" }).IsValid, "Invalid chargingState must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { DeviceName = "Phone\u0007" }).IsValid, "Control characters in deviceName must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid with { NetworkTransport = "hotspot" }).IsValid, "Invalid networkTransport must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(valid, serializedEnvelopeBytes: DeviceInfoProtocolBounds.MaxEnvelopeBytes + 1).IsValid, "Oversized envelope must fail");

            var nullableOk = valid with
            {
                BatteryPresent = null,
                BatteryPercent = null,
                BatteryTemperatureCelsius = null,
                PowerSaveMode = null,
                NetworkTransport = null
            };
            assert(DeviceInfoProtocolValidator.ValidateDeviceInfo(nullableOk).IsValid, "OEM/emulator nullable metrics must validate");
        });

        runTest("device.info.status and device.info.request validate invariants and closed enums", () =>
        {
            var status = new DeviceInfoStatusPayload(3, "2026-12-11T07:10:00.000Z", DeviceInfoStatuses.Disabled, DeviceInfoStatusReasons.UserDisabled);
            assert(DeviceInfoProtocolValidator.ValidateStatus(status).IsValid, "Valid disabled status must pass");
            assert(!DeviceInfoProtocolValidator.ValidateStatus(status with { Status = "paused" }).IsValid, "Unknown status must fail");
            assert(!DeviceInfoProtocolValidator.ValidateStatus(status with { Reason = "arbitrary" }).IsValid, "Unknown reason must fail");

            var req = new DeviceInfoRequestPayload(DeviceInfoRequestReasons.ManualRefresh);
            assert(DeviceInfoProtocolValidator.ValidateRequest(req, "req-1").IsValid, "Valid request must pass");
            assert(!DeviceInfoProtocolValidator.ValidateRequest(req, "").IsValid, "Missing envelope id must fail");
            assert(!DeviceInfoProtocolValidator.ValidateRequest(new DeviceInfoRequestPayload("poll"), "req-1").IsValid, "Invalid request reason must fail");
        });

        runTest("device.info.v1 coexists with notifications.v1 capabilities within protocol bounds (Feature 9 regression)", () =>
        {
            var hello = new HelloPayload(
                ProtocolVersion: ProtocolNegotiator.CurrentProtocolVersion,
                MinProtocolVersion: ProtocolNegotiator.CurrentMinProtocolVersion,
                DeviceId: "android-dev-1",
                DeviceName: "Galaxy A16",
                DeviceKind: "android",
                OsVersion: "Android 15",
                Capabilities:
                [
                    "heartbeat.v1",
                    "pair.v1",
                    "auth.v1",
                    Capabilities.ChatV1,
                    Capabilities.FileTransferV1,
                    Capabilities.FileTransferV2,
                    Capabilities.ClipboardSyncV1,
                    Capabilities.ClipboardMediaV1,
                    Capabilities.ClipboardV1,
                    Capabilities.NotificationsV1,
                    Capabilities.DeviceInfoV1
                ]);

            assert(ProtocolValidator.ValidateHello(hello).IsValid, "Combined hello capabilities must validate");
            assert(hello.Capabilities.Contains(Capabilities.NotificationsV1) && hello.Capabilities.Contains(Capabilities.DeviceInfoV1),
                "Both notifications.v1 and device.info.v1 must remain present");

            // Feature 9 notification validation remains intact
            var notifStatus = new NotificationStatusPayload(
                NotificationMirrorStatuses.Connected,
                ListenerBound: true,
                PermissionGranted: true,
                MirroringEnabled: true,
                Paused: false,
                HideContent: false,
                SequenceNumber: 1,
                UpdatedAtUtc: "2026-12-11T07:10:00.000Z");
            assert(NotificationProtocolValidator.ValidateStatus(notifStatus).IsValid, "Feature 9 status validation must remain intact");
        });

        runTest("device.info.v1 validates optional storage metrics and rejects invalid bounds (Feature 14)", () =>
        {
            var validWithStorage = new DeviceInfoPayload(
                SequenceNumber: 5,
                CapturedAtUtc: "2026-12-26T17:00:00.000Z",
                DeviceName: "Galaxy A16",
                AndroidVersion: "15",
                SdkInt: 35,
                StorageTotalBytes: 128L * 1024 * 1024 * 1024,
                StorageAvailableBytes: 42L * 1024 * 1024 * 1024);
            assert(DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage).IsValid, "Valid storage metrics must pass");

            var json = System.Text.Json.JsonSerializer.Serialize(validWithStorage, ProtocolJson.Options);
            assert(json.Contains("\"storageTotalBytes\"", StringComparison.Ordinal) &&
                   json.Contains("\"storageAvailableBytes\"", StringComparison.Ordinal),
                "Storage fields must serialize as camelCase");

            var roundTripped = System.Text.Json.JsonSerializer.Deserialize<DeviceInfoPayload>(json, ProtocolJson.Options);
            assert(roundTripped?.StorageTotalBytes == validWithStorage.StorageTotalBytes &&
                   roundTripped?.StorageAvailableBytes == validWithStorage.StorageAvailableBytes,
                "Storage fields must round-trip losslessly");

            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage with { StorageTotalBytes = 0 }).IsValid,
                "Zero storageTotalBytes must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage with { StorageTotalBytes = -1 }).IsValid,
                "Negative storageTotalBytes must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage with { StorageTotalBytes = null }).IsValid,
                "storageAvailableBytes without storageTotalBytes must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage with { StorageAvailableBytes = -1 }).IsValid,
                "Negative storageAvailableBytes must fail");
            assert(!DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage with { StorageAvailableBytes = validWithStorage.StorageTotalBytes + 1 }).IsValid,
                "storageAvailableBytes > storageTotalBytes must fail");
            assert(DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage with { StorageTotalBytes = null, StorageAvailableBytes = null }).IsValid,
                "Absent storage metrics must remain valid for backward compatibility");
            assert(DeviceInfoProtocolValidator.ValidateDeviceInfo(validWithStorage with { StorageAvailableBytes = null }).IsValid,
                "Total storage without available storage must validate");
        });
    }
}
