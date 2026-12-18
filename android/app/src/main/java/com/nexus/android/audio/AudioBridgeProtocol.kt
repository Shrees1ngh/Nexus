package com.nexus.android.audio

import java.nio.ByteBuffer
import java.nio.ByteOrder

object AudioBridgeProtocol {
    const val WEBSOCKET_AUDIO_PATH = "/ws/audio"
    const val HEADER_SESSION = "X-Nexus-Audio-Session"
    const val HEADER_TOKEN = "X-Nexus-Audio-Token"

    const val FRAME_MAGIC = 0x4E584155
    const val PROTOCOL_VERSION: Byte = 1
    const val HEADER_SIZE = 16

    const val DIRECTION_PC_TO_PHONE: Byte = 1
    const val DIRECTION_PHONE_TO_PC: Byte = 2
    const val DIRECTION_MIC_TO_PC: Byte = 3

    const val SAMPLE_RATE = 48_000
    const val CHANNELS = 2
    const val PCM_BYTES_PER_FRAME = 3840 // 20 ms @ 48kHz stereo 16-bit
    const val MONO_PCM_BYTES_PER_FRAME = PCM_BYTES_PER_FRAME / 2 // 1920
    const val MAX_PAYLOAD_BYTES = 65_536

    const val MODE_PC_TO_PHONE = "pc_to_phone"
    const val MODE_PHONE_TO_PC = "phone_to_pc"
    const val MODE_MIC_TO_PC = "mic_to_pc"

    const val MSG_SESSION_REQUEST = "audio.session.request"
    const val MSG_SESSION_ACCEPT = "audio.session.accept"
    const val MSG_SESSION_STOP = "audio.session.stop"
    const val MSG_STATE = "audio.state"
    const val MSG_CLIENT_REQUEST = "audio.client.request"

    fun isSupportedMode(mode: String?): Boolean =
        mode == MODE_PC_TO_PHONE || mode == MODE_PHONE_TO_PC || mode == MODE_MIC_TO_PC

    fun monoToStereoPcm16(mono: ByteArray, monoLength: Int, stereoOut: ByteArray): Int {
        val samplePairs = minOf(monoLength, mono.size) / 2
        val maxSamples = stereoOut.size / 4
        val count = minOf(samplePairs, maxSamples)
        var s = 0
        var d = 0
        for (i in 0 until count) {
            val lo = mono[s]
            val hi = mono[s + 1]
            stereoOut[d] = lo
            stereoOut[d + 1] = hi
            stereoOut[d + 2] = lo
            stereoOut[d + 3] = hi
            s += 2
            d += 4
        }
        return d
    }

    data class FrameHeader(
        val version: Byte,
        val direction: Byte,
        val sampleRateDiv100: Int,
        val channels: Int,
        val flags: Byte,
        val sequence: Long,
        val payloadBytes: Int
    ) {
        val sampleRate: Int get() = sampleRateDiv100 * 100
    }

    fun encodePacket(
        direction: Byte,
        sequence: Int,
        pcmPayload: ByteArray,
        payloadLength: Int = pcmPayload.size,
        sampleRate: Int = SAMPLE_RATE,
        channels: Int = CHANNELS
    ): ByteArray {
        val out = ByteArray(HEADER_SIZE + payloadLength)
        val buf = ByteBuffer.wrap(out).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(FRAME_MAGIC)
        buf.put(PROTOCOL_VERSION)
        buf.put(direction)
        buf.putShort((sampleRate / 100).toShort())
        buf.put(channels.toByte())
        buf.put(0)
        buf.putShort(payloadLength.toShort())
        buf.putInt(sequence)
        System.arraycopy(pcmPayload, 0, out, HEADER_SIZE, payloadLength)
        return out
    }

    fun tryParsePacket(data: ByteArray): Pair<FrameHeader, ByteArray>? {
        if (data.size < HEADER_SIZE) return null
        val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
        val magic = buf.int
        if (magic != FRAME_MAGIC) return null
        val version = buf.get()
        if (version != PROTOCOL_VERSION) return null
        val direction = buf.get()
        val sampleRateDiv100 = buf.short.toInt() and 0xFFFF
        val channels = buf.get().toInt() and 0xFF
        val flags = buf.get()
        val payloadBytes = buf.short.toInt() and 0xFFFF
        val sequence = buf.int.toLong() and 0xFFFFFFFFL

        if (payloadBytes <= 0 || payloadBytes > MAX_PAYLOAD_BYTES || HEADER_SIZE + payloadBytes > data.size) {
            return null
        }

        val payload = data.copyOfRange(HEADER_SIZE, HEADER_SIZE + payloadBytes)
        return FrameHeader(version, direction, sampleRateDiv100, channels, flags, sequence, payloadBytes) to payload
    }
}
