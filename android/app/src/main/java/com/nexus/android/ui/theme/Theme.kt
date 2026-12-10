package com.nexus.android.ui.theme

import android.app.Activity
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.core.view.WindowCompat
import com.nexus.android.storage.ThemeMode

object NexusTokens {
    val ScreenHorizontalPadding: Dp = 18.dp
    val Space4: Dp = 4.dp
    val Space8: Dp = 8.dp
    val Space12: Dp = 12.dp
    val Space16: Dp = 16.dp
    val Space24: Dp = 24.dp

    val MainCardCornerRadius: Dp = 18.dp
    val SecondaryCardCornerRadius: Dp = 14.dp
    val ButtonCornerRadius: Dp = 10.dp
    val SearchCornerRadius: Dp = 12.dp
    val SmallCornerRadius: Dp = 8.dp

    val ButtonMinHeight: Dp = 48.dp
    val MinTouchTarget: Dp = 48.dp
    val NavIconSize: Dp = 22.dp
    val ActionIconSize: Dp = 20.dp
}

val NexusShapes = Shapes(
    extraSmall = RoundedCornerShape(NexusTokens.SmallCornerRadius),
    small = RoundedCornerShape(NexusTokens.ButtonCornerRadius),
    medium = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
    large = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
    extraLarge = RoundedCornerShape(20.dp)
)

@Immutable
data class NexusSemanticColors(
    val isDark: Boolean,
    val background: Color,
    val railBackground: Color,
    val cardBackground: Color,
    val secondarySurface: Color,
    val deviceSurface: Color,
    val hoverSurface: Color,
    val pressedSurface: Color,
    val selectedBackground: Color,
    val cardBorder: Color,
    val borderStrong: Color,
    val inputBackground: Color,
    val textPrimary: Color,
    val textSecondary: Color,
    val textMuted: Color,
    val accent: Color,
    val accentForeground: Color,
    val doodleStroke: Color,
    val doodleAccent: Color,
    val doodleBaseOpacity: Float,
    val success: Color,
    val successSurface: Color,
    val warning: Color,
    val warningSurface: Color,
    val danger: Color,
    val dangerSurface: Color,
    val info: Color,
    val infoSurface: Color,
    val offline: Color,
    val offlineSurface: Color
)

val DarkNexusSemanticColors = NexusSemanticColors(
    isDark = true,
    background = NexusDarkBackground,
    railBackground = NexusDarkRailBackground,
    cardBackground = NexusDarkCard,
    secondarySurface = NexusDarkSecondarySurface,
    deviceSurface = NexusDarkDeviceSurface,
    hoverSurface = NexusDarkHoverSurface,
    pressedSurface = NexusDarkPressedSurface,
    selectedBackground = NexusDarkSelectedBackground,
    cardBorder = NexusDarkBorder,
    borderStrong = NexusDarkBorderStrong,
    inputBackground = NexusDarkSecondarySurface,
    textPrimary = NexusDarkTextPrimary,
    textSecondary = NexusDarkTextSecondary,
    textMuted = NexusDarkTextMuted,
    accent = NexusDarkAccent,
    accentForeground = NexusDarkAccentForeground,
    doodleStroke = NexusDarkDoodleStroke,
    doodleAccent = NexusDarkDoodleAccent,
    doodleBaseOpacity = 0.11f,
    success = NexusSuccessDark,
    successSurface = NexusSuccessSurfaceDark,
    warning = NexusWarningDark,
    warningSurface = NexusWarningSurfaceDark,
    danger = NexusDangerDark,
    dangerSurface = NexusDangerSurfaceDark,
    info = NexusInfoDark,
    infoSurface = NexusInfoSurfaceDark,
    offline = NexusOfflineDark,
    offlineSurface = NexusOfflineSurfaceDark
)

val LightNexusSemanticColors = NexusSemanticColors(
    isDark = false,
    background = NexusLightBackground,
    railBackground = NexusLightRailBackground,
    cardBackground = NexusLightCard,
    secondarySurface = NexusLightSecondarySurface,
    deviceSurface = NexusLightDeviceSurface,
    hoverSurface = NexusLightHoverSurface,
    pressedSurface = NexusLightPressedSurface,
    selectedBackground = NexusLightSelectedBackground,
    cardBorder = NexusLightBorder,
    borderStrong = NexusLightBorderStrong,
    inputBackground = NexusLightSecondarySurface,
    textPrimary = NexusLightTextPrimary,
    textSecondary = NexusLightTextSecondary,
    textMuted = NexusLightTextMuted,
    accent = NexusLightAccent,
    accentForeground = NexusLightAccentForeground,
    doodleStroke = NexusLightDoodleStroke,
    doodleAccent = NexusLightDoodleAccent,
    doodleBaseOpacity = 0.09f,
    success = NexusSuccessLight,
    successSurface = NexusSuccessSurfaceLight,
    warning = NexusWarningLight,
    warningSurface = NexusWarningSurfaceLight,
    danger = NexusDangerLight,
    dangerSurface = NexusDangerSurfaceLight,
    info = NexusInfoLight,
    infoSurface = NexusInfoSurfaceLight,
    offline = NexusOfflineLight,
    offlineSurface = NexusOfflineSurfaceLight
)

