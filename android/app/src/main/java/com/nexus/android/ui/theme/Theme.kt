package com.nexus.android.ui.theme

import android.app.Activity
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalView
import androidx.core.view.WindowCompat
import com.nexus.android.storage.ThemeMode

@Immutable
data class NexusSemanticColors(
    val success: Color,
    val warning: Color,
    val danger: Color,
    val cardBorder: Color,
    val cardBackground: Color,
    val inputBackground: Color
)

val LocalNexusSemanticColors = staticCompositionLocalOf {
    NexusSemanticColors(
        success = NexusSuccessDark,
        warning = NexusWarningDark,
        danger = NexusDangerDark,
        cardBorder = NexusDarkBorder,
        cardBackground = NexusDarkCard,
        inputBackground = NexusDarkInput
    )
}

private val DarkColorScheme = darkColorScheme(
    primary = NexusDarkAccent,
    onPrimary = Color(0xFF122849),
    primaryContainer = Color(0xFF292D34),
    onPrimaryContainer = NexusDarkTextPrimary,
    secondary = NexusDarkTextSecondary,
    onSecondary = NexusDarkBackground,
    secondaryContainer = Color(0xFF303238),
    onSecondaryContainer = NexusDarkTextPrimary,
    surfaceContainer = NexusDarkSurface,
    surfaceContainerHigh = NexusDarkCard,
    surfaceContainerHighest = NexusDarkCard,
    surfaceContainerLow = NexusDarkInput,
    surfaceContainerLowest = NexusDarkBackground,
    background = NexusDarkBackground,
    onBackground = NexusDarkTextPrimary,
    surface = NexusDarkSurface,
    onSurface = NexusDarkTextPrimary,
    surfaceVariant = NexusDarkCard,
    onSurfaceVariant = NexusDarkTextSecondary,
    outline = Color(0xFF92959C),
    outlineVariant = NexusDarkBorder,
    error = NexusDangerDark,
    onError = Color(0xFF411510)
)

private val LightColorScheme = lightColorScheme(
    primary = NexusLightAccent,
    onPrimary = Color.White,
    primaryContainer = Color(0xFFEDEEF1),
    onPrimaryContainer = Color(0xFF26282D),
    secondary = NexusLightTextSecondary,
    onSecondary = Color.White,
    secondaryContainer = Color(0xFFE8E9ED),
    onSecondaryContainer = Color(0xFF26282D),
    surfaceContainer = NexusLightSurface,
    surfaceContainerHigh = NexusLightInput,
    surfaceContainerHighest = NexusLightInput,
    surfaceContainerLow = NexusLightBackground,
    surfaceContainerLowest = NexusLightSurface,
    background = NexusLightBackground,
    onBackground = NexusLightTextPrimary,
    surface = NexusLightSurface,
    onSurface = NexusLightTextPrimary,
    surfaceVariant = NexusLightInput,
    onSurfaceVariant = NexusLightTextSecondary,
    outline = Color(0xFF767981),
    outlineVariant = NexusLightBorder,
    error = NexusDangerLight,
    onError = Color.White
)

@Composable
fun NexusTheme(
    themeMode: ThemeMode = ThemeMode.SYSTEM,
    content: @Composable () -> Unit
) {
    val darkTheme = when (themeMode) {
        ThemeMode.DARK -> true
        ThemeMode.LIGHT -> false
        ThemeMode.SYSTEM -> isSystemInDarkTheme()
    }

    val colorScheme = if (darkTheme) DarkColorScheme else LightColorScheme
    val semantic = if (darkTheme) {
        NexusSemanticColors(
            success = NexusSuccessDark,
            warning = NexusWarningDark,
            danger = NexusDangerDark,
            cardBorder = NexusDarkBorder,
            cardBackground = NexusDarkCard,
            inputBackground = NexusDarkInput
        )
    } else {
        NexusSemanticColors(
            success = NexusSuccessLight,
            warning = NexusWarningLight,
            danger = NexusDangerLight,
            cardBorder = NexusLightBorder,
            cardBackground = NexusLightCard,
            inputBackground = NexusLightInput
        )
    }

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

    CompositionLocalProvider(LocalNexusSemanticColors provides semantic) {
        MaterialTheme(
            colorScheme = colorScheme,
            typography = NexusTypography,
            content = content
        )
    }
}
