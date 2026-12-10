package com.nexus.android.ui.components

import android.content.Context
import android.os.PowerManager
import android.provider.Settings
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.withTransform
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import kotlin.math.abs
import kotlin.math.ceil
import kotlin.math.sqrt
import kotlin.random.Random

private data class DoodleMotifInstance(
    val motifIndex: Int,
    val xDp: Float,
    val yDp: Float,
    val sizeDp: Float,
    val rotationDeg: Float,
    val strokeDp: Float
)

/**
 * Cached vector geometry and deterministic tile layout matching Nexus Windows (DoodleBackgroundCanvas.cs).
 */
private object NexusDoodleCatalog {
    const val TILE_SIZE_DP = 768f

    val motifPaths: List<Path> by lazy {
        val rawPaths = listOf(
            // Devices (12)
            "M7,2 H17 A2,2 0 0,1 19,4 V20 A2,2 0 0,1 17,22 H7 A2,2 0 0,1 5,20 V4 A2,2 0 0,1 7,2 Z M11,18 H13",
            "M4,6 H20 A1,1 0 0,1 21,7 V16 H3 V7 A1,1 0 0,1 4,6 Z M2,18 H22",
            "M6,3 H18 V21 H6 Z M9,7 H15 M9,11 H15 M12,17 H12.01",
            "M3,4 H21 V16 H3 Z M8,20 H16 M12,16 V20",
            "M5,3 H19 A2,2 0 0,1 21,5 V19 A2,2 0 0,1 19,21 H5 A2,2 0 0,1 3,19 V5 A2,2 0 0,1 5,3 Z M11,18 H13",
            "M8,6 H16 V18 H8 Z M10,2 H14 V6 H10 Z M10,18 H14 V22 H10 Z",
            "M2,7 H22 V17 H2 Z M5,10 H7 M9,10 H11 M13,10 H15 M17,10 H19 M7,14 H17",
            "M8,5 A4,4 0 0,1 16,5 V15 A4,4 0 0,1 8,15 Z M12,5 V9",
            "M4,14 V12 A8,8 0 0,1 20,12 V14 M4,14 H7 V20 H4 Z M17,14 H20 V20 H17 Z",
            "M12,14 A5,5 0 1,0 12,4 A5,5 0 1,0 12,14 Z M12,10 A1,1 0 1,0 12,8 A1,1 0 1,0 12,10 Z M8,19 H16 M12,14 V19",
            "M9,4 A3,3 0 0,1 15,4 V11 A3,3 0 0,1 9,11 Z M6,11 A6,6 0 0,0 18,11 M12,17 V21 M9,21 H15",
            "M6,3 H18 V21 H6 Z M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z M12,6 H12.01",

            // Connectivity (12)
            "M5,13 A10,10 0 0,1 19,13 M8.5,16.5 A5,5 0 0,1 15.5,16.5 M12,20 H12.01",
            "M7,7 L17,17 L12,22 V2 L17,7 L7,17",
            "M12,3 V18 M9,6 L12,3 L15,6 M8,14 H16 V18 A4,4 0 0,1 8,18 Z",
            "M5,17 C5,12 10,12 12,12 C14,12 19,12 19,7 M3,19 L7,15 M17,9 L21,5",
            "M12,12 m-2,0 a2,2 0 1,0 4,0 a2,2 0 1,0 -4,0 M7,12 A5,5 0 0,1 17,12 M4,12 A8,8 0 0,1 20,12",
            "M4,4 H9 V9 H4 Z M15,4 H20 V9 H15 Z M4,15 H9 V20 H4 Z M14,14 H17 V17 H14 Z M18,18 H21 V21 H18 Z",
            "M6,6 A2,2 0 1,0 6,2 A2,2 0 1,0 6,6 Z M18,8 A2,2 0 1,0 18,4 A2,2 0 1,0 18,8 Z M12,20 A2,2 0 1,0 12,16 A2,2 0 1,0 12,20 Z M8,5 L16,6 M7,7 L11,16 M17,8 L13,16",
            "M10,14 L14,10 M7,17 A4,4 0 0,1 7,11 L9,9 M17,7 A4,4 0 0,1 17,13 L15,15",
            "M3,12 C6,7 9,7 12,12 C15,17 18,17 21,12",
            "M4,9 H18 L14,5 M20,15 H6 L10,19",
            "M3,14 H21 V20 H3 Z M7,17 H9 M13,17 H17 M8,10 A4,4 0 0,1 16,10",
            "M3,18 L7,14 M10,11 L14,7 M17,4 L21,8",

            // Files & Sharing (12)
            "M6,3 H14 L18,7 V21 H6 Z M14,3 V7 H18 M9,12 H15 M9,16 H13",
            "M5,3 H14 L19,8 V21 H5 Z M9,14 H15 M9,17 H12",
            "M7,5 H19 V19 H7 Z M4,8 V21 H16",
            "M3,6 H9 L11,8 H21 V19 H3 Z",
            "M5,4 H19 V20 H5 Z M11,4 V20 M9,8 H13 M9,12 H13",
            "M4,5 H20 V19 H4 Z M8,10 A1.5,1.5 0 1,0 8,7 A1.5,1.5 0 1,0 8,10 Z M20,15 L15,11 L6,19",
            "M6,4 H20 V16 H6 Z M4,7 V19 H17",
            "M3,6 H16 V18 H3 Z M16,10 L21,7 V17 L16,14 Z",
            "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z",
            "M12,16 V4 M7,9 L12,4 L17,9 M5,20 H19",
            "M12,4 V16 M7,11 L12,16 L17,11 M5,20 H19",
            "M8,4 H16 V7 H8 Z M5,6 H19 V20 H5 Z M9,12 H15 M9,16 H13",

            // Communication (6)
            "M4,5 H20 V16 H9 L4,20 Z",
            "M3,6 H21 V18 H3 Z M3,6 L12,13 L21,6",
            "M5,4 H9 L11,9 L8,11 C9.5,14 10,14.5 13,16 L15,13 L20,15 V19 C13,20 4,11 5,4 Z",
            "M18,9 A6,6 0 0,0 6,9 C6,15 3,17 3,17 H21 C21,17 18,15 18,9 Z M10,20 A2,2 0 0,0 14,20",
            "M12,11 A4,4 0 1,0 12,3 A4,4 0 1,0 12,11 Z M5,21 C5,16 19,16 19,21",
            "M6,15 A3,3 0 1,0 6,9 A3,3 0 1,0 6,15 Z M18,15 A3,3 0 1,0 18,9 A3,3 0 1,0 18,15 Z M6,15 H18",

            // Tools (10)
            "M4,7 H8 L10,4 H14 L16,7 H20 V19 H4 Z M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z",
            "M3,5 H21 V16 H3 Z M8,20 H16 M9,11 L12,8 L15,11",
            "M3,17 A4,4 0 0,1 7,21 M3,13 A8,8 0 0,1 11,21 M3,9 V5 H21 V19 H14",
            "M3,4 H21 V15 H3 Z M12,15 V20 M8,20 H16 M9,8 L14,10 L9,12 Z",
            "M7,4 H17 V20 H7 Z M12,8 V12 M10,10 H14",
            "M7,5 L18,12 L7,19 Z",
            "M3,8 H19 V16 H3 Z M21,10 V14 M7,11 H13",
            "M13,3 L5,13 H12 L11,21 L19,11 H12 Z",
            "M10,16 A6,6 0 1,0 10,4 A6,6 0 1,0 10,16 Z M15,15 L20,20",
            "M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z M12,3 V6 M12,18 V21 M3,12 H6 M18,12 H21 M6,6 L8,8 M16,16 L18,18",

            // Decorative Fillers (12)
            "M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z",
            "M7,12 A1,1 0 1,0 7,10 A1,1 0 1,0 7,12 Z M12,12 A1,1 0 1,0 12,10 A1,1 0 1,0 12,12 Z M17,12 A1,1 0 1,0 17,10 A1,1 0 1,0 17,12 Z",
            "M12,6 V18 M6,12 H18",
            "M12,4 L14,10 L20,12 L14,14 L12,20 L10,14 L4,12 L10,10 Z",
            "M12,4 V20 M5,8 L19,16 M19,8 L5,16",
            "M5,12 H19 M14,7 L19,12 L14,17",
            "M5,16 C5,9 12,7 19,9",
            "M4,12 Q8,7 12,12 T20,12",
            "M12,5 L18,12 L12,19 L6,12 Z",
            "M12,4 L12,8 M12,16 L12,20 M4,12 L8,12 M16,12 L20,12",
            "M7,7 C10,5 14,5 17,7",
            "M12,17 A5,5 0 1,0 12,7 A5,5 0 1,0 12,17 Z M12,14 A2,2 0 1,0 12,10 A2,2 0 1,0 12,14 Z",

            // Security, Sync & Abstract Tech (12)
            "M12,21 C12,21 19,17 19,11 V5 L12,3 L5,5 V11 C5,17 12,21 12,21 Z",
            "M6,11 H18 V20 H6 Z M8,11 V8 A4,4 0 0,1 16,8 V11",
            "M7,15 A4,4 0 1,0 7,7 A4,4 0 1,0 7,15 Z M11,11 H21 M18,11 V15",
            "M17,4 L20,7 L17,10 M4,11 V9 A3,3 0 0,1 7,6 H20 M7,20 L4,17 L7,14 M20,13 V15 A3,3 0 0,1 17,18 H4",
            "M4,8 H16 V16 H4 Z M18,10 V14 M7,12 H11 L10,10 M13,12 L11,14",
            "M5,16 L12,4 L19,16 Z M12,10 V13",
            "M4,12 H20 M8,7 V17 M16,7 V17",
            "M15,5 L7,13 A3,3 0 0,0 11,17 L18,10 A2,2 0 0,0 15,7 L9,13",
            "M7,4 H17 L12,12 L17,20 H7 L12,12 Z",
            "M12,21 A9,9 0 1,0 12,3 A9,9 0 1,0 12,21 Z M10,14 L15,9 L14,14 Z",
            "M4,10 H12 L19,17 L14,22 L7,15 V10 Z M8,13 H8.01",
            "M5,6 H19 V14 H5 Z M9,18 H15 M12,14 V18"
        )
        rawPaths.map { PathParser().parsePathString(it).toPath() }
    }

