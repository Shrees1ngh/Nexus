package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.components.ConfirmForgetHostDialog
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusEmptyState
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusSettingsRow
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.components.NexusSwitch
import com.nexus.android.ui.state.HostStatusCategory
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun DeviceDetailsScreen(
    hostDeviceId: String,
    state: NexusUiState,
    onConnect: (String) -> Unit,
    onDisconnect: () -> Unit,
    onTogglePreferred: (String, Boolean) -> Unit,
    onDeviceTelemetryChanged: (String, Boolean) -> Unit = { _, _ -> },
    onMediaControlsChanged: (String, Boolean) -> Unit = { _, _ -> },
    onDeviceControlsChanged: (String, Boolean) -> Unit = { _, _ -> },
    onFindPhoneChanged: (String, Boolean) -> Unit = { _, _ -> },
    onForgetHost: (String) -> Unit,
    onNavigateBack: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val host = state.trustedHosts.firstOrNull { it.hostDeviceId == hostDeviceId }
    var showConfirmForget by remember { mutableStateOf(false) }

    if (host == null) {
        Column(
            modifier = modifier
                .fillMaxSize()
                .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16)
        ) {
            NexusEmptyState(
                icon = NexusIcons.Laptop,
                title = "Device no longer available",
                subtitle = "This PC was removed from your trusted devices list.",
                actionLabel = "Back to My devices",
                onAction = onNavigateBack
            )
        }
        return
    }

    if (showConfirmForget) {
        ConfirmForgetHostDialog(
            hostName = host.hostName,
            onConfirm = {
                showConfirmForget = false
                onForgetHost(host.hostDeviceId)
                onNavigateBack()
            },
            onDismiss = { showConfirmForget = false }
        )
    }

    val (badgeLabel, badgeColor) = when (host.statusCategory) {
        HostStatusCategory.AUTHENTICATED_ACTIVE -> "Connected" to semantic.success
        HostStatusCategory.CONNECTING -> "Connecting" to semantic.accent
        HostStatusCategory.RECONNECTING -> "Reconnecting" to semantic.warning
        HostStatusCategory.TRUSTED_OFFLINE -> "Offline" to semantic.offline
        HostStatusCategory.REVOKED -> "Revoked" to semantic.danger
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        NexusCard {
            Text(text = host.hostName, style = MaterialTheme.typography.headlineMedium, color = semantic.textPrimary)
            FlowRow(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                NexusStatusIndicator(label = badgeLabel, color = badgeColor)
                if (host.isPreferred) {
                    Text(
                        text = "Preferred auto-connect PC",
                        style = MaterialTheme.typography.labelMedium,
                        color = semantic.accent
                    )
                }
            }
            if (host.statusCategory == HostStatusCategory.AUTHENTICATED_ACTIVE && state.lastRttMs != null) {
                Text(
                    text = "Latency: ${state.lastRttMs} ms",
                    style = MaterialTheme.typography.bodyMedium,
                    color = semantic.success
                )
            }
        }

        NexusCard {
            Text("Identity & certificate pin", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            Text("Host device ID", style = MaterialTheme.typography.bodySmall, color = semantic.textMuted)
            Text(host.hostDeviceId, style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = semantic.textSecondary)

            Text("Pinned TLS SHA-256", style = MaterialTheme.typography.bodySmall, color = semantic.textMuted)
            Text(
                host.tlsCertSha256.chunked(4).joinToString(" "),
                style = MaterialTheme.typography.bodySmall,
                fontFamily = FontFamily.Monospace,
                color = semantic.textSecondary
            )

            Text("Paired at (UTC)", style = MaterialTheme.typography.bodySmall, color = semantic.textMuted)
            Text(host.pairedAtUtc, style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)

            if (host.revokedAtUtc != null) {
                Text("Revoked at (UTC)", style = MaterialTheme.typography.bodySmall, color = semantic.danger)
                Text(host.revokedAtUtc, style = MaterialTheme.typography.bodySmall, color = semantic.danger)
            }
        }

        NexusCard {
            Text("Known endpoints", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            val allEndpoints = (host.discoveredEndpoints + host.endpoints).distinct()
            if (allEndpoints.isEmpty()) {
                Text("No saved endpoints.", style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)
            } else {
                allEndpoints.forEach { ep ->
                    Text(ep, style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = semantic.textSecondary)
                }
            }
        }

        val isTelemetryEnabled = state.deviceTelemetryEnabledByHostId[host.hostDeviceId] ?: true
        val isMediaEnabled = state.mediaControlsEnabledByHostId[host.hostDeviceId] ?: false
        val isControlsEnabled = state.deviceControlsEnabledByHostId[host.hostDeviceId] ?: false
        val isFindPhoneEnabled = state.findPhoneEnabledByHostId[host.hostDeviceId] ?: true
        NexusCard {
            Text("Privacy & sharing", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            NexusSettingsRow(
                title = "Share battery & device status",
                subtitle = if (isTelemetryEnabled) {
                    "Shares battery %, charging state, and Android OS version with ${host.hostName} over LAN."
                } else {
                    "Off for ${host.hostName}. No battery or device details are sent."
                },
                trailingContent = {
                    NexusSwitch(
                        checked = isTelemetryEnabled,
                        enabled = host.statusCategory != HostStatusCategory.REVOKED,
                        onCheckedChange = { enabled -> onDeviceTelemetryChanged(host.hostDeviceId, enabled) }
                    )
                }
            )
            androidx.compose.material3.HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Share media controls",
                subtitle = when {
                    !isMediaEnabled -> "Off by default. Allow ${host.hostName} to view and control playing phone media."
                    !state.mediaControlsState.permissionGranted -> "Requires Notification access in Settings -> Permissions."
                    else -> "Enabled for ${host.hostName}. Lets Windows control playback over encrypted LAN."
                },
                trailingContent = {
                    NexusSwitch(
                        checked = isMediaEnabled,
                        enabled = host.statusCategory != HostStatusCategory.REVOKED,
                        onCheckedChange = { enabled -> onMediaControlsChanged(host.hostDeviceId, enabled) }
                    )
                }
            )
            androidx.compose.material3.HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Share phone controls",
                subtitle = if (isControlsEnabled) {
                    "Enabled for ${host.hostName}. Lets Windows adjust permitted volume, brightness, DND, torch, and ring mode."
                } else {
                    "Off by default. Allow ${host.hostName} to view and adjust phone controls."
                },
                trailingContent = {
                    NexusSwitch(
                        checked = isControlsEnabled,
                        enabled = host.statusCategory != HostStatusCategory.REVOKED,
                        onCheckedChange = { enabled -> onDeviceControlsChanged(host.hostDeviceId, enabled) }
                    )
                }
            )
            androidx.compose.material3.HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Allow Find My Phone",
                subtitle = if (isFindPhoneEnabled) {
                    "Allows ${host.hostName} to ring this phone at alarm volume even on silent."
                } else {
                    "Off for ${host.hostName}. Remote ring commands are blocked."
                },
                trailingContent = {
                    NexusSwitch(
                        checked = isFindPhoneEnabled,
                        enabled = host.statusCategory != HostStatusCategory.REVOKED,
                        onCheckedChange = { enabled -> onFindPhoneChanged(host.hostDeviceId, enabled) }
                    )
                }
            )
        }

        NexusCard {
            Text("Actions", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.fillMaxWidth()
            ) {
                if (host.statusCategory == HostStatusCategory.AUTHENTICATED_ACTIVE ||
                    host.statusCategory == HostStatusCategory.CONNECTING ||
                    host.statusCategory == HostStatusCategory.RECONNECTING
                ) {
                    NexusSecondaryButton(text = "Disconnect", onClick = onDisconnect)
                } else if (host.statusCategory == HostStatusCategory.TRUSTED_OFFLINE) {
                    NexusPrimaryButton(text = "Connect", onClick = { onConnect(host.hostDeviceId) })
                }

                if (host.statusCategory != HostStatusCategory.REVOKED) {
                    NexusSecondaryButton(
                        text = if (host.isPreferred) "Unpin preferred" else "Set as preferred",
                        onClick = { onTogglePreferred(host.hostDeviceId, !host.isPreferred) }
                    )
                }

                NexusSecondaryButton(
                    text = "Remove device",
                    isDanger = true,
                    onClick = { showConfirmForget = true }
                )
            }
        }
    }
}
