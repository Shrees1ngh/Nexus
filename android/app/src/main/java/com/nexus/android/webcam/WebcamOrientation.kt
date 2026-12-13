package com.nexus.android.webcam

import java.util.concurrent.atomic.AtomicLong

/**
 * Pure Kotlin orientation helpers for Camera2 capture and TextureView preview.
 * All returned video rotation values are clockwise degrees required to turn the
 * encoded sensor buffer upright on Windows.
 */
object WebcamOrientation {
    /**
     * Rounds raw [OrientationEventListener] degrees (0..359 clockwise from natural portrait)
     * to the nearest cardinal angle {0, 90, 180, 270}, or null if unknown.
     */
    fun roundDeviceOrientation(rawDegrees: Int): Int? {
        if (rawDegrees < 0) return null
        val normalized = ((rawDegrees % 360) + 360) % 360
        return when {
            normalized < 45 || normalized >= 315 -> 0
            normalized < 135 -> 90
            normalized < 225 -> 180
            else -> 270
        }
    }

    /**
     * Computes clockwise pixel rotation needed to turn an encoded Camera2 buffer upright.
     *
     * Uses OrientationEventListener convention (clockwise physical rotation from portrait):
     *   - Rear camera:  (sensorOrientation + deviceOrientationCW) % 360
     *   - Front camera: (sensorOrientation - deviceOrientationCW + 360) % 360
     *
     * Example (typical Motorola Edge 50 Fusion):
     *   - Rear (sensor=90), upright (0)            -> 90° CW (720x1280 portrait)
     *   - Rear (sensor=90), landscape-left (270)   -> 0° CW (1280x720 landscape)
     *   - Rear (sensor=90), landscape-right (90)   -> 180° CW
     *   - Front (sensor=270), upright (0)          -> 270° CW (720x1280 portrait)
     *   - Front (sensor=270), landscape-left (270) -> 0° CW (1280x720 landscape)
     */
    fun computeClockwiseVideoRotation(
        sensorOrientationDeg: Int,
        deviceOrientationCwDeg: Int,
        isFrontCamera: Boolean
    ): Int {
        val sensor = ((sensorOrientationDeg % 360) + 360) % 360
        val device = ((deviceOrientationCwDeg % 360) + 360) % 360
        val result = if (isFrontCamera) {
            (sensor - device + 360) % 360
        } else {
            (sensor + device) % 360
        }
        return when (result) {
            0, 90, 180, 270 -> result
            else -> 0
        }
    }

    /**
     * Computes non-distorting fit-center / center-crop scale factors for a TextureView
     * displaying a Camera2 buffer whose natural dimensions are [bufferWidth]x[bufferHeight].
     */
    fun computePreviewScale(
        viewWidth: Float,
        viewHeight: Float,
        bufferWidth: Float,
        bufferHeight: Float,
        displayRotationDeg: Int,
        centerCrop: Boolean = false
    ): Pair<Float, Float> {
        if (viewWidth <= 0f || viewHeight <= 0f || bufferWidth <= 0f || bufferHeight <= 0f) {
            return 1f to 1f
        }
        val swap = displayRotationDeg == 0 || displayRotationDeg == 180
        val contentW = if (swap) bufferHeight else bufferWidth
        val contentH = if (swap) bufferWidth else bufferHeight
        val contentAspect = contentW / contentH
        val viewAspect = viewWidth / viewHeight

        return if (centerCrop) {
            if (contentAspect > viewAspect) {
                (contentAspect / viewAspect) to 1f
            } else {
                1f to (viewAspect / contentAspect)
            }
        } else {
            if (contentAspect > viewAspect) {
                1f to (viewAspect / contentAspect)
            } else {
                (contentAspect / viewAspect) to 1f
            }
        }
    }
}

/**
 * Rolling monotonic telemetry meter that avoids resetting FPS/bitrate to 0.0 on window rollover.
 */
class RollingRateMeter(
    private val updateIntervalNs: Long = 500_000_000L,
    private val windowRolloverNs: Long = 2_000_000_000L,
    private val staleAfterNs: Long = 2_000_000_000L
) {
    private var windowStartNs: Long = 0L
    private var lastFrameNs: Long = 0L
    private var windowFrames: Long = 0L
    private var windowBytes: Long = 0L
    private var lastFps: Double = 0.0
    private var lastBitrateKbps: Double = 0.0

    @Synchronized
    fun record(bytes: Long, nowNs: Long): Pair<Double, Double> {
        if (windowStartNs == 0L || (lastFrameNs > 0L && nowNs - lastFrameNs > staleAfterNs)) {
            windowStartNs = nowNs
            windowFrames = 0L
            windowBytes = 0L
        }
        lastFrameNs = nowNs
        windowFrames++
        windowBytes += bytes.coerceAtLeast(0L)
        val elapsedNs = nowNs - windowStartNs
        if (elapsedNs >= updateIntervalNs && elapsedNs > 0L) {
            val elapsedSec = elapsedNs / 1_000_000_000.0
            lastFps = windowFrames / elapsedSec
            lastBitrateKbps = (windowBytes * 8.0 / 1000.0) / elapsedSec
            if (elapsedNs >= windowRolloverNs) {
                windowStartNs = nowNs
                windowFrames = 0L
                windowBytes = 0L
            }
        }
        return lastFps to lastBitrateKbps
    }

    @Synchronized
    fun reset() {
        windowStartNs = 0L
        lastFrameNs = 0L
        windowFrames = 0L
        windowBytes = 0L
        lastFps = 0.0
        lastBitrateKbps = 0.0
    }

    @Synchronized
    fun snapshot(nowNs: Long = System.nanoTime()): Pair<Double, Double> {
        if (lastFrameNs > 0L && nowNs - lastFrameNs > staleAfterNs) {
            return 0.0 to 0.0
        }
        return lastFps to lastBitrateKbps
    }
}
