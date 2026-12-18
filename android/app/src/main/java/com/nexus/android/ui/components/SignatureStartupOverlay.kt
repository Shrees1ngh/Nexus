package com.nexus.android.ui.components

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.RoundRect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.clipPath
import androidx.compose.ui.graphics.drawscope.rotate
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.drawscope.withTransform
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexus.android.ui.components.SignatureStartupTimeline.BG_HEX
import com.nexus.android.ui.components.SignatureStartupTimeline.DOT_RADIUS
import com.nexus.android.ui.components.SignatureStartupTimeline.GREEN_HEX
import com.nexus.android.ui.components.SignatureStartupTimeline.Vec2
import com.nexus.android.ui.components.SignatureStartupTimeline.VIEWPORT_HEIGHT
import com.nexus.android.ui.components.SignatureStartupTimeline.VIEWPORT_WIDTH
import com.nexus.android.ui.components.SignatureStartupTimeline.WHITE_HEX
import com.nexus.android.ui.components.SignatureStartupTimeline.alignedSources
import com.nexus.android.ui.components.SignatureStartupTimeline.bez
import com.nexus.android.ui.components.SignatureStartupTimeline.clamp
import com.nexus.android.ui.components.SignatureStartupTimeline.dotDeform
import com.nexus.android.ui.components.SignatureStartupTimeline.dotLandingOffsetY
import com.nexus.android.ui.components.SignatureStartupTimeline.dotTarget
import com.nexus.android.ui.components.SignatureStartupTimeline.logoPoints
import com.nexus.android.ui.components.SignatureStartupTimeline.mix
import com.nexus.android.ui.components.SignatureStartupTimeline.parts
import com.nexus.android.ui.components.SignatureStartupTimeline.soft
import com.nexus.android.ui.components.SignatureStartupTimeline.springOut
import com.nexus.android.ui.components.SignatureStartupTimeline.vaultFlex
import com.nexus.android.ui.components.SignatureStartupTimeline.vaultPath
import com.nexus.android.ui.theme.isReducedMotionActive
import com.nexus.android.ui.theme.rememberSystemAnimationsDisabled
import kotlin.math.PI
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.sin

private val BgColor = Color(BG_HEX)
private val WhiteColor = Color(WHITE_HEX)
private val GreenColor = Color(GREEN_HEX)
private val DotHighlightColor = Color(0xFFF3F6CE)
private val DotEdgeColor = Color(0xFFB3BC70)
private val SurfaceColor = Color(SignatureStartupTimeline.SURFACE_HEX)
private val SecondaryTextColor = Color(0xFFA5AEAE)
private val BorderColor = Color(0xFF3A4344)

private const val HOLD_AFTER_FINISH_MS = 380f
private const val FADE_OUT_MS = 280f

