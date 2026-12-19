package com.nexus.android.ui.components

import kotlin.math.PI
import kotlin.math.atan2
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.sin

/**
 * Pure-Kotlin geometry, spring physics, and timeline math for the
 * Nexus Signature Startup Animation (480x320 logical viewport).
 */
internal object SignatureStartupTimeline {

    const val VIEWPORT_WIDTH = 480f
    const val VIEWPORT_HEIGHT = 320f
    const val DEVICE_PAIR_WIDTH = 390f
    const val DEVICE_PAIR_OFFSET_X = 17f
    const val DEFAULT_DURATION_MS = 4000L
    const val HOLD_AFTER_FINISH_MS = 340f
    const val FADE_OUT_MS = 260f
    const val REDUCED_MOTION_HOLD_MS = 380f
    const val REDUCED_MOTION_FADE_MS = 180f
    const val MAX_FRAME_DELTA_MS = 50f
    const val STALL_THRESHOLD_MS = 50f
    const val PRELUDE_HOLD_END = 0.08f
    const val PRELUDE_END = 0.14f
    const val CORE_START = 0.10f
    const val COMPACT_PLAYBACK_RATE = 1.25f
    const val MORPH_VERTEX_COUNT = 112

    enum class StartupStage {
        WAITING_FOR_RENDER,
        PRELUDE,
        DEVICE_REVEAL,
        EXCHANGE,
        SETTLE,
        FUSION,
        VAULT,
        FINAL_HOLD,
        FADE_OUT,
        COMPLETED
    }

    data class FrameSnapshot(
        val progress: Float,
        val overlayAlpha: Float,
        val stage: StartupStage,
        val justStarted: Boolean,
        val stageChanged: Boolean,
        val isStall: Boolean,
        val rawDeltaMs: Double,
        val isCompleted: Boolean
    )

