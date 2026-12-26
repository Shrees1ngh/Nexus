package com.nexus.android.webcam

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.view.Surface
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

/**
 * Hardware-preferred H.264/AVC MediaCodec encoder configured for COLOR_FormatSurface
 * and low-latency camera streaming (Annex B output with SPS/PPS tracking).
 */
class H264SurfaceEncoder(
    private val sessionId: String,
    private val streamGeneration: Long,
    private val config: WebcamVideoConfig,
    private val rotationProvider: () -> Int,
    private val callbackHandler: Handler,
    private val onAccessUnit: (EncodedVideoAccessUnit) -> Unit,
    private val onError: (String) -> Unit
) {
    private var codec: MediaCodec? = null
    private var inputSurface: Surface? = null
    private val started = AtomicBoolean(false)
    private val sequence = AtomicLong(0)
    private val codecConfigVersion = AtomicInteger(0)
    private var lastPresentationTimeUs = -1L

    fun start(): Surface {
        val lowLatencyFormat = createVideoFormat(includeLowLatency = true)
        val fallbackFormat = createVideoFormat(includeLowLatency = false)

        var mediaCodec = createCodecInstance()
        val callback = createCodecCallback()
        mediaCodec.setCallback(callback, callbackHandler)

        val configuredLowLatency = runCatching {
            mediaCodec.configure(lowLatencyFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            true
        }.getOrDefault(false)

        if (!configuredLowLatency) {
            runCatching { mediaCodec.release() }
            mediaCodec = createCodecInstance()
            mediaCodec.setCallback(callback, callbackHandler)
            mediaCodec.configure(fallbackFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        }

        val surface = mediaCodec.createInputSurface()
        mediaCodec.start()

        codec = mediaCodec
        inputSurface = surface
        started.set(true)
        android.util.Log.i(
            "Nexus",
            "[Webcam] Encoder started: ${config.codecName.ifBlank { "default-avc" }} ${config.width}x${config.height}@${config.fps} bps=${config.bitrateBps} gop=${config.keyframeIntervalSeconds}s lowLatency=$configuredLowLatency"
        )
        return surface
    }

    private fun createCodecInstance(): MediaCodec =
        if (config.codecName.isNotBlank()) {
            MediaCodec.createByCodecName(config.codecName)
        } else {
            MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        }

    private fun createVideoFormat(includeLowLatency: Boolean): MediaFormat =
        MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, config.width, config.height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, config.bitrateBps)
            setInteger(MediaFormat.KEY_FRAME_RATE, config.fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, config.keyframeIntervalSeconds)
            setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT601_NTSC)
                setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
                setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
            }
            if (includeLowLatency && Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                setInteger(MediaFormat.KEY_LATENCY, 1)
            }
            if (includeLowLatency) {
                setInteger(
                    MediaFormat.KEY_BITRATE_MODE,
                    MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR
                )
            }
            setInteger(MediaFormat.KEY_PRIORITY, 0) // Realtime priority hint
        }

    private fun createCodecCallback(): MediaCodec.Callback =
        object : MediaCodec.Callback() {
                override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {
                    // Unused: encoder consumes frames directly from its input Surface.
                }

                override fun onOutputBufferAvailable(
                    codec: MediaCodec,
                    index: Int,
                    info: MediaCodec.BufferInfo
                ) {
                    if (!started.get()) return
                    var accessUnit: EncodedVideoAccessUnit? = null
                    try {
                        val buffer = codec.getOutputBuffer(index)
                        if (buffer != null && info.size > 0) {
                            buffer.position(info.offset)
                            buffer.limit(info.offset + info.size)
                            val bytes = ByteArray(info.size)
                            buffer.get(bytes)

                            val isConfig = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                            val isKey = (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0
                            val isEos = (info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0

                            if (isConfig) {
                                codecConfigVersion.incrementAndGet()
                            }

                            val safePts = if (lastPresentationTimeUs >= 0 && info.presentationTimeUs <= lastPresentationTimeUs && !isConfig) {
                                lastPresentationTimeUs + 1L
                            } else {
                                info.presentationTimeUs
                            }
                            if (!isConfig) {
                                lastPresentationTimeUs = safePts
                            }

                            if (!isEos) {
                                accessUnit = EncodedVideoAccessUnit(
                                    sessionId = sessionId,
                                    streamGeneration = streamGeneration,
                                    sequenceNumber = sequence.incrementAndGet(),
                                    payload = bytes,
                                    presentationTimeUs = safePts,
                                    isKeyFrame = isKey,
                                    isCodecConfig = isConfig,
                                    codecConfigVersion = codecConfigVersion.get(),
                                    width = config.width,
                                    height = config.height,
                                    rotationDegrees = rotationProvider()
                                )
                            }
                        }
                    } catch (e: Exception) {
                        if (started.get()) {
                            onError("Encoder output error: ${e.message ?: e::class.java.simpleName}")
                        }
                    } finally {
                        // Release the hardware encoder slot BEFORE sending over the network.
                        runCatching { codec.releaseOutputBuffer(index, false) }
                    }
                    if (accessUnit != null && started.get()) {
                        onAccessUnit(accessUnit)
                    }
                }

                override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
                    if (started.get()) {
                        onError("H.264 encoder error: ${e.diagnosticInfo}")
                    }
                }

                override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {
                    // Output SPS/PPS also arrives via BUFFER_FLAG_CODEC_CONFIG.
                }
            }

    fun updateBitrate(bitrateBps: Int) {
        val active = codec ?: return
        if (!started.get()) return
        runCatching {
            val bundle = Bundle().apply {
                putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bitrateBps.coerceAtLeast(300_000))
            }
            active.setParameters(bundle)
        }
    }

    fun requestSyncFrame() {
        val active = codec ?: return
        if (!started.get()) return
        runCatching {
            val bundle = Bundle().apply {
                putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)
            }
            active.setParameters(bundle)
        }
    }

    fun stopAndRelease() {
        started.set(false)
        runCatching { codec?.signalEndOfInputStream() }
        runCatching { codec?.stop() }
        runCatching { codec?.release() }
        runCatching { inputSurface?.release() }
        codec = null
        inputSurface = null
    }
}
