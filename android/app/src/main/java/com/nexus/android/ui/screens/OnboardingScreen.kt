package com.nexus.android.ui.screens

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.WindowsPcIllustration
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

/**
 * Dedicated full-screen onboarding experience shown outside the main bottom navigation
 * only when no paired devices exist and onboarding has not been dismissed.
 */
@Composable
fun OnboardingScreen(
    onPairWithPc: () -> Unit,
    onContinueWithoutPairing: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val haptics = LocalHapticFeedback.current

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 24.dp, vertical = 28.dp),
        verticalArrangement = Arrangement.SpaceBetween,
        horizontalAlignment = Alignment.CenterHorizontally
    ) {
        Spacer(Modifier.height(16.dp))

        Column(
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            WindowsPcIllustration(
                isConnected = true,
                width = 112.dp,
                height = 84.dp
            )

            Text(
                text = "Nexus",
                style = MaterialTheme.typography.headlineLarge,
                color = semantic.textPrimary
            )
            Text(
                text = "Your phone and PC, connected.",
                style = MaterialTheme.typography.titleMedium,
                color = semantic.accent,
                textAlign = TextAlign.Center
            )
            Text(
                text = "Share files, sync your clipboard, and mirror notifications over local Wi-Fi without cloud accounts.",
                style = MaterialTheme.typography.bodyMedium,
                color = semantic.textSecondary,
                textAlign = TextAlign.Center,
                modifier = Modifier.padding(horizontal = 8.dp)
            )
        }

        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(vertical = 24.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp)
        ) {
            OnboardingHighlightRow(
                icon = NexusIcons.Shield,
                title = "Local-first & private",
                detail = "Verified by QR code and encrypted directly between your devices."
            )
            OnboardingHighlightRow(
                icon = NexusIcons.Bell,
                title = "Permissions when needed",
                detail = "Camera and notification access are only requested when you use them."
            )
        }

        Column(
            modifier = Modifier.fillMaxWidth(),
            verticalArrangement = Arrangement.spacedBy(10.dp),
            horizontalAlignment = Alignment.CenterHorizontally
        ) {
            NexusPrimaryButton(
                text = "Pair with Windows PC",
                icon = NexusIcons.Qr,
                onClick = {
                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                    onPairWithPc()
                },
                modifier = Modifier.fillMaxWidth()
            )
            TextButton(onClick = onContinueWithoutPairing) {
                Text(
                    text = "Explore app first",
                    style = MaterialTheme.typography.labelLarge,
                    color = semantic.textSecondary
                )
            }
        }
    }
}

@Composable
private fun OnboardingHighlightRow(
    icon: ImageVector,
    title: String,
    detail: String
) {
    val semantic = LocalNexusSemanticColors.current
    Row(
        modifier = Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.Top,
        horizontalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Box(
            modifier = Modifier
                .size(40.dp)
                .clip(RoundedCornerShape(NexusTokens.ButtonCornerRadius))
                .background(semantic.cardBackground),
            contentAlignment = Alignment.Center
        ) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = semantic.accent,
                modifier = Modifier.size(20.dp)
            )
        }
        Column(
            modifier = Modifier.weight(1f),
            verticalArrangement = Arrangement.spacedBy(2.dp)
        ) {
            Text(
                text = title,
                style = MaterialTheme.typography.titleSmall,
                color = semantic.textPrimary
            )
            Text(
                text = detail,
                style = MaterialTheme.typography.bodySmall,
                color = semantic.textSecondary
            )
        }
    }
}