    /**
     * Pure, testable frame-clock and lifecycle controller for the startup animation.
     * Separates overlay preparation from clock start, requires a valid first render
     * and splash exit gate, bounds abnormal frame gaps so long stalls never skip stages,
     * and ensures the final logo renders before the hold/fade transition begins.
     * Uses Double timestamps so large monotonic uptime values never lose sub-millisecond precision.
     */
    class StartupFrameClock(
        private val reducedMotion: Boolean = false,
        durationMs: Long = DEFAULT_DURATION_MS,
        playbackRate: Float = 1f,
        private val requireSplashExit: Boolean = true
    ) {
        private val effectiveDurationMs = durationMs.coerceAtLeast(1000L).toDouble()
        private val effectiveRate = playbackRate.coerceAtLeast(0.25f).toDouble()

        var isPrepared: Boolean = false
            private set
        var hasValidFirstRender: Boolean = false
            private set
        var splashExited: Boolean = !requireSplashExit
            private set
        var isStarted: Boolean = false
            private set
        var finalLogoRendered: Boolean = false
            private set
        var isCompleted: Boolean = false
            private set
        var elapsedMs: Double = 0.0
            private set
        var stallCount: Int = 0
            private set
        var maxStallMs: Double = 0.0
            private set
        var stage: StartupStage = StartupStage.WAITING_FOR_RENDER
            private set

        private var lastTimestampMs: Double = 0.0

        val canStartClock: Boolean
            get() = isPrepared && hasValidFirstRender && (!requireSplashExit || splashExited) && !isCompleted

        fun markPrepared() {
            isPrepared = true
        }

        fun markSplashExited() {
            splashExited = true
        }

        fun markValidFirstRender() {
            hasValidFirstRender = true
        }

        fun markFinalLogoRendered() {
            finalLogoRendered = true
        }

        fun advanceFrame(timestampMs: Double): FrameSnapshot {
            if (isCompleted) {
                return FrameSnapshot(1f, 0f, StartupStage.COMPLETED, false, false, false, 0.0, true)
            }
            if (!canStartClock) {
                return FrameSnapshot(
                    progress = if (reducedMotion) 1f else 0f,
                    overlayAlpha = 1f,
                    stage = StartupStage.WAITING_FOR_RENDER,
                    justStarted = false,
                    stageChanged = false,
                    isStall = false,
                    rawDeltaMs = 0.0,
                    isCompleted = false
                )
            }

            var justStarted = false
            var rawDeltaMs = 0.0
            var isStall = false
            if (!isStarted) {
                isStarted = true
                lastTimestampMs = timestampMs
                elapsedMs = 0.0
                justStarted = true
            } else {
                rawDeltaMs = max(0.0, timestampMs - lastTimestampMs)
                lastTimestampMs = timestampMs
                if (rawDeltaMs > STALL_THRESHOLD_MS) {
                    isStall = true
                    stallCount++
                    if (rawDeltaMs > maxStallMs) maxStallMs = rawDeltaMs
                }
                val clampedDeltaMs = min(rawDeltaMs, MAX_FRAME_DELTA_MS.toDouble())
                elapsedMs += clampedDeltaMs * (if (reducedMotion) 1.0 else effectiveRate)
            }

            if (reducedMotion) {
                val holdMs = REDUCED_MOTION_HOLD_MS.toDouble()
                val fadeMs = REDUCED_MOTION_FADE_MS.toDouble()
                val nextStage = when {
                    elapsedMs < holdMs -> StartupStage.FINAL_HOLD
                    elapsedMs < holdMs + fadeMs -> StartupStage.FADE_OUT
                    else -> StartupStage.COMPLETED
                }
                val fade = if (elapsedMs < holdMs) {
                    0f
                } else {
                    clamp(((elapsedMs - holdMs) / fadeMs).toFloat())
                }
                val changed = nextStage != stage
                stage = nextStage
                if (nextStage == StartupStage.COMPLETED) isCompleted = true
                return FrameSnapshot(1f, 1f - fade, nextStage, justStarted, changed, isStall, rawDeltaMs, isCompleted)
            }

            val progress = clamp((elapsedMs / effectiveDurationMs).toFloat())
            // Keep final logo visible before counting down hold/fade.
            if (progress >= 1f && !finalLogoRendered) {
                elapsedMs = effectiveDurationMs
                val changedWait = stage != StartupStage.FINAL_HOLD
                stage = StartupStage.FINAL_HOLD
                return FrameSnapshot(1f, 1f, StartupStage.FINAL_HOLD, justStarted, changedWait, isStall, rawDeltaMs, false)
            }

            val holdAfterMs = HOLD_AFTER_FINISH_MS.toDouble()
            val fadeOutMs = FADE_OUT_MS.toDouble()
            var overlayAlpha = 1f
            val nextStage = when {
                progress < 1f -> classifyStage(progress)
                elapsedMs < effectiveDurationMs + holdAfterMs -> StartupStage.FINAL_HOLD
                elapsedMs < effectiveDurationMs + holdAfterMs + fadeOutMs -> {
                    overlayAlpha = 1f - clamp(((elapsedMs - (effectiveDurationMs + holdAfterMs)) / fadeOutMs).toFloat())
                    StartupStage.FADE_OUT
                }
                else -> {
                    overlayAlpha = 0f
                    isCompleted = true
                    StartupStage.COMPLETED
                }
            }
            val changed = nextStage != stage
            stage = nextStage
            return FrameSnapshot(progress, overlayAlpha, nextStage, justStarted, changed, isStall, rawDeltaMs, isCompleted)
        }

        companion object {
            fun classifyStage(progress: Float): StartupStage {
                if (progress < CORE_START) return StartupStage.PRELUDE
                val coreT = coreProgress(progress)
                return when {
                    coreT < 0.17f -> StartupStage.DEVICE_REVEAL
                    coreT < 0.43f -> StartupStage.EXCHANGE
                    coreT < 0.49f -> StartupStage.SETTLE
                    coreT < 0.68f -> StartupStage.FUSION
                    progress < 1f -> StartupStage.VAULT
                    else -> StartupStage.FINAL_HOLD
                }
            }
        }
    }

    const val BG_HEX = 0xFF141617L
    const val SURFACE_HEX = 0xFF232729L
    const val SECONDARY_HEX = 0xFF303637L
    const val WHITE_HEX = 0xFFF0F1E9L
    const val GREEN_HEX = 0xFFD5DA95L

    data class Vec2(val x: Float, val y: Float)

    data class Keyframe(val t: Float, val p: Vec2, val v: Vec2)

    data class TrajectorySample(val p: Vec2, val v: Vec2)

    val dotTarget = Vec2(349.127f, 94.392f)
    const val DOT_RADIUS = 22.016f

