package com.nexus.android.protocol

import kotlinx.serialization.Serializable
import java.nio.ByteBuffer
import java.nio.ByteOrder

object ScreenMirrorProtocolConstants {
    const val CAPABILITY_SCREEN_MIRROR_V1 = "screen.mirror.v1"
    const val WEBSOCKET_SCREEN_PATH = "/ws/screen"
    const val HEADER_SESSION = "X-Nexus-Screen-Session"
    const val HEADER_TOKEN = "X-Nexus-Screen-Token"

    const val MAGIC = 0x4E58534D // "NXSM"
    const val VERSION: Short = 1
    const val HEADER_SIZE_BYTES = 44
    const val MAX_PAYLOAD_BYTES = 2 * 1024 * 1024
    const val MAX_WIDTH = 2560
    const val MAX_HEIGHT = 2560

    const val FLAG_NONE = 0
    const val FLAG_KEY_FRAME = 1 shl 0
    const val FLAG_CODEC_CONFIG = 1 shl 1
    const val FLAG_END_OF_STREAM = 1 shl 2
}

object ScreenMirrorBinaryProtocol {
    data class FramePacket(
        val streamGeneration: Long,
        val sequenceNumber: Long,
        val presentationTimeUs: Long,
        val width: Int,
        val height: Int,
        val rotationDegrees: Int,
        val codecConfigVersion: Int,
        val flags: Int,
        val payload: ByteArray
    )

    fun encode(packet: FramePacket): ByteArray {
        require(packet.payload.size <= ScreenMirrorProtocolConstants.MAX_PAYLOAD_BYTES) {
            "Screen frame payload exceeds 2 MiB."
        }
        require(packet.width in 1..ScreenMirrorProtocolConstants.MAX_WIDTH &&
                packet.height in 1..ScreenMirrorProtocolConstants.MAX_HEIGHT) {
            "Invalid screen dimensions ${packet.width}x${packet.height}."
        }
        require(packet.rotationDegrees in listOf(0, 90, 180, 270)) {
            "Unsupported rotation ${packet.rotationDegrees}."
        }

        val out = ByteArray(ScreenMirrorProtocolConstants.HEADER_SIZE_BYTES + packet.payload.size)
        val buf = ByteBuffer.wrap(out).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(ScreenMirrorProtocolConstants.MAGIC)
        buf.putShort(ScreenMirrorProtocolConstants.VERSION)
        buf.putShort(packet.flags.toShort())
        buf.putLong(packet.streamGeneration)
        buf.putLong(packet.sequenceNumber)
        buf.putLong(packet.presentationTimeUs)
        buf.putShort(packet.width.toShort())
        buf.putShort(packet.height.toShort())
        buf.putShort(packet.rotationDegrees.toShort())
        buf.putShort(packet.codecConfigVersion.toShort())
        buf.putInt(packet.payload.size)
        System.arraycopy(packet.payload, 0, out, ScreenMirrorProtocolConstants.HEADER_SIZE_BYTES, packet.payload.size)
        return out
    }

    fun tryDecode(data: ByteArray): FramePacket? {
        if (data.size < ScreenMirrorProtocolConstants.HEADER_SIZE_BYTES) return null
        val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
        if (buf.int != ScreenMirrorProtocolConstants.MAGIC) return null
        if (buf.short != ScreenMirrorProtocolConstants.VERSION) return null
        val flags = buf.short.toInt() and 0xFFFF
        val streamGen = buf.long
        val seq = buf.long
        val ptsUs = buf.long
        val width = buf.short.toInt() and 0xFFFF
        val height = buf.short.toInt() and 0xFFFF
        val rotation = buf.short.toInt() and 0xFFFF
        val cfgVersion = buf.short.toInt() and 0xFFFF
        val payloadLen = buf.int
        if (width !in 1..ScreenMirrorProtocolConstants.MAX_WIDTH ||
            height !in 1..ScreenMirrorProtocolConstants.MAX_HEIGHT ||
            rotation !in listOf(0, 90, 180, 270) ||
            payloadLen < 0 ||
            payloadLen > ScreenMirrorProtocolConstants.MAX_PAYLOAD_BYTES ||
            data.size != ScreenMirrorProtocolConstants.HEADER_SIZE_BYTES + payloadLen
        ) {
            return null
        }
        val payload = data.copyOfRange(ScreenMirrorProtocolConstants.HEADER_SIZE_BYTES, data.size)
        return FramePacket(streamGen, seq, ptsUs, width, height, rotation, cfgVersion, flags, payload)
    }
}

@Serializable
data class ScreenMirrorStartRequestPayload(
    val sessionId: String,
    val maxLongEdge: Int = 1280,
    val targetFps: Int = 30,
    val bitrateBps: Int = 4_000_000
)

@Serializable
data class ScreenMirrorSessionAcceptPayload(
    val sessionId: String,
    val token: String,
    val webSocketPath: String,
    val width: Int,
    val height: Int,
    val fps: Int,
    val streamGeneration: Long,
    val codec: String = "video/avc"
)

@Serializable
data class ScreenMirrorSessionRejectPayload(
    val sessionId: String,
    val reason: String,
    val message: String? = null
)

@Serializable
data class ScreenMirrorSessionStopPayload(
    val sessionId: String,
    val reason: String = "user_stopped"
)

@Serializable
data class ScreenMirrorKeyframeRequestPayload(
    val sessionId: String,
    val streamGeneration: Long = 0
)

@Serializable
data class ScreenMirrorStatePayload(
    val sessionId: String,
    val state: String,
    val width: Int = 0,
    val height: Int = 0,
    val fps: Int = 0,
    val streamGeneration: Long = 0,
    val reason: String? = null
)
