package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusEmptyState
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

@Composable
fun NearbyDiscoveryScreen(
    state: NexusUiState,
    onRefresh: () -> Unit,
    onConnectPaired: (String) -> Unit,
    onOpenPairing: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = "Nearby PCs",
                        style = MaterialTheme.typography.headlineMedium,
                        color = semantic.textPrimary,
                        modifier = Modifier.semantics { heading() }
                    )
                    Text(
                        text = if (state.isDiscovering) "Scanning local Wi-Fi..." else "Discovery paused in background.",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                }
                NexusSecondaryButton(
                    text = "Refresh",
                    icon = NexusIcons.Refresh,
                    onClick = onRefresh
                )
            }
        }

        if (state.discoveredHosts.isEmpty()) {
            item {
                NexusEmptyState(
                    icon = NexusIcons.Wifi,
                    title = "No Nexus PCs found yet",
                    subtitle = "Make sure Nexus Desktop is running on the same Wi-Fi network, or pair manually using a QR code.",
                    actionLabel = "Pair via QR code",
                    onAction = onOpenPairing
                )
            }
        } else {
            items(state.discoveredHosts, key = { it.key }) { host ->
                NexusCard {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Text(
                                text = host.hostName,
                                style = MaterialTheme.typography.titleMedium,
                                color = semantic.textPrimary
                            )
                            NexusStatusIndicator(
                                label = when {
                                    host.isRevoked -> "Revoked"
                                    host.isPaired -> "Trusted"
                                    else -> "Not paired"
                                },
                                color = when {
                                    host.isRevoked -> semantic.danger
                                    host.isPaired -> semantic.success
                                    else -> semantic.textMuted
                                }
                            )
                        }
                        if (host.isPaired && !host.isRevoked && host.hostDeviceId != null) {
                            NexusPrimaryButton(
                                text = "Connect",
                                onClick = { onConnectPaired(host.hostDeviceId) }
                            )
                        } else if (!host.isRevoked) {
                            NexusSecondaryButton(
                                text = "Pair",
                                icon = NexusIcons.Qr,
                                onClick = onOpenPairing
                            )
                        }
                    }
                }
            }
        }
    }
}