    /** Embedded logo silhouette traced from original supplied mark (262 vertices). */
    val logoPoints: List<Vec2> = listOf(
        Vec2(199.33f, 76.75f), Vec2(201.93f, 76.67f), Vec2(204.54f, 76.69f), Vec2(207.1f, 76.99f),
        Vec2(209.71f, 77.05f), Vec2(212.26f, 77.38f), Vec2(214.8f, 77.74f), Vec2(217.34f, 78.13f),
        Vec2(219.83f, 78.72f), Vec2(222.35f, 79.21f), Vec2(224.82f, 79.92f), Vec2(227.24f, 80.81f),
        Vec2(229.66f, 81.69f), Vec2(232.04f, 82.69f), Vec2(234.42f, 83.71f), Vec2(236.68f, 84.96f),
        Vec2(238.98f, 86.17f), Vec2(241.15f, 87.57f), Vec2(243.29f, 89.03f), Vec2(245.35f, 90.6f),
        Vec2(247.4f, 92.17f), Vec2(249.33f, 93.92f), Vec2(251.19f, 95.77f), Vec2(253.02f, 97.63f),
        Vec2(254.71f, 99.6f), Vec2(256.39f, 101.57f), Vec2(257.95f, 103.64f), Vec2(259.42f, 105.77f),
        Vec2(260.85f, 107.92f), Vec2(262.27f, 110.08f), Vec2(263.59f, 112.31f), Vec2(264.89f, 114.55f),
        Vec2(266.16f, 116.81f), Vec2(267.35f, 119.12f), Vec2(268.53f, 121.44f), Vec2(269.67f, 123.78f),
        Vec2(270.72f, 126.15f), Vec2(271.84f, 128.49f), Vec2(272.88f, 130.86f), Vec2(273.88f, 133.24f),
        Vec2(274.88f, 135.63f), Vec2(275.89f, 138.01f), Vec2(276.93f, 140.38f), Vec2(277.93f, 142.76f),
        Vec2(278.93f, 145.14f), Vec2(279.93f, 147.53f), Vec2(280.92f, 149.91f), Vec2(281.92f, 152.3f),
        Vec2(282.94f, 154.67f), Vec2(283.83f, 157.1f), Vec2(284.86f, 159.47f), Vec2(285.97f, 161.82f),
        Vec2(287.0f, 164.18f), Vec2(288.09f, 166.52f), Vec2(289.18f, 168.85f), Vec2(290.46f, 171.1f),
        Vec2(291.66f, 173.41f), Vec2(293.07f, 175.58f), Vec2(294.51f, 177.72f), Vec2(296.02f, 179.82f),
        Vec2(297.67f, 181.82f), Vec2(299.52f, 183.66f), Vec2(301.53f, 185.29f), Vec2(303.78f, 186.56f),
        Vec2(306.09f, 187.67f), Vec2(308.58f, 188.27f), Vec2(311.12f, 188.56f), Vec2(313.66f, 188.23f),
        Vec2(316.12f, 187.54f), Vec2(318.47f, 186.48f), Vec2(320.59f, 185.01f), Vec2(322.45f, 183.18f),
        Vec2(324.08f, 181.17f), Vec2(325.45f, 178.97f), Vec2(326.6f, 176.64f), Vec2(327.6f, 174.26f),
        Vec2(328.39f, 171.81f), Vec2(329.11f, 169.34f), Vec2(329.78f, 166.86f), Vec2(330.18f, 164.33f),
        Vec2(330.55f, 161.78f), Vec2(330.9f, 159.24f), Vec2(331.23f, 156.69f), Vec2(331.32f, 154.09f),
        Vec2(331.59f, 151.53f), Vec2(331.62f, 148.92f), Vec2(331.62f, 146.3f), Vec2(331.62f, 143.68f),
        Vec2(331.62f, 141.06f), Vec2(331.59f, 138.45f), Vec2(331.3f, 135.89f), Vec2(331.5f, 133.48f),
        Vec2(333.66f, 132.9f), Vec2(336.19f, 133.18f), Vec2(338.73f, 133.55f), Vec2(341.25f, 134.04f),
        Vec2(343.74f, 134.65f), Vec2(346.2f, 135.43f), Vec2(348.58f, 136.43f), Vec2(350.95f, 137.47f),
        Vec2(353.27f, 138.63f), Vec2(355.43f, 140.05f), Vec2(357.5f, 141.61f), Vec2(359.49f, 143.27f),
        Vec2(361.34f, 145.11f), Vec2(362.98f, 147.12f), Vec2(364.41f, 149.27f), Vec2(365.64f, 151.56f),
        Vec2(366.79f, 153.89f), Vec2(367.61f, 156.32f), Vec2(368.31f, 158.79f), Vec2(368.74f, 161.33f),
        Vec2(369.06f, 163.87f), Vec2(369.39f, 166.42f), Vec2(369.42f, 169.04f), Vec2(369.36f, 171.65f),
        Vec2(369.06f, 174.2f), Vec2(368.69f, 176.74f), Vec2(368.27f, 179.28f), Vec2(367.62f, 181.75f),
        Vec2(366.96f, 184.23f), Vec2(366.38f, 186.73f), Vec2(365.53f, 189.16f), Vec2(364.67f, 191.6f),
        Vec2(363.67f, 193.98f), Vec2(362.63f, 196.34f), Vec2(361.41f, 198.63f), Vec2(360.19f, 200.92f),
        Vec2(358.91f, 203.17f), Vec2(357.47f, 205.32f), Vec2(355.9f, 207.39f), Vec2(354.31f, 209.43f),
        Vec2(352.59f, 211.37f), Vec2(350.75f, 213.23f), Vec2(348.9f, 215.08f), Vec2(347.01f, 216.89f),
        Vec2(344.97f, 218.47f), Vec2(342.82f, 219.92f), Vec2(340.66f, 221.35f), Vec2(338.42f, 222.65f),
        Vec2(336.11f, 223.84f), Vec2(333.77f, 224.97f), Vec2(331.39f, 225.99f), Vec2(328.96f, 226.85f),
        Vec2(326.52f, 227.68f), Vec2(324.02f, 228.27f), Vec2(321.54f, 228.88f), Vec2(319.0f, 229.3f),
        Vec2(316.46f, 229.65f), Vec2(313.89f, 229.88f), Vec2(311.3f, 230.01f), Vec2(308.68f, 230.02f),
        Vec2(306.07f, 230.0f), Vec2(303.49f, 229.81f), Vec2(300.9f, 229.63f), Vec2(298.37f, 229.22f),
        Vec2(295.88f, 228.6f), Vec2(293.39f, 227.99f), Vec2(290.92f, 227.29f), Vec2(288.5f, 226.39f),
        Vec2(286.12f, 225.41f), Vec2(283.78f, 224.27f), Vec2(281.45f, 223.11f), Vec2(279.23f, 221.78f),
        Vec2(277.1f, 220.32f), Vec2(275.01f, 218.8f), Vec2(273.04f, 217.1f), Vec2(271.1f, 215.38f),
        Vec2(269.24f, 213.54f), Vec2(267.41f, 211.67f), Vec2(265.74f, 209.69f), Vec2(264.09f, 207.69f),
        Vec2(262.47f, 205.67f), Vec2(260.98f, 203.56f), Vec2(259.43f, 201.48f), Vec2(258.1f, 199.26f),
        Vec2(256.69f, 197.09f), Vec2(255.37f, 194.86f), Vec2(254.19f, 192.55f), Vec2(252.9f, 190.3f),
        Vec2(251.73f, 187.98f), Vec2(250.58f, 185.64f), Vec2(249.43f, 183.31f), Vec2(248.41f, 180.93f),
        Vec2(247.35f, 178.57f), Vec2(246.31f, 176.2f), Vec2(245.36f, 173.8f), Vec2(244.37f, 171.41f),
        Vec2(243.37f, 169.03f), Vec2(242.38f, 166.64f), Vec2(241.49f, 164.22f), Vec2(240.55f, 161.82f),
        Vec2(239.61f, 159.41f), Vec2(238.71f, 157.0f), Vec2(237.73f, 154.61f), Vec2(236.74f, 152.22f),
        Vec2(235.75f, 149.83f), Vec2(234.79f, 147.44f), Vec2(233.84f, 145.04f), Vec2(232.68f, 142.71f),
        Vec2(231.54f, 140.37f), Vec2(230.39f, 138.04f), Vec2(229.2f, 135.72f), Vec2(227.91f, 133.48f),
        Vec2(226.55f, 131.27f), Vec2(225.11f, 129.13f), Vec2(223.49f, 127.1f), Vec2(221.83f, 125.12f),
        Vec2(219.98f, 123.27f), Vec2(218.01f, 121.59f), Vec2(215.95f, 120.02f), Vec2(213.7f, 118.73f),
        Vec2(211.34f, 117.68f), Vec2(208.9f, 116.86f), Vec2(206.4f, 116.3f), Vec2(203.83f, 116.09f),
        Vec2(201.25f, 115.95f), Vec2(198.71f, 116.26f), Vec2(196.17f, 116.64f), Vec2(193.67f, 117.23f),
        Vec2(191.23f, 118.03f), Vec2(188.82f, 118.94f), Vec2(186.56f, 120.21f), Vec2(184.33f, 121.52f),
        Vec2(182.2f, 122.99f), Vec2(180.19f, 124.62f), Vec2(178.33f, 126.45f), Vec2(176.49f, 128.32f),
        Vec2(174.84f, 130.31f), Vec2(173.27f, 132.37f), Vec2(171.83f, 134.53f), Vec2(170.53f, 136.76f),
        Vec2(169.25f, 139.01f), Vec2(168.08f, 141.34f), Vec2(166.91f, 143.66f), Vec2(165.91f, 146.04f),
        Vec2(164.95f, 148.44f), Vec2(164.03f, 150.85f), Vec2(163.17f, 153.28f), Vec2(162.41f, 155.73f),
        Vec2(161.62f, 158.19f), Vec2(160.77f, 160.62f), Vec2(160.07f, 163.09f), Vec2(159.49f, 165.6f),
        Vec2(158.82f, 168.07f), Vec2(158.17f, 170.55f), Vec2(157.69f, 173.08f), Vec2(157.05f, 175.56f),
        Vec2(156.62f, 178.09f), Vec2(156.02f, 180.58f), Vec2(155.59f, 183.11f), Vec2(155.19f, 185.65f),
        Vec2(154.73f, 188.17f), Vec2(154.21f, 190.68f), Vec2(153.85f, 193.22f), Vec2(153.61f, 195.79f),
        Vec2(153.37f, 198.37f), Vec2(153.06f, 200.92f), Vec2(152.7f, 203.46f), Vec2(152.35f, 206.0f),
        Vec2(152.09f, 208.56f), Vec2(151.96f, 211.16f), Vec2(151.65f, 213.72f), Vec2(151.59f, 216.32f),
        Vec2(151.29f, 218.88f), Vec2(151.26f, 221.49f), Vec2(151.23f, 224.1f), Vec2(150.93f, 226.66f),
        Vec2(150.9f, 229.27f), Vec2(150.9f, 231.89f), Vec2(150.87f, 234.49f), Vec2(150.34f, 236.76f),
        Vec2(148.04f, 236.86f), Vec2(145.48f, 236.65f), Vec2(142.94f, 236.28f), Vec2(140.42f, 235.76f),
        Vec2(137.95f, 235.09f), Vec2(135.49f, 234.36f), Vec2(133.11f, 233.35f), Vec2(130.73f, 232.33f),
        Vec2(128.43f, 231.13f), Vec2(126.18f, 229.85f), Vec2(124.13f, 228.27f), Vec2(122.13f, 226.63f),
        Vec2(120.15f, 224.95f), Vec2(118.45f, 223.01f), Vec2(116.83f, 220.98f), Vec2(115.3f, 218.9f),
        Vec2(113.99f, 216.66f), Vec2(112.82f, 214.34f), Vec2(111.81f, 211.96f), Vec2(110.93f, 209.54f),
        Vec2(110.24f, 207.07f), Vec2(109.73f, 204.55f), Vec2(109.24f, 202.04f), Vec2(109.15f, 199.44f),
        Vec2(109.12f, 196.83f), Vec2(109.02f, 194.32f), Vec2(109.13f, 191.73f), Vec2(109.18f, 189.12f),
        Vec2(109.5f, 186.57f), Vec2(109.86f, 184.03f), Vec2(110.22f, 181.49f), Vec2(110.58f, 178.94f),
        Vec2(110.94f, 176.4f), Vec2(111.36f, 173.86f), Vec2(111.96f, 171.38f), Vec2(112.43f, 168.85f),
        Vec2(113.04f, 166.37f), Vec2(113.6f, 163.86f), Vec2(114.21f, 161.36f), Vec2(114.91f, 158.89f),
        Vec2(115.62f, 156.42f), Vec2(116.33f, 153.96f), Vec2(117.11f, 151.5f), Vec2(117.94f, 149.06f),
        Vec2(118.81f, 146.63f), Vec2(119.66f, 144.19f), Vec2(120.65f, 141.81f), Vec2(121.54f, 139.39f),
        Vec2(122.67f, 137.05f), Vec2(123.69f, 134.67f), Vec2(124.7f, 132.29f), Vec2(125.86f, 129.97f),
        Vec2(127.04f, 127.64f), Vec2(128.21f, 125.32f), Vec2(129.48f, 123.06f), Vec2(130.7f, 120.77f),
        Vec2(132.1f, 118.59f), Vec2(133.41f, 116.36f), Vec2(134.83f, 114.2f), Vec2(136.28f, 112.05f),
        Vec2(137.84f, 109.98f), Vec2(139.34f, 107.88f), Vec2(140.98f, 105.88f), Vec2(142.67f, 103.91f),
        Vec2(144.46f, 102.01f), Vec2(146.31f, 100.15f), Vec2(148.16f, 98.3f), Vec2(150.02f, 96.47f),
        Vec2(152.01f, 94.81f), Vec2(154.02f, 93.17f), Vec2(156.05f, 91.56f), Vec2(158.17f, 90.09f),
        Vec2(160.32f, 88.65f), Vec2(162.51f, 87.26f), Vec2(164.78f, 86.01f), Vec2(167.07f, 84.8f),
        Vec2(169.45f, 83.77f), Vec2(171.78f, 82.63f), Vec2(174.19f, 81.7f), Vec2(176.64f, 80.9f),
        Vec2(179.07f, 80.05f), Vec2(181.54f, 79.35f), Vec2(184.05f, 78.81f), Vec2(186.56f, 78.28f),
        Vec2(189.07f, 77.78f), Vec2(191.61f, 77.4f), Vec2(194.18f, 77.16f), Vec2(196.77f, 77.01f)
    )

