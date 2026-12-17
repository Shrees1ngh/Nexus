package com.nexus.android.protocol

import kotlinx.serialization.Serializable
import java.nio.ByteBuffer
import java.nio.ByteOrder

object PcDisplayProtocolConstants {
    const val CAPABILITY_PC_DISPLAY_V1 = "pc.display.v1"
    const val WEBSOCKET_DISPLAY_PATH = "/ws/display"
    const val HEADER_SESSION = "X-Nexus-Display-Session"
    const val HEADER_TOKEN = "X-Nexus-Display-Token"

    const val MAGIC = 0x4E584450 // "NXDP"
    const val VERSION: Short = 1
    const val HEADER_SIZE_BYTES = 32
    const val MAX_PAYLOAD_BYTES = 2 * 1024 * 1024
    const val MAX_WIDTH = 3840
    const val MAX_HEIGHT = 2160

    const val FLAG_NONE = 0
    const val FLAG_KEY_FRAME = 1 shl 0
    const val FLAG_END_OF_STREAM = 1 shl 1
}

object PcDisplayBinaryProtocol {
    data class DisplayFramePacket(
        val streamGeneration: Long,
        val sequenceNumber: Long,
        val width: Int,
        val height: Int,
        val flags: Int,
        val payload: ByteArray
    )

    fun encode(packet: DisplayFramePacket): ByteArray {
        require(packet.payload.size <= PcDisplayProtocolConstants.MAX_PAYLOAD_BYTES) {
            "Display frame exceeds 2 MiB."
        }
        require(packet.width in 1..PcDisplayProtocolConstants.MAX_WIDTH &&
                packet.height in 1..PcDisplayProtocolConstants.MAX_HEIGHT) {
            "Invalid display dimensions ${packet.width}x${packet.height}."
        }
        val out = ByteArray(PcDisplayProtocolConstants.HEADER_SIZE_BYTES + packet.payload.size)
        val buf = ByteBuffer.wrap(out).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(PcDisplayProtocolConstants.MAGIC)
        buf.putShort(PcDisplayProtocolConstants.VERSION)
        buf.putShort(packet.flags.toShort())
        buf.putLong(packet.streamGeneration)
        buf.putLong(packet.sequenceNumber)
        buf.putShort(packet.width.toShort())
        buf.putShort(packet.height.toShort())
        buf.putInt(packet.payload.size)
        System.arraycopy(packet.payload, 0, out, PcDisplayProtocolConstants.HEADER_SIZE_BYTES, packet.payload.size)
        return out
    }

    fun tryDecode(data: ByteArray): DisplayFramePacket? {
        if (data.size < PcDisplayProtocolConstants.HEADER_SIZE_BYTES) return null
        val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
        if (buf.int != PcDisplayProtocolConstants.MAGIC) return null
        if (buf.short != PcDisplayProtocolConstants.VERSION) return null
        val flags = buf.short.toInt() and 0xFFFF
        val streamGen = buf.long
        val seq = buf.long
        val width = buf.short.toInt() and 0xFFFF
        val height = buf.short.toInt() and 0xFFFF
        val payloadLen = buf.int
        if (width !in 1..PcDisplayProtocolConstants.MAX_WIDTH ||
            height !in 1..PcDisplayProtocolConstants.MAX_HEIGHT ||
            payloadLen < 0 ||
            payloadLen > PcDisplayProtocolConstants.MAX_PAYLOAD_BYTES ||
            data.size != PcDisplayProtocolConstants.HEADER_SIZE_BYTES + payloadLen
        ) {
            return null
        }
        val payload = data.copyOfRange(PcDisplayProtocolConstants.HEADER_SIZE_BYTES, data.size)
        return DisplayFramePacket(streamGen, seq, width, height, flags, payload)
    }
}

@Serializable
data class PcDisplayMonitorInfo(
    val displayId: String,
    val label: String,
    val width: Int,
    val height: Int,
    val isPrimary: Boolean
)

@Serializable
data class PcDisplaySessionRequestPayload(
    val sessionId: String,
    val displayId: String = "",
    val maxWidth: Int = 1280,
    val targetFps: Int = 15,
    val quality: Int = 72
)

@Serializable
data class PcDisplaySessionAcceptPayload(
    val sessionId: String,
    val token: String,
    val webSocketPath: String,
    val displayId: String,
    val width: Int,
    val height: Int,
    val streamGeneration: Long
)

@Serializable
data class PcDisplaySessionRejectPayload(
    val sessionId: String,
    val reason: String,
    val message: String? = null
)

@Serializable
data class PcDisplaySessionStopPayload(
    val sessionId: String,
    val reason: String = "user_stopped"
)

@Serializable
data class PcDisplayStatePayload(
    val sessionId: String,
    val isStreaming: Boolean,
    val activeDisplayId: String? = null,
    val width: Int = 0,
    val height: Int = 0,
    val canInjectTouch: Boolean = false,
    val monitors: List<PcDisplayMonitorInfo> = emptyList(),
    val virtualDriverInstalled: Boolean = false
)

@Serializable
data class PcDisplayInputPayload(
    val sessionId: String,
    val displayId: String,
    val action: String,
    val normalizedX: Double,
    val normalizedY: Double
)
