package com.nexus.android.webcam

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WebcamEngineTests {

    private fun sampleCamera(resolutions: List<VideoResolution>) = CameraCapabilityInfo(
        cameraId = "0",
        facing = CameraFacing.BACK,
        supportedResolutions = resolutions,
        supportedFpsRanges = listOf(FpsRangeInfo(15, 30), FpsRangeInfo(30, 30)),
        sensorOrientationDeg = 90,
        hasFlash = true,
        hasAutofocus = true,
        maxDigitalZoom = 4f,
        hardwareLevel = "FULL"
    )

    private fun sampleEncoder(
        maxWidth: Int = 1920,
        maxHeight: Int = 1080,
        maxFps: Int = 30,
        supportsSurface: Boolean = true,
        isHardware: Boolean = true
    ) = EncoderCapabilityInfo(
        codecName = "c2.qti.avc.encoder",
        isHardwareAccelerated = isHardware,
        supportsSurfaceInput = supportsSurface,
        maxWidth = maxWidth,
        maxHeight = maxHeight,
        maxFps = maxFps
    )

    @Test
    fun configSelectorPicksExactSupportedPreset() {
        val cam = sampleCamera(listOf(VideoResolution(640, 480), VideoResolution(1280, 720), VideoResolution(1920, 1080)))
        val enc = sampleEncoder()

        val selected = WebcamConfigSelector.selectBestConfig(WebcamPreset.BALANCED, cam, enc)
        assertNotNull(selected)
        assertEquals(1280, selected!!.width)
        assertEquals(720, selected.height)
        assertEquals(30, selected.fps)
        assertEquals(WebcamPreset.BALANCED.bitrateBps, selected.bitrateBps)
        assertTrue(selected.isHardwareAccelerated)
    }

    @Test
    fun configSelectorFallsBackHonestlyWhenPresetUnsupported() {
        val cam = sampleCamera(listOf(VideoResolution(640, 480), VideoResolution(1280, 720)))
        val enc = sampleEncoder(maxWidth = 1280, maxHeight = 720)

        val selected = WebcamConfigSelector.selectBestConfig(WebcamPreset.HIGH_QUALITY, cam, enc)
        assertNotNull(selected)
        assertEquals(1280, selected!!.width)
        assertEquals(720, selected.height)
        assertTrue(selected.bitrateBps < WebcamPreset.HIGH_QUALITY.bitrateBps)
    }

    @Test
    fun configSelectorRejectsEncoderWithoutSurfaceInput() {
        val cam = sampleCamera(listOf(VideoResolution(1280, 720)))
        val enc = sampleEncoder(supportsSurface = false)
        assertNull(WebcamConfigSelector.selectBestConfig(WebcamPreset.BALANCED, cam, enc))
    }

    @Test
    fun stateMachinePreventsDuplicateStartAndRejectsStaleGeneration() {
        val sm = WebcamStateMachine()
        val g1 = sm.beginStart()
        assertNotNull(g1)
        assertNull(sm.beginStart()) // Duplicate start blocked
        assertTrue(sm.markCapturing(g1!!))
        assertFalse(sm.isCurrentGeneration(g1 - 1))

        val g2 = sm.beginReconfigure()
        assertNotNull(g2)
        assertFalse(sm.markCapturing(g1)) // Stale callback rejected
        assertTrue(sm.markCapturing(g2!!))

        val stopGen = sm.beginStop()
        assertFalse(sm.markError(g2)) // Stale error after stop rejected
        assertTrue(sm.markIdle(stopGen))
        assertEquals(WebcamCaptureState.IDLE, sm.currentState)
    }

    @Test
    fun dispatcherResyncsOnKeyframeAndResendsCodecConfigAfterDrop() {
        var syncRequests = 0
        val delivered = mutableListOf<EncodedVideoAccessUnit>()
        var rejectNext = false

        val dispatcher = BoundedEncodedFrameDispatcher(capacity = 8) {
            syncRequests += 1
        }
        dispatcher.consumer = EncodedFrameConsumer { frame ->
            if (rejectNext) {
                false
            } else {
                delivered += frame
                true
            }
        }

        val spsPps = EncodedVideoAccessUnit("s1", 1, 1, byteArrayOf(0, 0, 0, 1, 0x67), 0, false, true, 1, 1280, 720, 90)
        val key1 = EncodedVideoAccessUnit("s1", 1, 2, byteArrayOf(0, 0, 0, 1, 0x65), 1000, true, false, 1, 1280, 720, 90)
        val pDrop = EncodedVideoAccessUnit("s1", 1, 3, byteArrayOf(0, 0, 0, 1, 0x41), 34000, false, false, 1, 1280, 720, 90)
        val pSkipped = EncodedVideoAccessUnit("s1", 1, 4, byteArrayOf(0, 0, 0, 1, 0x41), 67000, false, false, 1, 1280, 720, 90)
        val key2 = EncodedVideoAccessUnit("s1", 1, 5, byteArrayOf(0, 0, 0, 1, 0x65), 100000, true, false, 1, 1280, 720, 90)

        assertTrue(dispatcher.offer(spsPps))
        assertTrue(dispatcher.offer(key1))

        // Simulate backpressure drop on P-frame
        rejectNext = true
        assertFalse(dispatcher.offer(pDrop))
        assertEquals(1, syncRequests)

        // Dependent P-frame must be dropped while waiting for resync
        rejectNext = false
        assertFalse(dispatcher.offer(pSkipped))
        assertTrue(dispatcher.snapshotTelemetry(30.0, 3000.0).resyncRequired)

        // Next keyframe resends cached SPS/PPS and resumes cleanly
        assertTrue(dispatcher.offer(key2))
        assertFalse(dispatcher.snapshotTelemetry(30.0, 3000.0).resyncRequired)
        assertTrue(delivered.takeLast(2)[0].isCodecConfig)
        assertTrue(delivered.takeLast(2)[1].isKeyFrame)
        assertEquals(2L, dispatcher.snapshotTelemetry(30.0, 3000.0).droppedFrameCount)
    }
}