    val parts: List<List<Vec2>> = listOf(
        resample(cut(logoPoints, 240f, left = true), MORPH_VERTEX_COUNT),
        resample(cut(logoPoints, 240f, left = false), MORPH_VERTEX_COUNT)
    )

    private val sources: List<List<Vec2>> = listOf(
        resample(roundedPoly(43f + DEVICE_PAIR_OFFSET_X, 94f, 226f, 142f, 11f), MORPH_VERTEX_COUNT),
        resample(roundedPoly(335f + DEVICE_PAIR_OFFSET_X, 77f, 83f, 170f, 13f), MORPH_VERTEX_COUNT)
    )

    val alignedSources: List<List<Vec2>> = sources.mapIndexed { i, s -> align(s, parts[i]) }

    private val vaultKeys: List<Keyframe> = listOf(
        Keyframe(0.49f, Vec2(196.5f, 165f), Vec2(0f, 0f)),
        Keyframe(0.565f, Vec2(140f, 218f), Vec2(-780f, 0f)),
        Keyframe(0.653f, Vec2(96f, 190f), Vec2(0f, -1050f)),
        Keyframe(0.747f, Vec2(199f, 54f), Vec2(1320f, 0f)),
        Keyframe(0.825f, Vec2(308f, 167f), Vec2(610f, 0f)),
        Keyframe(0.908f, Vec2(362f, 68f), Vec2(-35f, 0f)),
        Keyframe(0.975f, dotTarget, Vec2(0f, 0f)),
        Keyframe(1f, dotTarget, Vec2(0f, 0f))
    )

