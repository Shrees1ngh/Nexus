using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;

internal static class DeviceControlsProtocolTests
{
    public static void RunAll(Action<string, Action> runTest, Action<bool, string> assert)
    {
        runTest("device.controls.v1 constants and status/state roundtrip validation", () =>
        {
            assert(Capabilities.DeviceControlsV1 == "device.controls.v1", "capability constant must match spec");
            assert(MessageTypes.DeviceControlsStatus == "device.controls.status", "status type constant");
            assert(MessageTypes.DeviceControlsState == "device.controls.state", "state type constant");
            assert(MessageTypes.DeviceControlsCommand == "device.controls.command", "command type constant");
            assert(MessageTypes.DeviceControlsCommandAck == "device.controls.command.ack", "ack type constant");
            assert(MessageTypes.DeviceControlsRequest == "device.controls.request", "request type constant");

            var ts = "2026-12-15T08:00:00.123Z";
            var status = new DeviceControlsStatusPayload(
                SequenceNumber: 1,
                CapturedAtUtc: ts,
                Status: DeviceControlsSharingStatuses.Enabled,
                WriteSettingsGranted: true,
                DndAccessGranted: false,
                Reason: DeviceControlsStatusReasons.SessionStart);
            var rawStatus = JsonSerializer.Serialize(
                new ProtocolEnvelope(1, MessageTypes.DeviceControlsStatus, "st-1", DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(status, ProtocolJson.Options)),
                ProtocolJson.Options);
            assert(DeviceControlsProtocolValidator.ValidateStatus(status, Encoding.UTF8.GetByteCount(rawStatus)).IsValid, "valid status must pass");

            var state = new DeviceControlsStatePayload(
                SequenceNumber: 2,
                CapturedAtUtc: ts,
                MediaVolume: 8,
                MediaVolumeMax: 15,
                MediaMuted: false,
                BrightnessPercent: 60,
                BrightnessAuto: false,
                BrightnessWritable: true,
                AudioRoute: DeviceAudioRoutes.Speaker,
                InCallRoutingSupported: false,
                DndEnabled: false,
                DndAccessGranted: true,
                TorchSupported: true,
                TorchAvailable: true,
                TorchEnabled: false,
                RingMode: DeviceRingModes.Normal);
            var rawState = JsonSerializer.Serialize(
                new ProtocolEnvelope(1, MessageTypes.DeviceControlsState, "st-2", DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(state, ProtocolJson.Options)),
                ProtocolJson.Options);
            assert(DeviceControlsProtocolValidator.ValidateState(state, Encoding.UTF8.GetByteCount(rawState)).IsValid, "valid state must pass");
        });

        runTest("device.controls.v1 rejects invalid ranges, closed enums, and mismatched target-action pairs", () =>
        {
            var ts = "2026-12-15T08:00:00Z";
            var badStatus = new DeviceControlsStatusPayload(1, ts, "bogus", false, false);
            assert(!DeviceControlsProtocolValidator.ValidateStatus(badStatus).IsValid, "unknown sharing status rejected");

            var badSeqStatus = new DeviceControlsStatusPayload(0, ts, DeviceControlsSharingStatuses.Enabled, true, true);
            assert(!DeviceControlsProtocolValidator.ValidateStatus(badSeqStatus).IsValid, "non-positive sequence rejected");

            var validState = new DeviceControlsStatePayload(
                1, ts, 5, 15, false, 50, false, true, DeviceAudioRoutes.Bluetooth, false, false, true, true, true, false, DeviceRingModes.Vibrate);
            assert(!DeviceControlsProtocolValidator.ValidateState(validState with { MediaVolume = 16 }).IsValid, "volume > max rejected");
            assert(!DeviceControlsProtocolValidator.ValidateState(validState with { BrightnessPercent = 101 }).IsValid, "brightness > 100 rejected");
            assert(!DeviceControlsProtocolValidator.ValidateState(validState with { AudioRoute = "hdmi" }).IsValid, "unknown audio route rejected");
            assert(!DeviceControlsProtocolValidator.ValidateState(validState with { RingMode = "loud" }).IsValid, "unknown ring mode rejected");
            assert(!DeviceControlsProtocolValidator.ValidateState(validState, DeviceControlsProtocolBounds.MaxEnvelopeBytes + 1).IsValid, "oversized envelope rejected");

            assert(DeviceControlsProtocolValidator.ValidateCommand(
                new DeviceControlsCommandPayload(DeviceControlTargets.MediaVolume, DeviceControlActions.SetPercent, IntValue: 40), "cmd-1").IsValid,
                "media_volume set_percent valid");
            assert(!DeviceControlsProtocolValidator.ValidateCommand(
                new DeviceControlsCommandPayload(DeviceControlTargets.MediaVolume, DeviceControlActions.SetPercent, IntValue: 105), "cmd-2").IsValid,
                "media_volume > 100 rejected");
            assert(!DeviceControlsProtocolValidator.ValidateCommand(
                new DeviceControlsCommandPayload(DeviceControlTargets.Brightness, DeviceControlActions.Toggle), "cmd-3").IsValid,
                "brightness toggle rejected");
            assert(!DeviceControlsProtocolValidator.ValidateCommand(
                new DeviceControlsCommandPayload(DeviceControlTargets.RingMode, DeviceControlActions.SetMode, ModeValue: "unknown"), "cmd-4").IsValid,
                "ring_mode set_mode unknown rejected");
            assert(DeviceControlsProtocolValidator.ValidateCommand(
                new DeviceControlsCommandPayload(DeviceControlTargets.AudioRoute, DeviceControlActions.Toggle), "cmd-5").IsValid,
                "audio_route toggle valid");
            assert(!DeviceControlsProtocolValidator.ValidateCommand(
                new DeviceControlsCommandPayload(DeviceControlTargets.AudioRoute, DeviceControlActions.SetMode, ModeValue: DeviceAudioRoutes.Bluetooth), "cmd-6").IsValid,
                "audio_route set_mode limited to speaker/default");

            assert(DeviceControlsProtocolValidator.ValidateCommandAck(
                new DeviceControlsCommandAckPayload(3, ts, DeviceControlTargets.Torch, DeviceControlAckStatuses.Busy, "Camera in use"), "cmd-5").IsValid,
                "valid command ack accepted");
            assert(!DeviceControlsProtocolValidator.ValidateCommandAck(
                new DeviceControlsCommandAckPayload(3, ts, DeviceControlTargets.Torch, DeviceControlAckStatuses.Busy, "bad\nline"), "cmd-5").IsValid,
                "control chars in ack detail rejected");
            assert(!DeviceControlsProtocolValidator.ValidateCommandAck(
                new DeviceControlsCommandAckPayload(3, ts, DeviceControlTargets.Torch, DeviceControlAckStatuses.Executed), "").IsValid,
                "missing replyTo rejected");

            assert(DeviceControlsProtocolValidator.ValidateRequest(new DeviceControlsRequestPayload(DeviceControlsRequestReasons.ManualRefresh), "req-1").IsValid,
                "manual_refresh request valid");
            assert(!DeviceControlsProtocolValidator.ValidateRequest(new DeviceControlsRequestPayload("invalid"), "req-2").IsValid,
                "invalid request reason rejected");
        });
    }
}
