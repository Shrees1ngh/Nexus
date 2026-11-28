package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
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
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.StatusBadge
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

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
            .padding(16.dp),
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
                        text = "Nearby Devices",
                        style = MaterialTheme.typography.headlineMedium,
                        modifier = Modifier.semantics { heading() }
                    )
                    Text(
                        text = if (state.isDiscovering) "Scanning local Wi-Fi via mDNS..." else "Discovery paused while in background.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                OutlinedButton(
                    onClick = onRefresh,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Refresh")
                }
            }
        }

        if (state.discoveredHosts.isEmpty()) {
            item {
                NexusCard {
                    Text(
                        text = "No Nexus Hosts Found Yet",
                        style = MaterialTheme.typography.titleMedium
                    )
                    Text(
                        text = "Make sure Nexus Desktop is running in LAN mode on the same Wi-Fi network, or pair manually using a QR code.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                    Button(
                        onClick = onOpenPairing,
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Pair via QR Code")
                    }
                }
            }
        } else {
            items(state.discoveredHosts, key = { it.key }) { host ->
                NexusCard {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = host.hostName,
                                style = MaterialTheme.typography.titleMedium
                            )
                            Text(
                                text = host.endpoints.firstOrNull() ?: "No LAN endpoint",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        when {
                            host.isRevoked -> StatusBadge(label = "Revoked", color = semantic.danger)
                            host.isPaired -> StatusBadge(label = "Paired", color = semantic.success)
                            else -> StatusBadge(label = "Unpaired", color = semantic.warning)
                        }
                    }

                    if (host.isPaired && !host.isRevoked && host.hostDeviceId != null) {
                        Button(
                            onClick = { onConnectPaired(host.hostDeviceId) },
                            modifier = Modifier.heightIn(min = 48.dp)
                        ) {
                            Text("Connect")
                        }
                    } else {
                        OutlinedButton(
                            onClick = onOpenPairing,
                            modifier = Modifier.heightIn(min = 48.dp)
                        ) {
                            Text(if (host.isRevoked) "Re-Pair via QR" else "Pair via QR")
                        }
                    }
                }
            }
        }
    }
}
