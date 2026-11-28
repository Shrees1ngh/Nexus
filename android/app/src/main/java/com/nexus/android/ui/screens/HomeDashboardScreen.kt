package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.ui.components.MetricCard
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.PlaceholderFeatureCard
import com.nexus.android.ui.components.StatusBadge
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun HomeDashboardScreen(
    state: NexusUiState,
    onConnectPreferred: () -> Unit,
    onDisconnect: () -> Unit,
    onOpenPairing: () -> Unit,
    onOpenNearby: () -> Unit,
    onOpenDevices: () -> Unit,
    onOpenDiagnostics: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val statusColor = when (state.connectionState) {
        ConnectionState.PairedReady -> semantic.success
        ConnectionState.Reconnecting,
        ConnectionState.Discovering,
        ConnectionState.Connecting,
        ConnectionState.PinningVerified,
        ConnectionState.Authenticating -> MaterialTheme.colorScheme.primary
        ConnectionState.Revoked,
        ConnectionState.Failed -> semantic.danger
        ConnectionState.Disconnected -> MaterialTheme.colorScheme.onSurfaceVariant
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Text(
            text = "Nexus",
            style = MaterialTheme.typography.headlineMedium,
            modifier = Modifier.semantics { heading() }
        )

        if (state.storageError != null) {
            NexusCard {
                Text(
                    text = "Storage Warning",
                    style = MaterialTheme.typography.titleSmall,
                    color = semantic.danger
                )
                Text(
                    text = state.storageError,
                    style = MaterialTheme.typography.bodySmall
                )
            }
        }

        // Active Connection Hero Card
        NexusCard {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "Windows Link",
                    style = MaterialTheme.typography.titleMedium
                )
                StatusBadge(label = state.friendlyStatusTitle, color = statusColor)
            }
            Text(
                text = state.friendlyStatusSubtitle,
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            if (state.activeHostName != null) {
                Text(
                    text = "Host: ${state.activeHostName}" +
                        (state.activeEndpoint?.let { " • $it" } ?: ""),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
            if (state.lastRttMs != null) {
                Text(
                    text = "Measured Latency: ${state.lastRttMs} ms",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.success
                )
            }
            Text(
                text = if (state.isBackgroundServiceRunning) {
                    "Mode: Background Service Active"
                } else if (state.backgroundConnectivityEnabled) {
                    "Mode: Background Enabled (Service Standby)"
                } else {
                    "Mode: Foreground Only"
                },
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )

            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                val isConnectedOrBusy = state.connectionState != ConnectionState.Disconnected &&
                    state.connectionState != ConnectionState.Failed &&
                    state.connectionState != ConnectionState.Revoked

                if (isConnectedOrBusy) {
                    OutlinedButton(
                        onClick = onDisconnect,
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Disconnect")
                    }
                } else if (state.preferredHostDeviceId != null) {
                    Button(
                        onClick = onConnectPreferred,
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Connect to ${state.preferredHostName ?: "Preferred PC"}")
                    }
                } else {
                    Button(
                        onClick = onOpenPairing,
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Pair New PC")
                    }
                }

                OutlinedButton(
                    onClick = onOpenNearby,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Nearby (${state.discoveredHosts.size})")
                }
            }
        }

        // Metrics Row
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            MetricCard(
                title = "Trusted PCs",
                value = state.trustedHosts.size.toString(),
                modifier = Modifier.weight(1f)
            )
            MetricCard(
                title = "Discovery",
                value = if (state.isDiscovering) "Scanning" else "Paused",
                valueColor = if (state.isDiscovering) semantic.success else MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.weight(1f)
            )
            MetricCard(
                title = "Auto-Connect",
                value = if (state.autoConnectEnabled) "On" else "Off",
                valueColor = if (state.autoConnectEnabled) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.weight(1f)
            )
        }

        // Quick Actions
        NexusCard {
            Text(
                text = "Quick Actions",
                style = MaterialTheme.typography.titleMedium
            )
            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Button(
                    onClick = onOpenPairing,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Scan QR Code")
                }
                OutlinedButton(
                    onClick = onOpenDevices,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("My Devices")
                }
                OutlinedButton(
                    onClick = onOpenDiagnostics,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Diagnostics")
                }
            }
        }

        // Future features (explicitly disabled placeholders)
        Text(
            text = "Upcoming Continuity Features",
            style = MaterialTheme.typography.titleSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.semantics { heading() }
        )
        PlaceholderFeatureCard(
            title = "File Transfer",
            description = "Encrypted local file sharing with Windows is not yet enabled."
        )
        PlaceholderFeatureCard(
            title = "Clipboard Sync",
            description = "Cross-device clipboard handoff is planned for a future release."
        )
        PlaceholderFeatureCard(
            title = "Notifications",
            description = "Phone-to-PC notification mirroring is planned for a future release."
        )
    }
}
