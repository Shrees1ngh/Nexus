package com.nexus.android.webcam

import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

enum class WebcamPreset(
    val label: String,
    val width: Int,
    val height: Int,
    val fps: Int,
    val bitrateBps: Int
) {
    DATA_SAVER("Data Saver", 640, 480, 30, 2_000_000),
    BALANCED("Balanced", 1280, 720, 30, 5_000_000),
    HIGH_QUALITY("High Quality", 1920, 1080, 30, 8_000_000);

    companion object {
        val DEFAULT = BALANCED
    }
}

enum class CameraFacing {
    BACK,
    FRONT
}

enum class WebcamCaptureState {
    IDLE,
    REQUESTING_PERMISSION,
    STARTING,
    CAPTURING,
    RECONFIGURING,
    STOPPING,
    ERROR
}

data class VideoResolution(val width: Int, val height: Int) {
    val pixelCount: Long get() = width.toLong() * height.toLong()
    override fun toString(): String = "${width}×${height}"
}

data class FpsRangeInfo(val minFps: Int, val maxFps: Int)

data class CameraCapabilityInfo(
    val cameraId: String,
    val facing: CameraFacing,
    val supportedResolutions: List<VideoResolution>,
    val supportedFpsRanges: List<FpsRangeInfo>,
    val sensorOrientationDeg: Int,
    val hasFlash: Boolean,
    val hasAutofocus: Boolean,
    val maxDigitalZoom: Float,
    val hardwareLevel: String
)

data class EncoderCapabilityInfo(
    val codecName: String,
    val isHardwareAccelerated: Boolean,
    val supportsSurfaceInput: Boolean,
    val maxWidth: Int,
    val maxHeight: Int,
    val maxFps: Int
)

data class WebcamVideoConfig(
    val width: Int,
    val height: Int,
    val fps: Int,
    val bitrateBps: Int,
    val keyframeIntervalSeconds: Int = 1,
    val codecName: String = "",
    val isHardwareAccelerated: Boolean = false
) {
    val resolutionLabel: String get() = "${width}×${height} @ ${fps} fps"
}

/**
 * Encoded H.264/AVC video access unit contract for future secure Windows streaming.
 *
 * Payload format: Annex B byte stream (start codes 0x00 0x00 0x00 0x01) as emitted by
 * standard Android MediaCodec `video/avc` encoders.
 *
 * Orientation contract: [rotationDegrees] carries the clockwise rotation required to
 * present the frame upright relative to the encoded pixel buffer. Local front-camera
 * preview mirroring is never baked into the encoded stream.
 */
data class EncodedVideoAccessUnit(
    val sessionId: String,
    val streamGeneration: Long,
    val sequenceNumber: Long,
    val payload: ByteArray,
    val presentationTimeUs: Long,
    val isKeyFrame: Boolean,
    val isCodecConfig: Boolean,
    val codecConfigVersion: Int,
    val width: Int,
    val height: Int,
    val rotationDegrees: Int
)

fun interface EncodedFrameConsumer {
    /**
     * Delivers one encoded access unit. Must not block indefinitely.
     * Return false to signal backpressure/drop so the dispatcher can resynchronize on the next keyframe.
     */
    fun onEncodedFrame(frame: EncodedVideoAccessUnit): Boolean
}

data class WebcamSessionTelemetry(
    val framesEncoded: Long = 0,
    val codecConfigCount: Long = 0,
    val keyFrameCount: Long = 0,
    val droppedFrameCount: Long = 0,
    val resyncRequired: Boolean = false,
    val lastPresentationTimeUs: Long = 0,
    val measuredFps: Double = 0.0,
    val measuredBitrateKbps: Double = 0.0,
    val lastPayloadBytes: Int = 0
)

/**
 * Selects the best supported video configuration for a requested preset without
 * over-reporting resolutions unsupported by either Camera2 or the H.264 encoder.
 */