    val tileMotifs: List<DoodleMotifInstance> by lazy {
        val rng = Random(20260714)
        val motifCount = motifPaths.size
        val list = ArrayList<DoodleMotifInstance>(920)
        val minClearance = 5.5f

        fun overlapsAny(x: Float, y: Float, size: Float, clearance: Float): Boolean {
            for (existing in list) {
                val requiredDist = (existing.sizeDp + size) * 0.5f + clearance
                var dx = abs(existing.xDp - x)
                if (dx > TILE_SIZE_DP * 0.5f) dx = TILE_SIZE_DP - dx
                var dy = abs(existing.yDp - y)
                if (dy > TILE_SIZE_DP * 0.5f) dy = TILE_SIZE_DP - dy
                if (dx * dx + dy * dy < requiredDist * requiredDist) return true
            }
            return false
        }

        val cells = 24
        val cellSize = TILE_SIZE_DP / cells
        for (cy in 0 until cells) {
            for (cx in 0 until cells) {
                for (attempt in 0 until 12) {
                    val motifIndex = rng.nextInt(motifCount)
                    val isFiller = motifIndex in 52..63
                    val size = if (isFiller) 11.5f + rng.nextFloat() * 5f else 14.5f + rng.nextFloat() * 10f
                    val x = (cx + 0.15f + rng.nextFloat() * 0.70f) * cellSize
                    val y = (cy + 0.15f + rng.nextFloat() * 0.70f) * cellSize
                    if (!overlapsAny(x, y, size, minClearance)) {
                        val rotation = if (isFiller) rng.nextFloat() * 360f else (rng.nextFloat() * 76f) - 38f
                        list.add(DoodleMotifInstance(motifIndex, x, y, size, rotation, 1.3f))
                        break
                    }
                }
            }
        }

        var gapAttempts = 0
        while (list.size < 900 && gapAttempts < 14000) {
            gapAttempts++
            val useFiller = rng.nextFloat() < 0.60f
            val motifIndex = if (useFiller) 52 + rng.nextInt(12) else rng.nextInt(motifCount)
            val size = if (useFiller) 10.5f + rng.nextFloat() * 5f else 12.5f + rng.nextFloat() * 6.5f
            val x = rng.nextFloat() * TILE_SIZE_DP
            val y = rng.nextFloat() * TILE_SIZE_DP
            if (!overlapsAny(x, y, size, 4.5f)) {
                val rotation = if (useFiller) rng.nextFloat() * 360f else (rng.nextFloat() * 76f) - 38f
                list.add(DoodleMotifInstance(motifIndex, x, y, size, rotation, 1.25f))
            }
        }
        list
    }
}