@Composable
fun SignatureStartupOverlay(
    durationMs: Long = SignatureStartupTimeline.DEFAULT_DURATION_MS,
    playbackRate: Float = 1f,
    onFinished: () -> Unit,
    modifier: Modifier = Modifier
) {
    val reducedMotion = isReducedMotionActive() || rememberSystemAnimationsDisabled()
    val effectiveRate = playbackRate.coerceAtLeast(0.25f)
    val effectiveDuration = durationMs.coerceAtLeast(1000L).toFloat()

    var elapsedMs by remember { mutableFloatStateOf(if (reducedMotion) effectiveDuration else 0f) }
    var overlayAlpha by remember { mutableFloatStateOf(1f) }
    var skipping by remember { mutableStateOf(false) }

    val scratchPath = remember { Path() }
    val clipScratchPath = remember { Path() }

    LaunchedEffect(reducedMotion, skipping, effectiveDuration, effectiveRate) {
        if (reducedMotion) {
            val start = withFrameNanos { it }
            while (true) {
                val now = withFrameNanos { it }
                val dt = (now - start) / 1_000_000f
                if (dt >= 420f) {
                    val fade = clamp((dt - 420f) / 180f)
                    overlayAlpha = 1f - fade
                    if (fade >= 1f) {
                        onFinished()
                        break
                    }
                }
            }
            return@LaunchedEffect
        }

        if (skipping) {
            val startAlpha = overlayAlpha
            val start = withFrameNanos { it }
            while (true) {
                val now = withFrameNanos { it }
                val dt = (now - start) / 1_000_000f
                val fade = clamp(dt / 160f)
                overlayAlpha = startAlpha * (1f - fade)
                if (fade >= 1f) {
                    onFinished()
                    break
                }
            }
            return@LaunchedEffect
        }

        val startNanos = withFrameNanos { it }
        while (true) {
            val nowNanos = withFrameNanos { it }
            val rawMs = ((nowNanos - startNanos) / 1_000_000f) * effectiveRate
            elapsedMs = min(effectiveDuration, rawMs)
            if (rawMs >= effectiveDuration + HOLD_AFTER_FINISH_MS) {
                val fade = clamp((rawMs - (effectiveDuration + HOLD_AFTER_FINISH_MS)) / FADE_OUT_MS)
                overlayAlpha = 1f - fade
                if (fade >= 1f) {
                    onFinished()
                    break
                }
            }
        }
    }

    Box(
        modifier = modifier
            .fillMaxSize()
            .background(BgColor.copy(alpha = overlayAlpha))
    ) {
        Canvas(modifier = Modifier.fillMaxSize()) {
            if (overlayAlpha <= 0f || size.width <= 0f || size.height <= 0f) return@Canvas
            val s = min(
                min((size.width * 0.78f) / VIEWPORT_WIDTH, (size.height * 0.56f) / VIEWPORT_HEIGHT),
                1.95f
            )
            val offsetX = (size.width - VIEWPORT_WIDTH * s) * 0.5f
            val offsetY = (size.height - VIEWPORT_HEIGHT * s) * 0.5f
            val progress = clamp(elapsedMs / effectiveDuration)

            translate(left = offsetX, top = offsetY) {
                scale(scaleX = s, scaleY = s, pivot = Offset.Zero) {
                    if (progress >= 1f) {
                        drawFinalMark(scratchPath, overlayAlpha)
                    } else if (progress < 0.49f) {
                        drawSwapWorkspace(progress, overlayAlpha, scratchPath, clipScratchPath)
                    } else {
                        drawFusionScene(progress, overlayAlpha, scratchPath, clipScratchPath)
                    }
                }
            }
        }

        if (!reducedMotion && !skipping) {
            Box(
                modifier = Modifier
                    .align(Alignment.BottomEnd)
                    .windowInsetsPadding(WindowInsets.safeDrawing)
                    .padding(end = 20.dp, bottom = 20.dp)
                    .clip(RoundedCornerShape(999.dp))
                    .background(SurfaceColor.copy(alpha = 0.86f * overlayAlpha))
                    .border(1.dp, BorderColor.copy(alpha = 0.85f * overlayAlpha), RoundedCornerShape(999.dp))
                    .clickable(
                        interactionSource = remember { MutableInteractionSource() },
                        indication = null,
                        role = Role.Button,
                        onClick = { skipping = true }
                    )
                    .semantics { contentDescription = "Skip startup animation" }
                    .padding(horizontal = 16.dp, vertical = 8.dp)
            ) {
                Text(
                    text = "Skip",
                    color = SecondaryTextColor.copy(alpha = overlayAlpha),
                    fontSize = 13.sp,
                    fontWeight = FontWeight.Medium
                )
            }
        }
    }
}

private fun DrawScope.drawFinalMark(path: Path, alpha: Float) {
    drawGlyph(path, WhiteColor, alpha, transform = null)
    drawPolishedDot(dotTarget, DOT_RADIUS, 1f, 1f, 0f, alpha)
}

private fun DrawScope.drawGlyph(
    path: Path,
    fill: Color,
    alpha: Float,
    transform: ((Vec2) -> Vec2)?
) {
    if (alpha <= 0f) return
    path.reset()
    logoPoints.forEachIndexed { index, pt ->
        val q = transform?.invoke(pt) ?: pt
        if (index == 0) path.moveTo(q.x, q.y) else path.lineTo(q.x, q.y)
    }
    path.close()
    drawPath(path, color = fill.copy(alpha = alpha))
}

