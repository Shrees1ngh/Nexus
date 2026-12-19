package com.nexus.android

import com.nexus.android.ui.components.SignatureStartupTimeline
import com.nexus.android.ui.components.SignatureStartupTimeline.Vec2
import org.junit.Test
import kotlin.math.abs
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class SignatureStartupTimelineTests {

    @Test
    fun logoAndMorphPolygonsHaveExpectedCountsAndFiniteCoordinates() {
        assertEquals(360, SignatureStartupTimeline.logoPoints.size)
        assertEquals(2, SignatureStartupTimeline.parts.size)
        assertEquals(2, SignatureStartupTimeline.alignedSources.size)
        assertEquals(SignatureStartupTimeline.MORPH_VERTEX_COUNT, SignatureStartupTimeline.parts[0].size)
        assertEquals(SignatureStartupTimeline.MORPH_VERTEX_COUNT, SignatureStartupTimeline.parts[1].size)
        assertEquals(SignatureStartupTimeline.MORPH_VERTEX_COUNT, SignatureStartupTimeline.alignedSources[0].size)
        assertEquals(SignatureStartupTimeline.MORPH_VERTEX_COUNT, SignatureStartupTimeline.alignedSources[1].size)

        SignatureStartupTimeline.logoPoints.forEach { pt ->
            assertTrue(pt.x.isFinite() && pt.y.isFinite(), "Logo point must be finite")
            assertTrue(pt.x in 0f..SignatureStartupTimeline.VIEWPORT_WIDTH)
            assertTrue(pt.y in 0f..SignatureStartupTimeline.VIEWPORT_HEIGHT)
        }
    }

    @Test
    fun vaultPathStartsAtFileDestinationAndSettlesExactlyAtDotTarget() {
        val start = SignatureStartupTimeline.vaultPath(0.49f).p
        assertEquals(196.5f, start.x, 0.01f)
        assertEquals(165f, start.y, 0.01f)

        val end = SignatureStartupTimeline.vaultPath(1f).p
        assertEquals(SignatureStartupTimeline.dotTarget.x, end.x, 0.001f)
        assertEquals(SignatureStartupTimeline.dotTarget.y, end.y, 0.001f)
        assertEquals(0f, SignatureStartupTimeline.dotLandingOffsetY(1f), 0.0001f)
    }

    @Test
    fun vaultFlexReturnsToExactIdentityAtTimelineEnd() {
        val sample = Vec2(311f, 160f)
        val flexedAtPeak = SignatureStartupTimeline.vaultFlex(0.81f, sample)
        assertTrue(abs(flexedAtPeak.y - sample.y) > 5f, "Curve should flex noticeably during vault dip")

        val flexedAtEnd = SignatureStartupTimeline.vaultFlex(1f, sample)
        assertEquals(sample.x, flexedAtEnd.x, 0.001f)
        assertEquals(sample.y, flexedAtEnd.y, 0.001f)
    }

    @Test
    fun springOutOvershootsSlightlyThenSettlesAtOne() {
        val mid = SignatureStartupTimeline.springOut(0.19f, 0f, 0.58f)
        assertTrue(mid > 1f, "Device entry springOut should overshoot 1.0 for bouncy feel (got $mid)")
        val settled = SignatureStartupTimeline.springOut(0.58f, 0f, 0.58f)
        assertEquals(1f, settled, 0.001f)
    }

    @Test
    fun notificationPathReachesLaptopBottomRightCorner() {
        val start = SignatureStartupTimeline.notifyPath(0f)
        val end = SignatureStartupTimeline.notifyPath(1f)
        assertEquals(344f, start.x, 0.01f)
        assertEquals(94f, start.y, 0.01f)
        assertEquals(169f, end.x, 0.01f)
        assertEquals(202f, end.y, 0.01f)
    }

    @Test
    fun frameClockWaitsForPrepareSplashExitAndFirstRender() {
        val clock = SignatureStartupTimeline.StartupFrameClock(
            reducedMotion = false,
            durationMs = 4000L,
            requireSplashExit = true
        )
        val w0 = clock.advanceFrame(100.0)
        assertEquals(SignatureStartupTimeline.StartupStage.WAITING_FOR_RENDER, w0.stage)
        assertEquals(false, clock.isStarted)

        clock.markPrepared()
        clock.markValidFirstRender()
        val w1 = clock.advanceFrame(200.0)
        assertEquals(SignatureStartupTimeline.StartupStage.WAITING_FOR_RENDER, w1.stage)
        assertEquals(false, clock.isStarted)

        clock.markSplashExited()
        val started = clock.advanceFrame(300.0)
        assertTrue(started.justStarted)
        assertEquals(0f, started.progress, 0.0001f)
        assertEquals(SignatureStartupTimeline.StartupStage.PRELUDE, started.stage)
    }

    @Test
    fun frameClockPreservesSubMsPrecisionForLargeUptimeTimestamps() {
        val clock = SignatureStartupTimeline.StartupFrameClock(
            reducedMotion = false,
            durationMs = 4000L,
            requireSplashExit = false
        )
        clock.markPrepared()
        clock.markValidFirstRender()
        // Realistic Android uptimeNanos/1e6 (~500M ms) where 32-bit Float would quantize to 64ms steps.
        val base = 500_000_000.0
        clock.advanceFrame(base)
        val next = clock.advanceFrame(base + 16.666)
        assertEquals(false, next.isStall)
        assertEquals(16.666, clock.elapsedMs, 0.01)
    }

    @Test
    fun frameClockClampsAbnormalStallAndVisitsAllStages() {
        val clock = SignatureStartupTimeline.StartupFrameClock(
            reducedMotion = false,
            durationMs = 4000L,
            requireSplashExit = true
        )
        clock.markPrepared()
        clock.markSplashExited()
        clock.markValidFirstRender()

        val seen = mutableSetOf<SignatureStartupTimeline.StartupStage>()
        val start = clock.advanceFrame(0.0)
        seen.add(start.stage)

        // Simulate a 2-second cold-start stall — must clamp to MAX_FRAME_DELTA_MS (50ms).
        val stalled = clock.advanceFrame(2000.0)
        assertTrue(stalled.isStall)
        assertEquals(1, clock.stallCount)
        assertEquals(SignatureStartupTimeline.MAX_FRAME_DELTA_MS.toDouble(), clock.elapsedMs, 0.001)
        seen.add(stalled.stage)

        var ts = 2000.0
        var last = stalled
        for (i in 0 until 320) {
            ts += 16.0
            last = clock.advanceFrame(ts)
            seen.add(last.stage)
            if (last.progress >= 1f && !clock.finalLogoRendered) {
                assertEquals(1f, last.overlayAlpha, 0.0001f)
                assertEquals(false, last.isCompleted)
                clock.markFinalLogoRendered()
            }
            if (last.isCompleted) break
        }
        assertTrue(last.isCompleted)
        assertEquals(0f, last.overlayAlpha, 0.0001f)
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.PRELUDE))
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.DEVICE_REVEAL))
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.EXCHANGE))
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.SETTLE))
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.FUSION))
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.VAULT))
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.FINAL_HOLD))
        assertTrue(seen.contains(SignatureStartupTimeline.StartupStage.FADE_OUT))
    }

    @Test
    fun androidResponsiveScaleRespectsPortraitRangeAnd350dpCap() {
        val density = 2.75f
        val phoneWidthPx = 393f * density
        val phoneHeightPx = 851f * density
        val phonePairDp = (SignatureStartupTimeline.computeAndroidScale(phoneWidthPx, phoneHeightPx, density) *
            SignatureStartupTimeline.DEVICE_PAIR_WIDTH) / density
        assertTrue(phonePairDp in 265f..350.5f, "Phone device pair dp out of range: $phonePairDp")

        val tabletWidthPx = 800f * density
        val tabletHeightPx = 1280f * density
        val tabletPairDp = (SignatureStartupTimeline.computeAndroidScale(tabletWidthPx, tabletHeightPx, density) *
            SignatureStartupTimeline.DEVICE_PAIR_WIDTH) / density
        assertEquals(350f, tabletPairDp, 0.5f)
    }
}