    fun clamp(x: Float): Float = max(0f, min(1f, x))

    fun mix(a: Float, b: Float, t: Float): Float = a + (b - a) * t

    fun smooth(t: Float): Float {
        val q = clamp(t)
        return q * q * (3f - 2f * q)
    }

    fun smoother(x: Float): Float {
        val q = clamp(x)
        return q * q * q * (q * (q * 6f - 15f) + 10f)
    }

    fun soft(t: Float, a: Float, b: Float): Float = smoother((t - a) / (b - a))

    /** Opacity of the opening logo prelude (holds, then softens into device reveal). */
    fun preludeAlpha(progress: Float): Float {
        if (progress <= PRELUDE_HOLD_END) return 1f
        if (progress >= PRELUDE_END) return 0f
        return 1f - soft(progress, PRELUDE_HOLD_END, PRELUDE_END)
    }

    /** Subtle settle scale for the opening logo prelude as it hands off to the devices. */
    fun preludeScale(progress: Float): Float {
        if (progress <= PRELUDE_HOLD_END) return 1f
        if (progress >= PRELUDE_END) return 0.94f
        return mix(1f, 0.94f, soft(progress, PRELUDE_HOLD_END, PRELUDE_END))
    }

    /** Maps master progress [CORE_START..1] onto the core device-swap and fusion timeline [0..1]. */
    fun coreProgress(progress: Float): Float = clamp((progress - CORE_START) / (1f - CORE_START))