/** Tactile citron orb with soft directional shading and subtle upper-left specular sheen. */
private fun DrawScope.drawPolishedDot(
    center: Vec2,
    radius: Float,
    sx: Float,
    sy: Float,
    angleRad: Float,
    alpha: Float
) {
    if (radius <= 0f || alpha <= 0f) return
    withTransform({
        translate(center.x, center.y)
        rotate(degrees = angleRad * (180f / PI.toFloat()), pivot = Offset.Zero)
        scale(scaleX = sx, scaleY = sy, pivot = Offset.Zero)
    }) {
        val orbBrush = Brush.radialGradient(
            0f to DotHighlightColor.copy(alpha = alpha),
            0.55f to GreenColor.copy(alpha = alpha),
            1f to DotEdgeColor.copy(alpha = alpha),
            center = Offset(-radius * 0.28f, -radius * 0.30f),
            radius = radius * 1.45f
        )
        drawCircle(brush = orbBrush, radius = radius, center = Offset.Zero)
        // Subtle glossy sheen
        drawOval(
            color = Color.White.copy(alpha = 0.28f * alpha),
            topLeft = Offset(-radius * 0.48f, -radius * 0.62f),
            size = Size(radius * 0.56f, radius * 0.30f)
        )
    }
}

private fun DrawScope.drawRound(
    x: Float,
    y: Float,
    w: Float,
    h: Float,
    rad: Float,
    fill: Color? = null,
    fillBrush: Brush? = null,
    stroke: Color? = null,
    strokeWidth: Float = 1f,
    alpha: Float = 1f
) {
    if (w <= 0f || h <= 0f || alpha <= 0f) return
    val r = min(rad, min(w, h) * 0.5f)
    val cr = CornerRadius(r, r)
    val topLeft = Offset(x, y)
    val sz = Size(w, h)
    if (fillBrush != null) {
        drawRoundRect(brush = fillBrush, topLeft = topLeft, size = sz, cornerRadius = cr, alpha = alpha)
    } else if (fill != null) {
        drawRoundRect(color = fill.copy(alpha = alpha), topLeft = topLeft, size = sz, cornerRadius = cr)
    }
    if (stroke != null) {
        drawRoundRect(
            color = stroke.copy(alpha = alpha),
            topLeft = topLeft,
            size = sz,
            cornerRadius = cr,
            style = Stroke(width = strokeWidth)
        )
    }
}

private fun DrawScope.drawLineSeg(
    x1: Float,
    y1: Float,
    x2: Float,
    y2: Float,
    color: Color,
    width: Float = 1f,
    alpha: Float = 1f
) {
    if (alpha <= 0f) return
    drawLine(
        color = color.copy(alpha = alpha),
        start = Offset(x1, y1),
        end = Offset(x2, y2),
        strokeWidth = width,
        cap = StrokeCap.Round
    )
}

private fun DrawScope.drawShadowOval(x: Float, y: Float, rx: Float, ry: Float, alpha: Float) {
    if (alpha <= 0f || rx <= 0f || ry <= 0f) return
    withTransform({
        translate(x, y)
        scale(scaleX = 1f, scaleY = ry / rx, pivot = Offset.Zero)
    }) {
        val brush = Brush.radialGradient(
            colors = listOf(Color.Black.copy(alpha = 0.55f * alpha), Color.Transparent),
            center = Offset.Zero,
            radius = rx
        )
        drawRect(brush = brush, topLeft = Offset(-rx, -rx), size = Size(2f * rx, 2f * rx))
    }
}

private fun DrawScope.drawAmbient(x: Float, y: Float, radius: Float, rgb: Color, alpha: Float) {
    if (alpha <= 0f || radius <= 0f) return
    val brush = Brush.radialGradient(
        0f to rgb.copy(alpha = alpha),
        0.42f to rgb.copy(alpha = alpha * 0.24f),
        1f to rgb.copy(alpha = 0f),
        center = Offset(x, y),
        radius = radius
    )
    drawRect(brush = brush, topLeft = Offset(x - radius, y - radius), size = Size(radius * 2f, radius * 2f))
}

private fun DrawScope.drawTaperedTrail(
    u: Float,
    color: Color,
    strength: Float,
    span: Float = 0.16f,
    route: (Float) -> Vec2
) {
    if (strength <= 0f || u <= 0f || u >= 1f) return
    val n = 14
    for (i in 1..n) {
        val f = i.toFloat() / n
        val a = route(clamp(u - span * (1f - (i - 1).toFloat() / n)))
        val b = route(clamp(u - span * (1f - f)))
        drawLineSeg(a.x, a.y, b.x, b.y, color, 0.35f + 1.65f * f, f.pow(2f) * strength)
    }
}

