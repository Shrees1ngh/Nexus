package com.nexus.android.webcam

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WebcamOrientationTests {
    @Test
    fun roundsDeviceOrientationAnglesAndRejectsUnknown() {
        assertNull(WebcamOrientation.roundDeviceOrientation(-1))
        assertEquals(0, WebcamOrientation.roundDeviceOrientation(0))
        assertEquals(0, WebcamOrientation.roundDeviceOrientation(350))
        assertEquals(90, WebcamOrientation.roundDeviceOrientation(85))
        assertEquals(180, WebcamOrientation.roundDeviceOrientation(175))
        assertEquals(270, WebcamOrientation.roundDeviceOrientation(265))
    }

    @Test
    fun computesClockwiseVideoRotationForRearAndFrontCameras() {
        // Rear (sensor=90)
        assertEquals(90, WebcamOrientation.computeClockwiseVideoRotation(90, 0, isFrontCamera = false))
        assertEquals(180, WebcamOrientation.computeClockwiseVideoRotation(90, 90, isFrontCamera = false))
        assertEquals(270, WebcamOrientation.computeClockwiseVideoRotation(90, 180, isFrontCamera = false))
        assertEquals(0, WebcamOrientation.computeClockwiseVideoRotation(90, 270, isFrontCamera = false))

        // Front (sensor=270)
        assertEquals(270, WebcamOrientation.computeClockwiseVideoRotation(270, 0, isFrontCamera = true))
        assertEquals(180, WebcamOrientation.computeClockwiseVideoRotation(270, 90, isFrontCamera = true))
        assertEquals(90, WebcamOrientation.computeClockwiseVideoRotation(270, 180, isFrontCamera = true))
        assertEquals(0, WebcamOrientation.computeClockwiseVideoRotation(270, 270, isFrontCamera = true))
    }

    @Test
    fun previewScalePreservesAspectRatio() {
        val (sx, sy) = WebcamOrientation.computePreviewScale(
            viewWidth = 900f,
            viewHeight = 1200f,
            bufferWidth = 1280f,
            bufferHeight = 720f,
            displayRotationDeg = 0,
            centerCrop = true
        )
        // Portrait content 720x1280 (aspect 0.5625) inside 3:4 view (0.75) -> scales Y up
        assertEquals(1f, sx, 0.001f)
        assertTrue(sy > 1.3f && sy < 1.35f)

        // Portrait phone (ROTATION_0) inside 16:9 landscape viewport (Fill mode):
        // Undoes TextureView's 3.16x vertical squish so circles stay circular & matches Windows 720x406 crop!
        val (fillX, fillY) = WebcamOrientation.computePreviewScale(
            viewWidth = 1600f,
            viewHeight = 900f,
            bufferWidth = 1280f,
            bufferHeight = 720f,
            displayRotationDeg = 0,
            centerCrop = true
        )
        assertEquals(1f, fillX, 0.001f)
        assertEquals(3.1605f, fillY, 0.01f)

        // Portrait phone (ROTATION_0) inside 16:9 landscape viewport (Fit mode):
        val (fitX, fitY) = WebcamOrientation.computePreviewScale(
            viewWidth = 1600f,
            viewHeight = 900f,
            bufferWidth = 1280f,
            bufferHeight = 720f,
            displayRotationDeg = 0,
            centerCrop = false
        )
        assertEquals(0.3164f, fitX, 0.01f)
        assertEquals(1f, fitY, 0.001f)
    }

    @Test
    fun rollingRateMeterNeverResetsToZeroOnWindowRollover() {
        val meter = RollingRateMeter(updateIntervalNs = 500_000_000L, windowRolloverNs = 2_000_000_000L)
        val start = 1_000_000_000L
        var lastFps = 0.0
        var lastKbps = 0.0
        // Feed 30 fps for 3 seconds (90 frames, 12_500 bytes/frame = ~3000 kbps)
        for (i in 0 until 90) {
            val t = start + i * 33_333_333L
            val (fps, kbps) = meter.record(12_500L, t)
            lastFps = fps
            lastKbps = kbps
            if (i > 20) {
                assertTrue("FPS dropped to 0 at frame $i", fps > 20.0)
                assertTrue("Bitrate dropped to 0 at frame $i", kbps > 2000.0)
            }
        }
        assertTrue(lastFps in 25.0..35.0)
        assertTrue(lastKbps in 2500.0..3500.0)

        // When frames genuinely stop arriving beyond staleAfterNs (2s), snapshot reports 0.0
        val (staleFps, staleKbps) = meter.snapshot(start + 6_000_000_000L)
        assertEquals(0.0, staleFps, 0.001)
        assertEquals(0.0, staleKbps, 0.001)
    }
}
