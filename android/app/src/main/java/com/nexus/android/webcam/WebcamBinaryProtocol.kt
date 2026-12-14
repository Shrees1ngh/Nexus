package com.nexus.android.webcam

import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Compact binary framing protocol mirroring Windows `WebcamBinaryProtocol.cs`.
 * All fields are little-endian.
 *
 * Layout (44-byte header + Annex B H.264 payload):
 *   0..3   magic (u32) = 0x4E585646 ("NXVF")
 *   4..5   version (u16) = 1
 *   6..7   flags (u16): bit0=KEY_FRAME, bit1=CODEC_CONFIG, bit2=END_OF_STREAM
 *   8..15  streamGeneration (u64)
 *   16..23 sequenceNumber (u64)
 *   24..31 presentationTimeUs (i64)
 *   32..33 width (u16)
 *   34..35 height (u16)
 *   36..37 rotationDegrees (u16) in {0, 90, 180, 270}
 *   38..39 codecConfigVersion (u16)
 *   40..43 payloadLength (u32)
 *   44..   payload (Annex B H.264 NAL units)
 */
object WebcamBinaryProtocol {
    const val MAGIC: Int = 0x4E585646
    const val VERSION: Short = 1
    const val HEADER_SIZE_BYTES: Int = 44
    const val MAX_PAYLOAD_BYTES: Int = 2 * 1024 * 1024
    const val MAX_WIDTH: Int = 1920
    const val MAX_HEIGHT: Int = 1080
    const val WS_VIDEO_PATH: String = "/ws/webcam"
    const val MSG_SESSION_REQUEST: String = "webcam.session.request"
    const val MSG_SESSION_ACCEPT: String = "webcam.session.accept"
    const val MSG_SESSION_REJECT: String = "webcam.session.reject"
    const val MSG_SESSION_STOP: String = "webcam.session.stop"
    const val MSG_KEYFRAME_REQUEST: String = "webcam.keyframe.request"
    const val MSG_SESSION_ERROR: String = "webcam.session.error"
    const val MSG_START_REQUEST: String = "webcam.start.request"
    const val MSG_START_REJECT: String = "webcam.start.reject"
    const val MSG_REMOTE_COMMAND: String = "webcam.command"
    const val MSG_REMOTE_COMMAND_ACK: String = "webcam.command.ack"
    const val MSG_REMOTE_STATE: String = "webcam.state"

    const val CMD_SWITCH_CAMERA: String = "switch_camera"
    const val CMD_SET_QUALITY: String = "set_quality"
    const val CMD_SET_ZOOM: String = "set_zoom"
    const val CMD_SET_FLASHLIGHT: String = "set_flashlight"
    const val CMD_SET_FOCUS_MODE: String = "set_focus_mode"
    const val CMD_TRIGGER_FOCUS: String = "trigger_focus"
    const val CMD_PAUSE: String = "pause"
    const val CMD_RESUME: String = "resume"
    const val CMD_STOP: String = "stop"

    const val FLAG_NONE: Int = 0
    const val FLAG_KEY_FRAME: Int = 1 shl 0
    const val FLAG_CODEC_CONFIG: Int = 1 shl 1
    const val FLAG_END_OF_STREAM: Int = 1 shl 2

    fun encode(unit: EncodedVideoAccessUnit, endOfStream: Boolean = false): ByteArray {
        val normalizedPayload = normalizeToAnnexB(unit.payload)
        require(normalizedPayload.size <= MAX_PAYLOAD_BYTES) {
            "Payload size ${normalizedPayload.size} exceeds max $MAX_PAYLOAD_BYTES"
        }
        require(unit.width in 1..MAX_WIDTH && unit.height in 1..MAX_HEIGHT) {
            "Invalid frame dimensions ${unit.width}x${unit.height}"
        }
        val normalizedRotation = normalizeRotation(unit.rotationDegrees)
        var flags = FLAG_NONE
        if (unit.isKeyFrame) flags = flags or FLAG_KEY_FRAME
        if (unit.isCodecConfig) flags = flags or FLAG_CODEC_CONFIG
        if (endOfStream) flags = flags or FLAG_END_OF_STREAM

        val buf = ByteBuffer.allocate(HEADER_SIZE_BYTES + normalizedPayload.size).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(MAGIC)
        buf.putShort(VERSION)
        buf.putShort(flags.toShort())
        buf.putLong(unit.streamGeneration)
        buf.putLong(unit.sequenceNumber)
        buf.putLong(unit.presentationTimeUs)
        buf.putShort(unit.width.toShort())
        buf.putShort(unit.height.toShort())
        buf.putShort(normalizedRotation.toShort())
        buf.putShort(unit.codecConfigVersion.toShort())
        buf.putInt(normalizedPayload.size)
        buf.put(normalizedPayload)
        return buf.array()
    }