/** Green document card or white photo card matching the Nexus swap animation. */
private fun DrawScope.drawTile(
    path: Path,
    x: Float,
    y: Float,
    w: Float,
    h: Float,
    isGreen: Boolean,
    alpha: Float
) {
    if (alpha <= 0f) return
    val fillBrush = Brush.linearGradient(
        colors = if (isGreen) listOf(Color(0xFFE7EBBB), Color(0xFFC5CC83))
        else listOf(Color(0xFFF6F7EF), Color(0xFFC6CECA)),
        start = Offset(x, y),
        end = Offset(x + w, y + h)
    )
    drawRound(x, y, w, h, min(8f, h * 0.2f), fillBrush = fillBrush, alpha = alpha)
    val ix = x + w * 0.17f
    val iy = y + h * 0.19f
    val sz = min(w * 0.34f, h * 0.32f)
    val ink = if (isGreen) Color(0xFF414C32) else Color(0xFF394344)
    if (isGreen) {
        // Document glyph
        path.reset()
        path.moveTo(ix, iy)
        path.lineTo(ix + sz * 0.62f, iy)
        path.lineTo(ix + sz, iy + sz * 0.35f)
        path.lineTo(ix + sz, iy + sz * 1.15f)
        path.lineTo(ix, iy + sz * 1.15f)
        path.close()
        drawPath(path, color = ink.copy(alpha = alpha))
        drawLineSeg(ix + sz * 0.17f, iy + sz * 0.70f, ix + sz * 0.82f, iy + sz * 0.70f, GreenColor, 1f, alpha)
    } else {
        // Photo glyph (frame + mountains + sun)
        val pw = sz * 1.25f
        val ph = sz * 1.05f
        drawRound(ix, iy + sz * 0.08f, pw, ph, 1.8f, stroke = ink, strokeWidth = 1.1f, alpha = alpha)
        drawCircle(color = ink.copy(alpha = alpha), radius = sz * 0.16f, center = Offset(ix + pw * 0.72f, iy + sz * 0.40f))
        path.reset()
        path.moveTo(ix + pw * 0.12f, iy + sz * 0.96f)
        path.lineTo(ix + pw * 0.44f, iy + sz * 0.56f)
        path.lineTo(ix + pw * 0.68f, iy + sz * 0.82f)
        path.lineTo(ix + pw * 0.86f, iy + sz * 0.66f)
        path.lineTo(ix + pw * 0.92f, iy + sz * 0.96f)
        path.close()
        drawPath(path, color = ink.copy(alpha = alpha * 0.9f))
    }
    drawLineSeg(x + w * 0.17f, y + h * 0.72f, x + w * 0.82f, y + h * 0.72f, ink, maxOf(1f, h * 0.05f), alpha * 0.85f)
    drawLineSeg(x + w * 0.17f, y + h * 0.84f, x + w * 0.61f, y + h * 0.84f, ink, maxOf(1f, h * 0.035f), alpha * 0.45f)
}

private fun DrawScope.drawEmptyTile(x: Float, y: Float, w: Float, h: Float, alpha: Float) {
    if (alpha <= 0f) return
    drawRound(x, y, w, h, 7f, fill = Color(0xFF303637), stroke = Color(0xFF495351), strokeWidth = 0.65f, alpha = alpha)
    drawLineSeg(x + w * 0.27f, y + h * 0.5f, x + w * 0.73f, y + h * 0.5f, Color(0xFF6B7672), 1f, alpha * 0.75f)
}

