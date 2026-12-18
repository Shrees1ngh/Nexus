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
}
