package com.nexus.android.webcam

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WebcamBinaryProtocolTests {

    @Test
    fun encodeDecodeRoundTripMatchesWindowsContract() {
        val annexB = byteArrayOf(0x00, 0x00, 0x00, 0x01, 0x65, 0x88.toByte(), 0x84.toByte(), 0x00)
        val unit = EncodedVideoAccessUnit(
            sessionId = "sess-1",
            streamGeneration = 7L,
            sequenceNumber = 42L,
            payload = annexB,
            presentationTimeUs = 123_456_789L,
            isKeyFrame = true,
            isCodecConfig = false,
            codecConfigVersion = 2,
            width = 1280,
            height = 720,
            rotationDegrees = 90
        )

        val encoded = WebcamBinaryProtocol.encode(unit)
        assertEquals(WebcamBinaryProtocol.HEADER_SIZE_BYTES + annexB.size, encoded.size)

        val decoded = WebcamBinaryProtocol.decode(encoded, sessionId = "sess-1")
        assertNotNull(decoded)
        assertEquals(7L, decoded!!.streamGeneration)
        assertEquals(42L, decoded.sequenceNumber)
        assertEquals(123_456_789L, decoded.presentationTimeUs)
        assertEquals(1280, decoded.width)
        assertEquals(720, decoded.height)
        assertEquals(90, decoded.rotationDegrees)
        assertEquals(2, decoded.codecConfigVersion)
        assertTrue(decoded.isKeyFrame)
        assertArrayEquals(annexB, decoded.payload)
    }

    @Test
    fun rejectsMalformedPackets() {
        assertNull(WebcamBinaryProtocol.decode(ByteArray(10)))
        val badMagic = ByteArray(WebcamBinaryProtocol.HEADER_SIZE_BYTES)
        badMagic[0] = 0x55
        assertNull(WebcamBinaryProtocol.decode(badMagic))

        val unit = EncodedVideoAccessUnit("s", 1, 1, byteArrayOf(0, 0, 0, 1, 0x67), 0, false, true, 1, 640, 480, 0)
        val encoded = WebcamBinaryProtocol.encode(unit)
        assertNull(WebcamBinaryProtocol.decode(encoded.copyOf(encoded.size - 1)))
    }

    @Test
    fun buildsDedicatedVideoWebSocketUrlWithoutQueryCredentials() {
        val url = WebcamVideoStreamer.buildVideoUrl("wss://192.168.1.10:5443/ws")
        assertEquals("wss://192.168.1.10:5443/ws/webcam", url)
    }

    @Test
    fun normalizesAvccLengthPrefixedNalsToAnnexB() {
        val avcc = byteArrayOf(0, 0, 0, 3, 0x67, 0x42, 0x00, 0, 0, 0, 2, 0x68, 0xCE.toByte())
        val annexB = WebcamBinaryProtocol.normalizeToAnnexB(avcc)
        assertEquals(13, annexB.size)
        assertEquals(0, annexB[0].toInt())
        assertEquals(0, annexB[1].toInt())
        assertEquals(0, annexB[2].toInt())
        assertEquals(1, annexB[3].toInt())
        assertEquals(0x67.toByte(), annexB[4])
    }
}