private fun isReducedMotionOrBatterySaver(context: Context): Boolean {
    val pm = context.getSystemService(Context.POWER_SERVICE) as? PowerManager
    if (pm?.isPowerSaveMode == true) return true
    val scale = runCatching {
        Settings.Global.getFloat(context.contentResolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f)
    }.getOrDefault(1f)
    return scale <= 0f
}

/**
 * High-performance Nexus doodle wallpaper with optional touch-reactive Citron outline illumination.
 * Never blocks scrolling, clicks, or accessibility, and stops all frame updates when idle.
 */
@Composable
fun NexusDoodleBackground(
    patternEnabled: Boolean,
    interactiveEnabled: Boolean,
    reducedMotion: Boolean,
    modifier: Modifier = Modifier,
    opacityMultiplier: Float = 1f,
    content: @Composable () -> Unit
) {
    val semantic = LocalNexusSemanticColors.current
    val context = LocalContext.current
    val systemReduced = remember(context) { isReducedMotionOrBatterySaver(context) }
    val allowInteractive = patternEnabled && interactiveEnabled && !reducedMotion && !systemReduced

    var touchOrigin by remember { mutableStateOf(Offset.Unspecified) }
    var targetIntensity by remember { mutableFloatStateOf(0f) }
    var currentIntensity by remember { mutableFloatStateOf(0f) }

    LaunchedEffect(allowInteractive, targetIntensity) {
        if (!allowInteractive) {
            currentIntensity = 0f
            targetIntensity = 0f
            return@LaunchedEffect
        }
        if (targetIntensity <= 0f && currentIntensity <= 0.005f) return@LaunchedEffect
        while (true) {
            withFrameNanos {
                val diff = targetIntensity - currentIntensity
                val step = if (targetIntensity > currentIntensity) 0.28f else 0.08f
                currentIntensity += diff * step
                if (targetIntensity <= 0.001f && currentIntensity < 0.005f) {
                    currentIntensity = 0f
                }
            }
            if (targetIntensity <= 0.001f && currentIntensity <= 0f) break
            if (targetIntensity >= 0.999f && currentIntensity >= 0.99f) {
                currentIntensity = 1f
                // Hold briefly then decay automatically after touch release if not dragging
                break
            }
        }
    }

    val pointerModifier = if (allowInteractive) {
        Modifier.pointerInput(Unit) {
            awaitPointerEventScope {
                while (true) {
                    val event = awaitPointerEvent(PointerEventPass.Initial)
                    val change = event.changes.firstOrNull()
                    if (change != null) {
                        if (change.pressed) {
                            touchOrigin = change.position
                            targetIntensity = 1f
                        } else if (targetIntensity > 0f) {
                            targetIntensity = 0f
                        }
                    }
                }
            }
        }
    } else {
        Modifier
    }

    Box(modifier = modifier.then(pointerModifier)) {
        if (patternEnabled) {
            val effectiveBaseOpacity = (semantic.doodleBaseOpacity * opacityMultiplier).coerceIn(0.02f, 0.25f)
            val baseColor = semantic.doodleStroke.copy(alpha = effectiveBaseOpacity)
            val accentColor = semantic.doodleAccent
            val baseOpacity = effectiveBaseOpacity

            Canvas(modifier = Modifier.fillMaxSize()) {
                val tilePx = NexusDoodleCatalog.TILE_SIZE_DP.dp.toPx()
                val highlightRadiusPx = 140.dp.toPx()
                val highlightRadiusSq = highlightRadiusPx * highlightRadiusPx
                val cols = ceil(size.width / tilePx).toInt().coerceAtLeast(1)
                val rows = ceil(size.height / tilePx).toInt().coerceAtLeast(1)
                val marginPx = 32.dp.toPx()
                val canIlluminate = allowInteractive && touchOrigin != Offset.Unspecified && currentIntensity > 0.005f

                val motifs = NexusDoodleCatalog.tileMotifs
                val paths = NexusDoodleCatalog.motifPaths

                for (row in 0 until rows) {
                    val offsetY = row * tilePx
                    for (col in 0 until cols) {
                        val offsetX = col * tilePx
                        for (i in motifs.indices) {
                            val m = motifs[i]
                            val cx = offsetX + m.xDp.dp.toPx()
                            val cy = offsetY + m.yDp.dp.toPx()
                            if (cx < -marginPx || cy < -marginPx || cx > size.width + marginPx || cy > size.height + marginPx) {
                                continue
                            }

                            var strokeColor: Color = baseColor
                            var strokeWidthPx = m.strokeDp.dp.toPx()

                            if (canIlluminate) {
                                val dx = cx - touchOrigin.x
                                val dy = cy - touchOrigin.y
                                val distSq = dx * dx + dy * dy
                                if (distSq < highlightRadiusSq) {
                                    val dist = sqrt(distSq)
                                    val t = 1f - dist / highlightRadiusPx
                                    val smooth = t * t * (3f - 2f * t) * currentIntensity
                                    if (smooth > 0.03f) {
                                        val alpha = (baseOpacity + smooth * 0.34f).coerceIn(0.05f, 0.65f)
                                        strokeColor = lerp(semantic.doodleStroke, accentColor, smooth).copy(alpha = alpha)
                                        strokeWidthPx += smooth * 0.45.dp.toPx()
                                    }
                                }
                            }

                            val sizePx = m.sizeDp.dp.toPx()
                            val scale = sizePx / 24f
                            val half = sizePx * 0.5f

                            withTransform({
                                translate(cx, cy)
                                rotate(m.rotationDeg, Offset.Zero)
                                translate(-half, -half)
                                scale(scale, scale, Offset.Zero)
                            }) {
                                drawPath(
                                    path = paths[m.motifIndex],
                                    color = strokeColor,
                                    style = Stroke(
                                        width = strokeWidthPx / scale,
                                        cap = StrokeCap.Round,
                                        join = StrokeJoin.Round
                                    )
                                )
                            }
                        }
                    }
                }
            }
        }
        content()
    }
}