    /**
     * Uniform responsive scale for Android viewports.
     * Portrait targets ~72% of usable width (68-76% range) capped at 350dp for the device pair.
     * Landscape fits comfortably inside usable height and stays capped at 350dp.
     */
    fun computeAndroidScale(widthPx: Float, heightPx: Float, density: Float): Float {
        if (widthPx <= 0f || heightPx <= 0f || density <= 0f) return 1f
        val isPortrait = widthPx <= heightPx
        val capPairWidthPx = 350f * density
        val widthFraction = if (isPortrait) 0.72f else 0.48f
        val heightFraction = if (isPortrait) 0.56f else 0.62f
        val targetPairWidthPx = min(widthPx * widthFraction, capPairWidthPx)
        val scaleW = targetPairWidthPx / DEVICE_PAIR_WIDTH
        val scaleH = (heightPx * heightFraction) / VIEWPORT_HEIGHT
        return max(0.1f, min(scaleW, scaleH))
    }

    fun gauss(x: Float, c: Float, w: Float): Float {
        val d = (x - c) / w
        return exp(-d * d)
    }

    /** Damped spring oscillation centered at 0, tapering to 0 at x=1. */
    fun spring(x: Float, d: Float = 4.5f, f: Float = 13f): Float {
        val q = clamp(x)
        return sin(q * f) * exp(-d * q) * (1f - q)
    }