val LocalNexusSemanticColors = staticCompositionLocalOf { DarkNexusSemanticColors }

private val DarkColorScheme = darkColorScheme(
    primary = NexusDarkAccent,
    onPrimary = NexusDarkAccentForeground,
    primaryContainer = NexusDarkSelectedBackground,
    onPrimaryContainer = NexusDarkAccent,
    secondary = NexusDarkTextSecondary,
    onSecondary = NexusDarkBackground,
    secondaryContainer = NexusDarkDeviceSurface,
    onSecondaryContainer = NexusDarkTextPrimary,
    surfaceContainer = NexusDarkCard,
    surfaceContainerHigh = NexusDarkDeviceSurface,
    surfaceContainerHighest = NexusDarkHoverSurface,
    surfaceContainerLow = NexusDarkSecondarySurface,
    surfaceContainerLowest = NexusDarkBackground,
    background = NexusDarkBackground,
    onBackground = NexusDarkTextPrimary,
    surface = NexusDarkCard,
    onSurface = NexusDarkTextPrimary,
    surfaceVariant = NexusDarkDeviceSurface,
    onSurfaceVariant = NexusDarkTextSecondary,
    outline = NexusDarkBorderStrong,
    outlineVariant = NexusDarkBorder,
    error = NexusDangerDark,
    onError = NexusDarkAccentForeground,
    errorContainer = NexusDangerSurfaceDark,
    onErrorContainer = NexusDangerDark
)

private val LightColorScheme = lightColorScheme(
    primary = NexusLightAccent,
    onPrimary = NexusLightAccentForeground,
    primaryContainer = NexusLightSelectedBackground,
    onPrimaryContainer = NexusLightAccent,
    secondary = NexusLightTextSecondary,
    onSecondary = Color.White,
    secondaryContainer = NexusLightDeviceSurface,
    onSecondaryContainer = NexusLightTextPrimary,
    surfaceContainer = NexusLightCard,
    surfaceContainerHigh = NexusLightSecondarySurface,
    surfaceContainerHighest = NexusLightDeviceSurface,
    surfaceContainerLow = NexusLightBackground,
    surfaceContainerLowest = NexusLightCard,
    background = NexusLightBackground,
    onBackground = NexusLightTextPrimary,
    surface = NexusLightCard,
    onSurface = NexusLightTextPrimary,
    surfaceVariant = NexusLightDeviceSurface,
    onSurfaceVariant = NexusLightTextSecondary,
    outline = NexusLightBorderStrong,
    outlineVariant = NexusLightBorder,
    error = NexusDangerLight,
    onError = Color.White,
    errorContainer = NexusDangerSurfaceLight,
    onErrorContainer = NexusDangerLight
)

@Composable
fun NexusTheme(
    themeMode: ThemeMode = ThemeMode.SYSTEM,
    reducedMotion: Boolean = false,
    content: @Composable () -> Unit
) {
    val darkTheme = when (themeMode) {
        ThemeMode.DARK -> true
        ThemeMode.LIGHT -> false
        ThemeMode.SYSTEM -> isSystemInDarkTheme()
    }
    val systemDisabled = rememberSystemAnimationsDisabled()
    val effectiveReducedMotion = reducedMotion || systemDisabled

    val colorScheme = if (darkTheme) DarkColorScheme else LightColorScheme
    val semantic = if (darkTheme) DarkNexusSemanticColors else LightNexusSemanticColors

    val view = LocalView.current
    if (!view.isInEditMode) {
        SideEffect {
            val window = (view.context as? Activity)?.window
            if (window != null) {
                WindowCompat.getInsetsController(window, view).apply {
                    isAppearanceLightStatusBars = !darkTheme
                    isAppearanceLightNavigationBars = !darkTheme
                }
            }
        }
    }

    CompositionLocalProvider(
        LocalNexusSemanticColors provides semantic,
        LocalNexusReducedMotion provides effectiveReducedMotion
    ) {
        MaterialTheme(
            colorScheme = colorScheme,
            typography = NexusTypography,
            shapes = NexusShapes,
            content = content
        )
    }
}