private fun DrawScope.drawPc(
    path: Path,
    clipPath: Path,
    x: Float,
    y: Float,
    w: Float,
    h: Float,
    alpha: Float,
    sent: Float,
    received: Float,
    flash: Float
) {
    if (alpha <= 0f) return
    drawShadowOval(x + w * 0.5f, y + h + 15f, w * 0.62f, 17f, 0.9f * alpha)
    val shellBrush = Brush.linearGradient(
        0f to Color(0xFF858D84),
        0.20f to Color(0xFF424949),
        0.68f to Color(0xFF232828),
        1f to Color(0xFF6D766C),
        start = Offset(x, y),
        end = Offset(x + w, y + h)
    )
    drawRound(x, y, w, h, 11f, fillBrush = shellBrush, stroke = Color(0xFF8C958B), strokeWidth = 0.55f, alpha = alpha)
    drawRound(x + 2.4f, y + 2.5f, w - 4.8f, h - 5f, 9f, fill = Color(0xFF0F1212), alpha = alpha)
    val sx = x + 8f
    val sy = y + 9f
    val sw = w - 16f
    val sh = h - 19f
    val screenBrush = Brush.linearGradient(
        colors = listOf(Color(0xFF303637), Color(0xFF151819)),
        start = Offset(x, y),
        end = Offset(x + w, y + h)
    )
    drawRound(sx, sy, sw, sh, 6f, fillBrush = screenBrush, alpha = alpha)

    clipPath.reset()
    clipPath.addRoundRect(RoundRect(sx, sy, sx + sw, sy + sh, CornerRadius(6f, 6f)))
    clipPath(clipPath) {
        drawRound(sx + 7f, sy + 7f, sw - 14f, 10f, 4f, fill = Color(0xFF303637), alpha = alpha)
        drawRound(sx + 11f, sy + 10f, sw - 60f, 3.3f, 1.6f, fill = Color(0xFF4C5754), alpha = alpha)
        val cy = sy + 12f
        val controlX = sx + sw - 36f
        drawLineSeg(controlX - 3f, cy + 1f, controlX + 2f, cy + 1f, Color(0xFF84908B), 0.8f, alpha)
        drawRound(controlX + 9f, cy - 2f, 4.7f, 4.5f, 0.65f, stroke = Color(0xFF84908B), strokeWidth = 0.75f, alpha = alpha)
        drawLineSeg(controlX + 20f, cy - 2f, controlX + 24f, cy + 2f, Color(0xFF84908B), 0.75f, alpha)
        drawLineSeg(controlX + 24f, cy - 2f, controlX + 20f, cy + 2f, Color(0xFF84908B), 0.75f, alpha)

        drawRound(sx + 8f, sy + 23f, 41f, sh - 31f, 5f, fill = Color(0xFF222627), alpha = alpha)
        for (i in 0 until 4) {
            drawRound(
                sx + 14f,
                sy + 33f + i * 14f,
                25f - (i % 2) * 5f,
                3.5f,
                1.8f,
                fill = if (i == 1) Color(0xFF9BA684) else Color(0xFF505A59),
                alpha = alpha
            )
        }
        drawRound(sx + 57f, sy + 24f, sw - 65f, sh - 32f, 6f, fill = Color(0xFF262B2C), alpha = alpha)
        val tx = sx + 65f
        val ty = sy + 34f
        val tw = 47f
        val th = 56f
        drawEmptyTile(tx, ty, tw, th, sent * alpha)
        drawTile(path, tx, ty, tw, th, isGreen = false, alpha = (1f - sent) * alpha)
        drawEmptyTile(tx + 57f, ty, tw, th, (1f - received) * alpha)
        if (received > 0f) {
            val slotScale = 1f + 0.10f * flash
            withTransform({
                scale(slotScale, slotScale, Offset(tx + 57f + tw * 0.5f, ty + th * 0.5f))
            }) {
                drawTile(path, tx + 57f, ty, tw, th, isGreen = true, alpha = received * alpha)
            }
        }
        if (flash > 0f) {
            drawRound(tx + 54f, ty - 3f, tw + 6f, th + 6f, 8f, stroke = GreenColor, strokeWidth = 1.15f, alpha = 0.65f * flash * alpha)
        }
    }

    drawRound(x + w * 0.5f - 2f, y + 4.5f, 4f, 2.5f, 1.3f, fill = Color(0xFF77817B), alpha = alpha)
    path.reset()
    path.moveTo(x + 2f, y + h - 1f)
    path.lineTo(x + w - 2f, y + h - 1f)
    path.lineTo(x + w + 15f, y + h + 6f)
    path.quadraticTo(x + w + 17f, y + h + 9f, x + w + 9f, y + h + 10f)
    path.lineTo(x - 9f, y + h + 10f)
    path.quadraticTo(x - 17f, y + h + 9f, x - 15f, y + h + 6f)
    path.close()
    val baseBrush = Brush.linearGradient(
        0f to Color(0xFF818A81),
        0.26f to Color(0xFF7A827A),
        0.82f to Color(0xFF59635E),
        1f to Color(0xFF4F5854),
        start = Offset(x, y + h - 1f),
        end = Offset(x, y + h + 10f)
    )
    drawPath(path, brush = baseBrush, alpha = alpha)
    drawLineSeg(x - 8f, y + h + 8.7f, x + w + 8f, y + h + 8.7f, Color(0xFF99A198), 0.55f, 0.45f * alpha)
}