    /** Elastic overshoot ease-out curve (0 -> ~1.11 -> 0.99 -> 1) for bouncy device arrivals. */
    fun springOut(t: Float, a: Float, b: Float, d: Float = 5.5f, f: Float = 9.5f): Float {
        val u = clamp((t - a) / (b - a))
        return 1f - exp(-d * u) * cos(u * f) * (1f - u)
    }

    fun bez(a: Vec2, b: Vec2, c: Vec2, d: Vec2, t: Float): Vec2 {
        val u = 1f - t
        val u2 = u * u
        val t2 = t * t
        val b0 = u2 * u
        val b1 = 3f * u2 * t
        val b2 = 3f * u * t2
        val b3 = t2 * t
        return Vec2(
            b0 * a.x + b1 * b.x + b2 * c.x + b3 * d.x,
            b0 * a.y + b1 * b.y + b2 * c.y + b3 * d.y
        )
    }

    fun notifyPath(u: Float): Vec2 {
        return if (u < 0.56f) {
            bez(Vec2(344f, 94f), Vec2(306f, 94f), Vec2(273f, 187f), Vec2(273f, 202f), u / 0.56f)
        } else {
            bez(Vec2(273f, 202f), Vec2(273f, 213.8f), Vec2(215f, 203f), Vec2(169f, 202f), (u - 0.56f) / 0.44f)
        }
    }

    /**
     * Extra flexible, bouncy ("lachila") logo deformation during the Spring-loaded Vault phase.
     * Left arch lifts subtly as the dot crests it, right valley dips deeply, and the curve
     * rebounds with a lively damped spring before settling identically at t = 1.0.
     */
    fun vaultFlex(t: Float, p: Vec2): Vec2 {
        val archLift = -6.5f * sin(PI.toFloat() * soft(t, 0.68f, 0.77f)) * gauss(p.x, 199f, 55f)
        val dip = 23.0f * sin(PI.toFloat() * soft(t, 0.758f, 0.858f))
        val kick = 24.5f * spring((t - 0.822f) / 0.178f, d = 4.0f, f = 12.0f)
        val tilt = 0.036f * sin(PI.toFloat() * soft(t, 0.65f, 0.78f)) -
            0.058f * sin(PI.toFloat() * soft(t, 0.80f, 0.93f)) +
            0.022f * sin(PI.toFloat() * soft(t, 0.905f, 0.99f))
        val x = p.x - 240f
        val y = p.y - 160f
        val c = cos(tilt)
        val s = sin(tilt)
        return Vec2(
            240f + x * c - y * s,
            160f + x * s + y * c + archLift + (dip - kick) * gauss(p.x, 311f, 56f)
        )
    }

    fun vaultPath(t: Float): TrajectorySample {
        if (t <= vaultKeys[0].t) {
            return TrajectorySample(vaultKeys[0].p, Vec2(0f, 0f))
        }
        for (i in 0 until vaultKeys.size - 1) {
            val a = vaultKeys[i]
            val b = vaultKeys[i + 1]
            if (t > b.t) continue
            val dt = b.t - a.t
            val u = clamp((t - a.t) / dt)
            val u2 = u * u
            val u3 = u2 * u
            val h00 = 2f * u3 - 3f * u2 + 1f
            val h10 = u3 - 2f * u2 + u
            val h01 = -2f * u3 + 3f * u2
            val h11 = u3 - u2
            val d00 = 6f * u2 - 6f * u
            val d10 = 3f * u2 - 4f * u + 1f
            val d01 = -6f * u2 + 6f * u
            val d11 = 3f * u2 - 2f * u
            val px = h00 * a.p.x + h10 * dt * a.v.x + h01 * b.p.x + h11 * dt * b.v.x
            val py = h00 * a.p.y + h10 * dt * a.v.y + h01 * b.p.y + h11 * dt * b.v.y
            val vx = (d00 * a.p.x + d10 * dt * a.v.x + d01 * b.p.x + d11 * dt * b.v.x) / dt
            val vy = (d00 * a.p.y + d10 * dt * a.v.y + d01 * b.p.y + d11 * dt * b.v.y) / dt
            return TrajectorySample(Vec2(px, py), Vec2(vx, vy))
        }
        return TrajectorySample(dotTarget, Vec2(0f, 0f))
    }

