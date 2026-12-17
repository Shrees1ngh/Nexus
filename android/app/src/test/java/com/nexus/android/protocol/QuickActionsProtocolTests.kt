package com.nexus.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class QuickActionsProtocolTests {
    @Test
    fun `find phone validator enforces bounds and actions`() {
        assertTrue(
            FindPhoneProtocolValidator.validateCommand(
                FindPhoneCommandPayload("s1", FindPhoneActions.RING, 60, true),
                serializedEnvelopeBytes = 512
            ).isValid
        )
        assertFalse(
            FindPhoneProtocolValidator.validateCommand(
                FindPhoneCommandPayload("s1", FindPhoneActions.RING, 1, false),
                serializedEnvelopeBytes = 256
            ).isValid
        )
        assertFalse(
            FindPhoneProtocolValidator.validateCommand(
                FindPhoneCommandPayload("s1", "bad", 30, false),
                serializedEnvelopeBytes = 256
            ).isValid
        )
        assertFalse(
            FindPhoneProtocolValidator.validateCommand(
                FindPhoneCommandPayload("s1", FindPhoneActions.STOP, 30, false),
                serializedEnvelopeBytes = FindPhoneProtocolBounds.MAX_ENVELOPE_BYTES + 1
            ).isValid
        )
    }

    @Test
    fun `pc remote validator enforces key whitelist and bounds`() {
        assertTrue(
            PcRemoteProtocolValidator.validateCommand(
                PcRemoteCommandPayload("s1", PcRemoteActions.KEY_TAP, key = "f5"),
                200
            ).isValid
        )
        assertFalse(
            PcRemoteProtocolValidator.validateCommand(
                PcRemoteCommandPayload("s1", PcRemoteActions.KEY_TAP, key = "win_r"),
                200
            ).isValid
        )
        assertFalse(
            PcRemoteProtocolValidator.validateCommand(
                PcRemoteCommandPayload("s1", PcRemoteActions.POINTER_MOVE, dx = 9999),
                200
            ).isValid
        )
        assertTrue(
            PcRemoteProtocolValidator.validateCommand(
                PcRemoteCommandPayload("s1", PcRemoteActions.SET_VOLUME, percent = 50),
                200
            ).isValid
        )
        assertFalse(
            PcRemoteProtocolValidator.validateCommand(
                PcRemoteCommandPayload("s1", PcRemoteActions.SET_VOLUME, percent = -1),
                200
            ).isValid
        )
    }

    @Test
    fun `screen mirror and pc display binary frames round trip accurately`() {
        val h264 = byteArrayOf(0, 0, 0, 1, 0x65)
        val screenBytes = ScreenMirrorBinaryProtocol.encode(
            ScreenMirrorBinaryProtocol.FramePacket(
                streamGeneration = 5L,
                sequenceNumber = 12L,
                presentationTimeUs = 4500L,
                width = 1280,
                height = 720,
                rotationDegrees = 0,
                codecConfigVersion = 1,
                flags = ScreenMirrorProtocolConstants.FLAG_KEY_FRAME,
                payload = h264
            )
        )
        val screenDecoded = ScreenMirrorBinaryProtocol.tryDecode(screenBytes)
        assertNotNull(screenDecoded)
        assertEquals(5L, screenDecoded!!.streamGeneration)
        assertEquals(1280, screenDecoded.width)
        screenBytes[0] = 0
        assertNull(ScreenMirrorBinaryProtocol.tryDecode(screenBytes))

        val jpeg = byteArrayOf(1, 2, 3, 4)
        val displayBytes = PcDisplayBinaryProtocol.encode(
            PcDisplayBinaryProtocol.DisplayFramePacket(
                streamGeneration = 2L,
                sequenceNumber = 8L,
                width = 1920,
                height = 1080,
                flags = PcDisplayProtocolConstants.FLAG_KEY_FRAME,
                payload = jpeg
            )
        )
        val dispDecoded = PcDisplayBinaryProtocol.tryDecode(displayBytes)
        assertNotNull(dispDecoded)
        assertEquals(8L, dispDecoded!!.sequenceNumber)
        assertEquals(1920, dispDecoded.width)
        displayBytes[4] = 99
        assertNull(PcDisplayBinaryProtocol.tryDecode(displayBytes))
    }
}