private fun DrawScope.drawPhone(
    path: Path,
    x: Float,
    y: Float,
    w: Float,
    h: Float,
    alpha: Float,
    sent: Float,
    received: Float,
    flash: Float
) {
    if (alpha <= 0f) return
    drawShadowOval(x + w * 0.5f, y + h + 10f, w * 0.72f, 11f, 0.8f * alpha)
    val shellBrush = Brush.linearGradient(
        0f to Color(0xFF858D82),
        0.3f to Color(0xFF3B4241),
        0.7f to Color(0xFF252A2B),
        1f to Color(0xFF778077),
        start = Offset(x, y),
        end = Offset(x + w, y + h)
    )
    drawRound(x, y, w, h, 13f, fillBrush = shellBrush, stroke = Color(0xFF9A9F96), strokeWidth = 0.55f, alpha = alpha)
    drawRound(x + 2.2f, y + 2.2f, w - 4.4f, h - 4.4f, 11f, fill = Color(0xFF0C1010), alpha = alpha)
    val screenBrush = Brush.linearGradient(
        colors = listOf(Color(0xFF303637), Color(0xFF141819)),
        start = Offset(x, y),
        end = Offset(x + w, y + h)
    )
    drawRound(x + 4.8f, y + 4.7f, w - 9.6f, h - 9.4f, 9f, fillBrush = screenBrush, alpha = alpha)
    drawCircle(color = Color(0xFF0A0D0D).copy(alpha = alpha), radius = 2.15f, center = Offset(x + w * 0.5f, y + 10f))
    drawCircle(
        color = Color(0xFF404847).copy(alpha = alpha),
        radius = 2.15f,
        center = Offset(x + w * 0.5f, y + 10f),
        style = Stroke(width = 0.5f)
    )
    drawLineSeg(x + 11f, y + 10f, x + 18f, y + 10f, Color(0xFF86918A), 0.8f, alpha)
    for (i in 0 until 3) {
        drawRound(x + w - 24f + i * 2.5f, y + 11f - i * 0.75f, 1.3f, 1.2f + i * 0.75f, 0.4f, fill = Color(0xFF9AA39A), alpha = alpha)
    }
    drawRound(x + w - 14f, y + 8.7f, 5.4f, 2.8f, 0.6f, stroke = Color(0xFF9AA39A), strokeWidth = 0.6f, alpha = alpha)
    drawRound(x + w - 13.2f, y + 9.3f, 3.4f, 1.6f, 0.3f, fill = Color(0xFF9AA39A), alpha = alpha)
    drawRound(x + 12f, y + 31f, w - 24f, h - 51f, 6f, fill = Color(0xFF24292A), alpha = alpha)
    drawEmptyTile(x + 16f, y + 37f, w - 32f, 45f, sent * alpha)
    drawTile(path, x + 16f, y + 37f, w - 32f, 45f, isGreen = true, alpha = (1f - sent) * alpha)
    drawEmptyTile(x + 16f, y + 88f, w - 32f, 43f, (1f - received) * alpha)
    if (received > 0f) {
        val slotScale = 1f + 0.10f * flash
        withTransform({
            scale(slotScale, slotScale, Offset(x + 16f + (w - 32f) * 0.5f, y + 88f + 21.5f))
        }) {
            drawTile(path, x + 16f, y + 88f, w - 32f, 43f, isGreen = false, alpha = received * alpha)
        }
    }
    if (flash > 0f) {
        drawRound(x + 13f, y + 85f, w - 26f, 49f, 9f, stroke = GreenColor, strokeWidth = 1.15f, alpha = 0.60f * flash * alpha)
    }
    drawRound(x - 1f, y + 39f, 2f, 23f, 1f, fill = Color(0xFF686E67), alpha = alpha)
    drawRound(x + w - 1f, y + 60f, 2f, 25f, 1f, fill = Color(0xFF656D66), alpha = alpha)
}