    /**
     * Ensures H.264 access units are formatted as Annex B (00 00 00 01 start codes).
     * Leaves valid Annex B buffers untouched; converts 4-byte length-prefixed AVCC NALs if encountered.
     */
    fun normalizeToAnnexB(bytes: ByteArray): ByteArray {
        if (bytes.size >= 4 && bytes[0].toInt() == 0 && bytes[1].toInt() == 0 &&
            (bytes[2].toInt() == 1 || (bytes[2].toInt() == 0 && bytes[3].toInt() == 1))) {
            return bytes
        }
        if (bytes.size < 5) return bytes

        val out = java.io.ByteArrayOutputStream(bytes.size + 16)
        var offset = 0
        var converted = false
        while (offset + 4 <= bytes.size) {
            val len = ((bytes[offset].toInt() and 0xFF) shl 24) or
                ((bytes[offset + 1].toInt() and 0xFF) shl 16) or
                ((bytes[offset + 2].toInt() and 0xFF) shl 8) or
                (bytes[offset + 3].toInt() and 0xFF)
            if (len <= 0 || offset + 4 + len > bytes.size) {
                return if (converted) out.toByteArray() else bytes
            }
            out.write(byteArrayOf(0, 0, 0, 1))
            out.write(bytes, offset + 4, len)
            offset += 4 + len
            converted = true
        }
        return if (converted && offset == bytes.size) out.toByteArray() else bytes
    }

    fun decode(bytes: ByteArray, sessionId: String = ""): EncodedVideoAccessUnit? {
        if (bytes.size < HEADER_SIZE_BYTES) return null
        val buf = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
        val magic = buf.int
        if (magic != MAGIC) return null
        val version = buf.short
        if (version != VERSION) return null
        val flags = buf.short.toInt() and 0xFFFF
        val streamGen = buf.long
        val seq = buf.long
        val ptsUs = buf.long
        val width = buf.short.toInt() and 0xFFFF
        val height = buf.short.toInt() and 0xFFFF
        val rotation = buf.short.toInt() and 0xFFFF
        val cfgVersion = buf.short.toInt() and 0xFFFF
        val payloadLen = buf.int

        if (width !in 1..MAX_WIDTH || height !in 1..MAX_HEIGHT) return null
        if (rotation !in listOf(0, 90, 180, 270)) return null
        if (payloadLen < 0 || payloadLen > MAX_PAYLOAD_BYTES) return null
        if (bytes.size != HEADER_SIZE_BYTES + payloadLen) return null

        val payload = ByteArray(payloadLen)
        buf.get(payload)
        return EncodedVideoAccessUnit(
            sessionId = sessionId,
            streamGeneration = streamGen,
            sequenceNumber = seq,
            payload = payload,
            presentationTimeUs = ptsUs,
            isKeyFrame = (flags and FLAG_KEY_FRAME) != 0,
            isCodecConfig = (flags and FLAG_CODEC_CONFIG) != 0,
            codecConfigVersion = cfgVersion,
            width = width,
            height = height,
            rotationDegrees = rotation
        )
    }

    private fun normalizeRotation(deg: Int): Int = when (((deg % 360) + 360) % 360) {
        0, 90, 180, 270 -> ((deg % 360) + 360) % 360
        else -> 0
    }
}
