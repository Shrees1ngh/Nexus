package com.nexus.android.protocol

import com.nexus.android.pcdisplay.PcDisplayViewportMath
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

    @Test
    fun `pc display viewport math maps fitted and zoomed points and ignores letterbox margins`() {
        // Portrait viewport 1000x1600 showing 16:9 bitmap (1280x720) -> drawn 1000x562.5 centered vertically (top=518.75, bottom=1081.25).
        assertNull(
            PcDisplayViewportMath.mapViewportPointToDisplayNormalized(
                tapX = 500f,
                tapY = 100f,
                viewportWidth = 1000f,
                viewportHeight = 1600f,
                bitmapWidth = 1280,
                bitmapHeight = 720
            )
        )

        val center = PcDisplayViewportMath.mapViewportPointToDisplayNormalized(
            tapX = 500f,
            tapY = 800f,
            viewportWidth = 1000f,
            viewportHeight = 1600f,
            bitmapWidth = 1280,
            bitmapHeight = 720
        )
        assertNotNull(center)
        assertEquals(0.5, center!!.normX, 0.01)
        assertEquals(0.5, center.normY, 0.01)

        val topLeft = PcDisplayViewportMath.mapViewportPointToDisplayNormalized(
            tapX = 0f,
            tapY = 519f,
            viewportWidth = 1000f,
            viewportHeight = 1600f,
            bitmapWidth = 1280,
            bitmapHeight = 720
        )
        assertNotNull(topLeft)
        assertEquals(0.0, topLeft!!.normX, 0.01)
        assertTrue(topLeft.normY < 0.02)

        // At 1x zoom, pan always clamps to (0, 0). At 2x zoom, pan clamps within overflow bounds.
        val (p1x, p1y) = PcDisplayViewportMath.clampPan(150f, 150f, 1000f, 1600f, 1280, 720, zoom = 1f)
        assertEquals(0f, p1x, 0.01f)
        assertEquals(0f, p1y, 0.01f)

        val (p2x, p2y) = PcDisplayViewportMath.clampPan(999f, 999f, 1000f, 1600f, 1280, 720, zoom = 2f)
        assertEquals(500f, p2x, 0.5f)
        assertEquals(0f, p2y, 0.01f)
    }
}