/** Clean simultaneous swap of green file card & white photo card between laptop and phone. */
private fun DrawScope.drawSwapWorkspace(
    t: Float,
    alpha: Float,
    path: Path,
    clipPath: Path
) {
    val arrival = springOut(t, 0f, 0.17f)
    val clampedArrival = clamp(arrival)
    val dx = mix(-235f, 43f, arrival)
    val dy = 94f + 16f * (1f - arrival)
    val px = mix(510f, 335f, arrival)
    val py = 77f - 12f * (1f - arrival)

    drawAmbient(240f, 165f, 230f, Color(0xFFA5AE99), 0.07f * clampedArrival * alpha)

    val swapU = soft(t, 0.17f, 0.43f)
    val swapActive = t in 0.17f..0.43f
    val departed = if (t >= 0.17f) 1f else 0f
    val arrived = if (t >= 0.43f) 1f else 0f
    val arrivePulse = sin(PI.toFloat() * soft(t, 0.42f, 0.49f))

    val exchangeGlow = sin(PI.toFloat() * swapU)
    if (exchangeGlow > 0f) {
        drawAmbient(280f, 158f, 96f, GreenColor, 0.085f * exchangeGlow * alpha)
    }

    // Subtle connection line between the two devices during handshake and swap
    val linkAlpha = soft(t, 0.08f, 0.16f) * (1f - soft(t, 0.44f, 0.49f)) * alpha
    if (linkAlpha > 0f) {
        val left = dx + 235f
        val right = px - 6f
        if (right > left) {
            drawLineSeg(left, 162f, right, 162f, GreenColor, 0.8f, 0.30f * linkAlpha)
        }
    }

    drawPc(path, clipPath, dx, dy, 226f, 142f, alpha, departed, arrived, arrivePulse)
    drawPhone(path, px, py, 83f, 170f, alpha, departed, arrived, arrivePulse)

    if (swapActive) {
        val lift = sin(PI.toFloat() * swapU)
        val pop = 1f + 0.14f * lift

        // Green file card arcs over the top: phone -> laptop
        val greenPos = bez(Vec2(351f, 114f), Vec2(307f, 54f), Vec2(226f, 82f), Vec2(173f, 137f), swapU)
        val gw = mix(51f, 47f, swapU)
        val gh = mix(45f, 56f, swapU)
        drawTaperedTrail(swapU, GreenColor, 0.36f * lift * alpha, 0.18f) { q ->
            val z = bez(Vec2(351f, 114f), Vec2(307f, 54f), Vec2(226f, 82f), Vec2(173f, 137f), q)
            Vec2(z.x + mix(51f, 47f, q) * 0.5f, z.y + mix(45f, 56f, q) * 0.5f)
        }
        drawShadowOval(greenPos.x + gw * 0.5f, greenPos.y + gh + 9f + 12f * lift, gw * 0.55f, 8f, lift * 0.44f * alpha)
        withTransform({
            scale(pop, pop, Offset(greenPos.x + gw * 0.5f, greenPos.y + gh * 0.5f))
        }) {
            drawTile(path, greenPos.x, greenPos.y, gw, gh, isGreen = true, alpha = alpha)
        }

        // White photo card arcs underneath: laptop -> phone
        val whitePos = bez(Vec2(116f, 137f), Vec2(200f, 218f), Vec2(270f, 218f), Vec2(351f, 165f), swapU)
        val ww = mix(47f, 51f, swapU)
        val wh = mix(56f, 43f, swapU)
        drawTaperedTrail(swapU, WhiteColor, 0.30f * lift * alpha, 0.18f) { q ->
            val z = bez(Vec2(116f, 137f), Vec2(200f, 218f), Vec2(270f, 218f), Vec2(351f, 165f), q)
            Vec2(z.x + mix(47f, 51f, q) * 0.5f, z.y + mix(56f, 43f, q) * 0.5f)
        }
        drawShadowOval(whitePos.x + ww * 0.5f, whitePos.y + wh + 8f + 11f * lift, ww * 0.55f, 7f, lift * 0.44f * alpha)
        withTransform({
            scale(pop, pop, Offset(whitePos.x + ww * 0.5f, whitePos.y + wh * 0.5f))
        }) {
            drawTile(path, whitePos.x, whitePos.y, ww, wh, isGreen = false, alpha = alpha)
        }
    }
}