object WebcamConfigSelector {
    fun selectLiveConfig(
        preset: WebcamPreset,
        camera: CameraCapabilityInfo,
        encoder: EncoderCapabilityInfo,
        isPortrait: Boolean
    ): WebcamVideoConfig? {
        if (!isPortrait) {
            return selectBestConfig(preset, camera, encoder)
        }
        if (!encoder.supportsSurfaceInput) return null
        val encoderCapable = camera.supportedResolutions.filter { res ->
            res.width % 2 == 0 &&
                res.height % 2 == 0 &&
                res.width <= encoder.maxWidth &&
                res.height <= encoder.maxHeight &&
                res.width <= WebcamPreset.HIGH_QUALITY.width &&
                res.height <= WebcamPreset.HIGH_QUALITY.height
        }
        // In portrait, use consistent 4:3 framing across ALL presets (480p/720p/1080p) so switching
        // quality never jumps dimensions or zooms in more on 1080p than on 720p/480p.
        val portraitFourByThree = when (preset) {
            WebcamPreset.DATA_SAVER -> encoderCapable.firstOrNull { it.width == 640 && it.height == 480 }
            WebcamPreset.BALANCED -> encoderCapable.firstOrNull { it.width == 1280 && it.height == 960 }
                ?: encoderCapable.firstOrNull { it.width == 1440 && it.height == 1080 }
            WebcamPreset.HIGH_QUALITY -> encoderCapable.firstOrNull { it.width == 1440 && it.height == 1080 }
                ?: encoderCapable.firstOrNull { it.width == 1280 && it.height == 960 }
        } ?: return selectBestConfig(preset, camera, encoder)

        val actualFps = minOf(preset.fps, encoder.maxFps.coerceAtLeast(15))
        return WebcamVideoConfig(
            width = portraitFourByThree.width,
            height = portraitFourByThree.height,
            fps = actualFps,
            bitrateBps = preset.bitrateBps,
            keyframeIntervalSeconds = 2,
            codecName = encoder.codecName,
            isHardwareAccelerated = encoder.isHardwareAccelerated
        )
    }

    fun selectBestConfig(
        preset: WebcamPreset,
        camera: CameraCapabilityInfo,
        encoder: EncoderCapabilityInfo
    ): WebcamVideoConfig? {
        if (!encoder.supportsSurfaceInput) return null

        val encoderCapable = camera.supportedResolutions.filter { res ->
            res.width % 2 == 0 &&
                res.height % 2 == 0 &&
                res.width <= encoder.maxWidth &&
                res.height <= encoder.maxHeight &&
                res.width <= WebcamPreset.HIGH_QUALITY.width &&
                res.height <= WebcamPreset.HIGH_QUALITY.height
        }
        if (encoderCapable.isEmpty()) return null

        val exact = encoderCapable.firstOrNull { it.width == preset.width && it.height == preset.height }
        val fallbackFourByThree = when (preset) {
            WebcamPreset.DATA_SAVER -> encoderCapable.firstOrNull { it.width == 640 && it.height == 480 }
            WebcamPreset.BALANCED -> encoderCapable.firstOrNull { it.width == 1280 && it.height == 960 }
                ?: encoderCapable.firstOrNull { it.width == 1440 && it.height == 1080 }
            WebcamPreset.HIGH_QUALITY -> encoderCapable.firstOrNull { it.width == 1440 && it.height == 1080 }
                ?: encoderCapable.firstOrNull { it.width == 1280 && it.height == 960 }
        }
        val chosen = exact
            ?: fallbackFourByThree
            ?: encoderCapable
                .filter { it.pixelCount <= preset.width.toLong() * preset.height.toLong() }
                .maxByOrNull { it.pixelCount }
            ?: encoderCapable.minByOrNull { it.pixelCount }
            ?: return null

        val actualFps = minOf(preset.fps, encoder.maxFps.coerceAtLeast(15))
        val bitrateScale = chosen.pixelCount.toDouble() / (preset.width.toLong() * preset.height.toLong()).toDouble()
        val adjustedBitrate = (preset.bitrateBps * bitrateScale.coerceIn(0.25, 1.0)).toInt()

        return WebcamVideoConfig(
            width = chosen.width,
            height = chosen.height,
            fps = actualFps,
            bitrateBps = adjustedBitrate,
            keyframeIntervalSeconds = 2,
            codecName = encoder.codecName,
            isHardwareAccelerated = encoder.isHardwareAccelerated
        )
    }
}

/**
 * Thread-safe capture state machine rejecting duplicate starts and stale generation callbacks.
 */
class WebcamStateMachine {
    private val lock = Any()
    private var state: WebcamCaptureState = WebcamCaptureState.IDLE
    private var generation: Long = 0

    val currentState: WebcamCaptureState get() = synchronized(lock) { state }
    val currentGeneration: Long get() = synchronized(lock) { generation }

    fun beginRequestingPermission(): Boolean = synchronized(lock) {
        if (state != WebcamCaptureState.IDLE && state != WebcamCaptureState.ERROR) return false
        state = WebcamCaptureState.REQUESTING_PERMISSION
        true
    }

    fun beginStart(): Long? = synchronized(lock) {
        if (state == WebcamCaptureState.STARTING ||
            state == WebcamCaptureState.CAPTURING ||
            state == WebcamCaptureState.RECONFIGURING ||
            state == WebcamCaptureState.STOPPING
        ) {
            return null
        }
        generation += 1
        state = WebcamCaptureState.STARTING
        generation
    }

    fun markCapturing(gen: Long): Boolean = synchronized(lock) {
        if (gen != generation || state != WebcamCaptureState.STARTING && state != WebcamCaptureState.RECONFIGURING) {
            return false
        }
        state = WebcamCaptureState.CAPTURING
        true
    }

