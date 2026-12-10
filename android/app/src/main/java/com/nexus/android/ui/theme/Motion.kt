package com.nexus.android.ui.theme

import android.provider.Settings
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.core.CubicBezierEasing
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.interaction.InteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.ReadOnlyComposable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.composed
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalContext

/**
 * Centralized motion system for Nexus Android.
 * Respects both the in-app Reduced Motion preference and Android system animation settings.
 */
object NexusMotion {
    const val PRESS_MS = 120
    const val SELECTION_MS = 210
    const val PAGE_MS = 220
    const val EXPAND_MS = 240
    const val DIALOG_MS = 220
    const val SHEET_MS = 270
    const val SUCCESS_MS = 400

    val StandardEasing = CubicBezierEasing(0.2f, 0.0f, 0.0f, 1.0f)

    fun <T> pressSpec(reducedMotion: Boolean) = tween<T>(
        durationMillis = if (reducedMotion) 0 else PRESS_MS,
        easing = StandardEasing
    )

    fun <T> selectionSpec(reducedMotion: Boolean) = tween<T>(
        durationMillis = if (reducedMotion) 0 else SELECTION_MS,
        easing = StandardEasing
    )

    fun <T> colorSpec(reducedMotion: Boolean) = tween<T>(
        durationMillis = if (reducedMotion) 0 else SELECTION_MS,
        easing = StandardEasing
    )

    fun <T> progressSpec(reducedMotion: Boolean) = tween<T>(
        durationMillis = if (reducedMotion) 0 else SELECTION_MS,
        easing = StandardEasing
    )

    fun indicatorSpring(reducedMotion: Boolean) = if (reducedMotion) {
        spring<Float>(stiffness = Spring.StiffnessHigh)
    } else {
        spring<Float>(dampingRatio = Spring.DampingRatioNoBouncy, stiffness = Spring.StiffnessMediumLow)
    }

    fun pageEnter(reducedMotion: Boolean): EnterTransition = if (reducedMotion) {
        EnterTransition.None
    } else {
        fadeIn(tween(PAGE_MS, easing = StandardEasing)) +
            slideInVertically(tween(PAGE_MS, easing = StandardEasing)) { it / 28 }
    }

    fun pageExit(reducedMotion: Boolean): ExitTransition = if (reducedMotion) {
        ExitTransition.None
    } else {
        fadeOut(tween(140, easing = StandardEasing))
    }

    fun expandEnter(reducedMotion: Boolean): EnterTransition = if (reducedMotion) {
        EnterTransition.None
    } else {
        fadeIn(tween(EXPAND_MS, easing = StandardEasing)) +
            expandVertically(tween(EXPAND_MS, easing = StandardEasing))
    }

    fun expandExit(reducedMotion: Boolean): ExitTransition = if (reducedMotion) {
        ExitTransition.None
    } else {
        fadeOut(tween(160, easing = StandardEasing)) +
            shrinkVertically(tween(EXPAND_MS, easing = StandardEasing))
    }
}

val LocalNexusReducedMotion = staticCompositionLocalOf { false }

@Composable
@ReadOnlyComposable
fun isReducedMotionActive(): Boolean = LocalNexusReducedMotion.current

@Composable
fun rememberSystemAnimationsDisabled(): Boolean {
    val context = LocalContext.current
    return remember(context) {
        runCatching {
            Settings.Global.getFloat(context.contentResolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f) <= 0f
        }.getOrDefault(false)
    }
}

/**
 * Applies a subtle 0.97x press scale microinteraction when enabled and motion is not reduced.
 */
fun Modifier.nexusPressScale(
    interactionSource: InteractionSource,
    enabled: Boolean = true,
    pressedScale: Float = 0.97f
): Modifier = composed {
    val reduced = isReducedMotionActive()
    val isPressed by interactionSource.collectIsPressedAsState()
    val target = if (enabled && !reduced && isPressed) pressedScale else 1f
    val scale by animateFloatAsState(
        targetValue = target,
        animationSpec = NexusMotion.pressSpec(reduced),
        label = "PressScale"
    )
    if (scale == 1f) this else this.graphicsLayer {
        scaleX = scale
        scaleY = scale
    }
}

@Composable
fun NexusExpandableSection(
    visible: Boolean,
    modifier: Modifier = Modifier,
    content: @Composable () -> Unit
) {
    val reduced = isReducedMotionActive()
    AnimatedVisibility(
        visible = visible,
        modifier = modifier,
        enter = NexusMotion.expandEnter(reduced),
        exit = NexusMotion.expandExit(reduced)
    ) {
        content()
    }
}