private fun DrawScope.drawTransformToMark(path: Path, f: Float, alpha: Float) {
    if (alpha <= 0f) return
    parts.forEachIndexed { k, part ->
        val src = alignedSources[k]
        path.reset()
        part.forEachIndexed { i, p ->
            val q = src[i]
            val x = mix(q.x, p.x, f)
            val y = mix(q.y, p.y, f)
            if (i == 0) path.moveTo(x, y) else path.lineTo(x, y)
        }
        path.close()
        drawPath(path, color = WhiteColor.copy(alpha = alpha))
    }
}

private fun DrawScope.drawFusionScene(t: Float, alpha: Float, path: Path, clipPath: Path) {
    val handoff = soft(t, 0.49f, 0.535f)
    val shellFill = soft(t, 0.485f, 0.55f)
    val fuse = soft(t, 0.53f, 0.675f)
    val markReady = soft(t, 0.655f, 0.685f)

    drawAmbient(240f, 165f, 230f, Color(0xFFA5AE99), 0.07f * (1f - markReady) * alpha)
    if (shellFill < 1f) {
        val shellAlpha = (1f - shellFill) * alpha
        drawPc(path, clipPath, 43f, 94f, 226f, 142f, shellAlpha, 1f, 1f - handoff, 0f)
        drawPhone(path, 335f, 77f, 83f, 170f, shellAlpha, 1f, 1f, 0f)
    }
    if (shellFill > 0f && markReady < 1f) {
        drawTransformToMark(path, fuse, shellFill * alpha)
    }
    if (markReady > 0f) {
        drawGlyph(path, WhiteColor, markReady * alpha) { p -> vaultFlex(t, p) }
    }
    if (t >= 0.49f) {
        val trajectory = vaultPath(t)
        val p = trajectory.p
        val v = trajectory.v
        val cardMorph = soft(t, 0.515f, 0.653f)
        var pos = p
        if (t in 0.65f..0.89f) {
            val f = vaultFlex(t, p)
            val a = 1f - soft(t, 0.828f, 0.89f)
            pos = Vec2(mix(p.x, f.x, a), mix(p.y, f.y, a))
        }
        if (t < 0.653f) {
            val w = mix(47f, 2f * DOT_RADIUS, cardMorph)
            val h = mix(56f, 2f * DOT_RADIUS, cardMorph)
            drawRound(pos.x - w * 0.5f, pos.y - h * 0.5f, w, h, mix(7f, DOT_RADIUS, cardMorph), fill = GreenColor, alpha = handoff * alpha)
            if (cardMorph < 1f) {
                drawTile(path, pos.x - w * 0.5f, pos.y - h * 0.5f, w, h, isGreen = true, alpha = handoff * (1f - cardMorph) * alpha)
            }
        } else {
            val (deform, turn) = dotDeform(t, v)
            val landedPos = Vec2(pos.x, pos.y + dotLandingOffsetY(t))
            // Crisp motion trail during vault launch
            if (t in 0.82f..0.93f) {
                val a = sin(PI.toFloat() * soft(t, 0.82f, 0.93f))
                val past1 = vaultPath(maxOf(0.82f, t - 0.028f)).p
                val past2 = vaultPath(maxOf(0.82f, t - 0.014f)).p
                drawLineSeg(past1.x, past1.y, past2.x, past2.y, GreenColor, 2.0f, 0.14f * a * alpha)
                drawLineSeg(past2.x, past2.y, landedPos.x, landedPos.y, GreenColor, 3.4f, 0.24f * a * alpha)
                drawAmbient(landedPos.x, landedPos.y, 40f, GreenColor, 0.12f * a * alpha)
            }
            // Polished landing ring & soft glow when the dot locks into place
            val ripple = soft(t, 0.92f, 0.995f)
            if (ripple > 0f && ripple < 1f) {
                drawCircle(
                    color = GreenColor.copy(alpha = 0.48f * (1f - ripple) * alpha),
                    radius = DOT_RADIUS + 22f * ripple,
                    center = Offset(dotTarget.x, dotTarget.y),
                    style = Stroke(width = 1.8f * (1f - ripple * 0.5f))
                )
            }
            val land = sin(PI.toFloat() * soft(t, 0.915f, 0.992f))
            drawAmbient(landedPos.x, landedPos.y, 48f, GreenColor, 0.15f * land * alpha)
            drawPolishedDot(landedPos, DOT_RADIUS, 1f / deform, deform, turn, alpha)
        }
    }
}
