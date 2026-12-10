package com.nexus.android.ui.components

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.theme.LocalNexusSemanticColors

/**
 * Original Graphite & Citron laptop/desktop illustration for PC hero, onboarding, and device cards.
 * Intentionally stylized so it never implies a live remote desktop preview.
 */
@Composable
fun WindowsPcIllustration(
    isConnected: Boolean,
    modifier: Modifier = Modifier,
    width: Dp = 84.dp,
    height: Dp = 64.dp
) {
    val semantic = LocalNexusSemanticColors.current
    val chassisColor = semantic.deviceSurface
    val screenColor = if (semantic.isDark) Color(0xFF15181A) else Color(0xFF232729)
    val borderColor = if (isConnected) semantic.accent else semantic.borderStrong
    val accentColor = if (isConnected) semantic.accent else semantic.textSecondary

    Canvas(modifier = modifier.size(width = width, height = height)) {
        val w = this.size.width
        val h = this.size.height

        // Laptop lid
        val lidLeft = w * 0.14f
        val lidTop = h * 0.10f
        val lidWidth = w * 0.72f
        val lidHeight = h * 0.60f
        drawRoundRect(
            color = chassisColor,
            topLeft = Offset(lidLeft, lidTop),
            size = Size(lidWidth, lidHeight),
            cornerRadius = CornerRadius(6.dp.toPx(), 6.dp.toPx())
        )
        drawRoundRect(
            color = borderColor,
            topLeft = Offset(lidLeft, lidTop),
            size = Size(lidWidth, lidHeight),
            cornerRadius = CornerRadius(6.dp.toPx(), 6.dp.toPx()),
            style = Stroke(width = 1.6.dp.toPx())
        )

        // Inner screen
        val bezel = 4.dp.toPx()
        drawRoundRect(
            color = screenColor,
            topLeft = Offset(lidLeft + bezel, lidTop + bezel),
            size = Size(lidWidth - bezel * 2, lidHeight - bezel * 2),
            cornerRadius = CornerRadius(3.dp.toPx(), 3.dp.toPx())
        )

        // Subtle Nexus geometric mark inside screen
        val cx = lidLeft + lidWidth * 0.5f
        val cy = lidTop + lidHeight * 0.5f
        val r = lidHeight * 0.18f
        val linkPath = Path().apply {
            moveTo(cx - r, cy + r * 0.35f)
            lineTo(cx - r * 0.2f, cy - r * 0.65f)
            lineTo(cx + r * 0.25f, cy + r * 0.55f)
            lineTo(cx + r, cy - r * 0.35f)
        }
        drawPath(
            path = linkPath,
            color = accentColor,
            style = Stroke(
                width = 2.2.dp.toPx(),
                cap = StrokeCap.Round,
                join = StrokeJoin.Round
            )
        )

        // Laptop base deck
        val baseTop = lidTop + lidHeight + 2.5.dp.toPx()
        val baseHeight = h * 0.12f
        val baseLeft = w * 0.06f
        val baseWidth = w * 0.88f
        drawRoundRect(
            color = chassisColor,
            topLeft = Offset(baseLeft, baseTop),
            size = Size(baseWidth, baseHeight),
            cornerRadius = CornerRadius(4.dp.toPx(), 4.dp.toPx())
        )
        drawRoundRect(
            color = borderColor,
            topLeft = Offset(baseLeft, baseTop),
            size = Size(baseWidth, baseHeight),
            cornerRadius = CornerRadius(4.dp.toPx(), 4.dp.toPx()),
            style = Stroke(width = 1.4.dp.toPx())
        )
    }
}