    /** Subtle damped landing bounce on the dot right as it settles into its final spot. */
    fun dotLandingOffsetY(t: Float): Float {
        if (t < 0.925f || t >= 1f) return 0f
        return -5.5f * spring((t - 0.925f) / 0.075f, d = 4.2f, f = 10.5f)
    }

    fun dotDeform(t: Float, v: Vec2): Pair<Float, Float> {
        val compress = 0.30f * sin(PI.toFloat() * soft(t, 0.782f, 0.844f))
        val extend = 0.34f * sin(PI.toFloat() * soft(t, 0.825f, 0.912f))
        val landSquash = 0.16f * sin(PI.toFloat() * soft(t, 0.945f, 0.992f))
        val deform = 1f + extend - compress - landSquash
        val normal = atan2(v.y, v.x) - (PI.toFloat() / 2f)
        val turn = if (extend > 0.005f) normal * soft(extend, 0f, 0.15f) else 0f
        return deform to turn
    }

    fun cut(poly: List<Vec2>, x: Float, left: Boolean): List<Vec2> {
        val result = ArrayList<Vec2>(poly.size)
        for (i in poly.indices) {
            val a = poly[i]
            val b = poly[(i + 1) % poly.size]
            val ia = if (left) a.x <= x else a.x >= x
            val ib = if (left) b.x <= x else b.x >= x
            if (ia) result.add(a)
            if (ia != ib) {
                val t = (x - a.x) / (b.x - a.x)
                result.add(Vec2(x, mix(a.y, b.y, t)))
            }
        }
        return result
    }

    fun resample(poly: List<Vec2>, n: Int): List<Vec2> {
        val len = FloatArray(poly.size + 1)
        for (i in poly.indices) {
            val a = poly[i]
            val b = poly[(i + 1) % poly.size]
            len[i + 1] = len[i] + hypot(a.x - b.x, a.y - b.y)
        }
        val total = len.last()
        val result = ArrayList<Vec2>(n)
        var j = 0
        for (i in 0 until n) {
            val d = total * i / n
            while (j < poly.size - 1 && len[j + 1] < d) j++
            val seg = len[j + 1] - len[j]
            val f = if (seg == 0f) 0f else (d - len[j]) / seg
            val a = poly[j]
            val b = poly[(j + 1) % poly.size]
            result.add(Vec2(mix(a.x, b.x, f), mix(a.y, b.y, f)))
        }
        return result
    }

    fun roundedPoly(x: Float, y: Float, w: Float, h: Float, rad: Float): List<Vec2> {
        val p = ArrayList<Vec2>(52)
        for (i in 0 until 4) {
            val cx = x + if (i == 0 || i == 1) w - rad else rad
            val cy = y + if (i == 1 || i == 2) h - rad else rad
            for (j in 0..12) {
                val a = -PI.toFloat() / 2f + i * PI.toFloat() / 2f + j / 12f * PI.toFloat() / 2f
                p.add(Vec2(cx + rad * cos(a), cy + rad * sin(a)))
            }
        }
        return p
    }

    private fun center(p: List<Vec2>): Vec2 {
        var sx = 0f
        var sy = 0f
        val inv = 1f / p.size
        for (pt in p) {
            sx += pt.x * inv
            sy += pt.y * inv
        }
        return Vec2(sx, sy)
    }

    private fun align(s: List<Vec2>, d: List<Vec2>): List<Vec2> {
        val a = center(s)
        val b = center(d)
        var best = Float.POSITIVE_INFINITY
        var res = s
        val n = s.size
        for (rev in 0..1) {
            for (shift in 0 until n) {
                var cost = 0f
                for (i in 0 until n) {
                    val j = if (rev == 1) (shift - i + n) % n else (shift + i) % n
                    val dx = (s[j].x - a.x) - (d[i].x - b.x)
                    val dy = (s[j].y - a.y) - (d[i].y - b.y)
                    cost += dx * dx + dy * dy
                }
                if (cost < best) {
                    best = cost
                    res = List(n) { i ->
                        val j = if (rev == 1) (shift - i + n) % n else (shift + i) % n
                        s[j]
                    }
                }
            }
        }
        return res
    }
}