    fun beginReconfigure(): Long? = synchronized(lock) {
        if (state != WebcamCaptureState.CAPTURING) return null
        generation += 1
        state = WebcamCaptureState.RECONFIGURING
        generation
    }

    fun beginStop(): Long = synchronized(lock) {
        generation += 1
        if (state != WebcamCaptureState.IDLE) {
            state = WebcamCaptureState.STOPPING
        }
        generation
    }

    fun markIdle(gen: Long): Boolean = synchronized(lock) {
        if (gen != generation) return false
        state = WebcamCaptureState.IDLE
        true
    }

    fun markError(gen: Long): Boolean = synchronized(lock) {
        if (gen != generation) return false
        state = WebcamCaptureState.ERROR
        true
    }

    fun isCurrentGeneration(gen: Long): Boolean = synchronized(lock) { gen == generation }
}

/**
 * Bounded non-blocking encoded-frame dispatcher.
 *
 * Unlike raw decoded video, dependent H.264 P-frames cannot be dropped arbitrarily without
 * corrupting decoder state. When backpressure causes a drop, this dispatcher caches the latest
 * codec configuration (SPS/PPS), sets [resyncRequired], invokes [onSyncFrameRequested], and
 * resumes cleanly from the next keyframe (re-emitting codec config if needed).
 */
class BoundedEncodedFrameDispatcher(
    @Suppress("UNUSED_PARAMETER") private val capacity: Int = 30,
    private val onSyncFrameRequested: () -> Unit = {}
) {
    private val resyncRequired = AtomicBoolean(false)
    private val droppedCount = AtomicLong(0)
    private val configCount = AtomicLong(0)
    private val keyFrameCount = AtomicLong(0)
    private val encodedCount = AtomicLong(0)
    private val lastPtsUs = AtomicLong(0)
    private val lastBytes = AtomicInteger(0)

    @Volatile
    private var latestCodecConfig: EncodedVideoAccessUnit? = null

    @Volatile
    private var lastSyncReqNs: Long = 0L

    @Volatile
    var consumer: EncodedFrameConsumer? = null

    fun offer(frame: EncodedVideoAccessUnit): Boolean {
        lastPtsUs.set(frame.presentationTimeUs)
        lastBytes.set(frame.payload.size)

        if (frame.isCodecConfig) {
            latestCodecConfig = frame
            configCount.incrementAndGet()
            // Always try to keep codec config fresh for any downstream consumer.
            val c = consumer
            if (c != null) {
                c.onEncodedFrame(frame)
            }
            return true
        }

        encodedCount.incrementAndGet()
        if (frame.isKeyFrame) {
            keyFrameCount.incrementAndGet()
        }

        val activeConsumer = consumer
        if (activeConsumer == null) {
            // No network consumer attached yet: drop cleanly without accumulating frames in memory.
            return true
        }

        if (resyncRequired.get()) {
            if (!frame.isKeyFrame) {
                droppedCount.incrementAndGet()
                return false
            }
            // Keyframe arrived: resend cached SPS/PPS first so decoder can resync cleanly.
            latestCodecConfig?.let { activeConsumer.onEncodedFrame(it) }
            resyncRequired.set(false)
        }

        val accepted = activeConsumer.onEncodedFrame(frame)
        if (!accepted) {
            resyncRequired.set(true)
            droppedCount.incrementAndGet()
            val nowNs = System.nanoTime()
            if (lastSyncReqNs == 0L || (nowNs - lastSyncReqNs) >= 500_000_000L) {
                lastSyncReqNs = nowNs
                onSyncFrameRequested()
            }
            return false
        }
        return true
    }

    fun getLatestCodecConfig(): EncodedVideoAccessUnit? = latestCodecConfig

    fun reset() {
        resyncRequired.set(false)
        latestCodecConfig = null
        lastSyncReqNs = 0L
        droppedCount.set(0)
        configCount.set(0)
        keyFrameCount.set(0)
        encodedCount.set(0)
        lastPtsUs.set(0)
        lastBytes.set(0)
    }

    fun snapshotTelemetry(measuredFps: Double, measuredBitrateKbps: Double): WebcamSessionTelemetry =
        WebcamSessionTelemetry(
            framesEncoded = encodedCount.get(),
            codecConfigCount = configCount.get(),
            keyFrameCount = keyFrameCount.get(),
            droppedFrameCount = droppedCount.get(),
            resyncRequired = resyncRequired.get(),
            lastPresentationTimeUs = lastPtsUs.get(),
            measuredFps = measuredFps,
            measuredBitrateKbps = measuredBitrateKbps,
            lastPayloadBytes = lastBytes.get()
        )
}
