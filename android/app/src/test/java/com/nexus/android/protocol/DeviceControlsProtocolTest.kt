package com.nexus.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class DeviceControlsProtocolTest {

    @Test
    fun validPayloadsPassValidation() {
        val ts = "2026-12-15T08:00:00.123Z"
        assertEquals("device.controls.v1", Capabilities.DEVICE_CONTROLS_V1)

        val status = DeviceControlsStatusPayload(
            sequenceNumber = 1L,
            capturedAtUtc = ts,
            status = DeviceControlsSharingStatuses.ENABLED,
            writeSettingsGranted = true,
            dndAccessGranted = false,
            reason = DeviceControlsStatusReasons.SESSION_START
        )
        assertTrue(DeviceControlsProtocolValidator.validateStatus(status, 256).isValid)

        val state = DeviceControlsStatePayload(
            sequenceNumber = 2L,
            capturedAtUtc = ts,
            mediaVolume = 6,
            mediaVolumeMax = 15,
            mediaMuted = false,
            brightnessPercent = 45,
            brightnessAuto = false,
            brightnessWritable = true,
            audioRoute = DeviceAudioRoutes.SPEAKER,
            inCallRoutingSupported = false,
            dndEnabled = false,
            dndAccessGranted = true,
            torchSupported = true,
            torchAvailable = true,
            torchEnabled = false,
            ringMode = DeviceRingModes.NORMAL
        )
        assertTrue(DeviceControlsProtocolValidator.validateState(state, 512).isValid)

        val cmd = DeviceControlsCommandPayload(
            target = DeviceControlTargets.MEDIA_VOLUME,
            action = DeviceControlActions.SET_PERCENT,
            intValue = 70
        )
        assertTrue(DeviceControlsProtocolValidator.validateCommand(cmd, "cmd-1", 256).isValid)

        val ack = DeviceControlsCommandAckPayload(
            sequenceNumber = 3L,
            capturedAtUtc = ts,
            target = DeviceControlTargets.MEDIA_VOLUME,
            status = DeviceControlAckStatuses.EXECUTED
        )
        assertTrue(DeviceControlsProtocolValidator.validateCommandAck(ack, "cmd-1", 256).isValid)
        assertTrue(
            DeviceControlsProtocolValidator.validateRequest(
                DeviceControlsRequestPayload(DeviceControlsRequestReasons.MANUAL_REFRESH),
                "req-1",
                128
            ).isValid
        )
    }

    @Test
    fun invalidEnumsBoundsAndMismatchedTargetsAreRejected() {
        val ts = "2026-12-15T08:00:00Z"
        assertFalse(
            DeviceControlsProtocolValidator.validateStatus(
                DeviceControlsStatusPayload(0L, ts, DeviceControlsSharingStatuses.ENABLED, false, false),
                128
            ).isValid
        )
        assertFalse(
            DeviceControlsProtocolValidator.validateStatus(
                DeviceControlsStatusPayload(1L, ts, "invalid", false, false),
                128
            ).isValid
        )

        val baseState = DeviceControlsStatePayload(
            1L, ts, 5, 15, false, 50, false, true, DeviceAudioRoutes.WIRED_HEADSET,
            false, false, true, true, true, false, DeviceRingModes.VIBRATE
        )
        assertFalse(DeviceControlsProtocolValidator.validateState(baseState.copy(mediaVolume = 16)).isValid)
        assertFalse(DeviceControlsProtocolValidator.validateState(baseState.copy(brightnessPercent = 101)).isValid)
        assertFalse(DeviceControlsProtocolValidator.validateState(baseState.copy(audioRoute = "airplay")).isValid)
        assertFalse(DeviceControlsProtocolValidator.validateState(baseState.copy(ringMode = "custom")).isValid)
        assertFalse(
            DeviceControlsProtocolValidator.validateState(
                baseState,
                DeviceControlsProtocolBounds.MAX_ENVELOPE_BYTES + 1
            ).isValid
        )

        assertFalse(
            DeviceControlsProtocolValidator.validateCommand(
                DeviceControlsCommandPayload(DeviceControlTargets.BRIGHTNESS, DeviceControlActions.TOGGLE),
                "cmd-1"
            ).isValid
        )
        assertFalse(
            DeviceControlsProtocolValidator.validateCommand(
                DeviceControlsCommandPayload(DeviceControlTargets.RING_MODE, DeviceControlActions.SET_MODE, modeValue = DeviceRingModes.UNKNOWN),
                "cmd-2"
            ).isValid
        )
        assertFalse(
            DeviceControlsProtocolValidator.validateCommandAck(
                DeviceControlsCommandAckPayload(1L, ts, DeviceControlTargets.TORCH, DeviceControlAckStatuses.BUSY, "bad\nline"),
                "cmd-2"
            ).isValid
        )
        assertFalse(
            DeviceControlsProtocolValidator.validateRequest(
                DeviceControlsRequestPayload("unexpected"),
                "req-1"
            ).isValid
        )
    }
}
