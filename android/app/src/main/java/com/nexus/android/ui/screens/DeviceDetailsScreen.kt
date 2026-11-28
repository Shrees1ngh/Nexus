package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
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
import com.nexus.android.ui.components.StatusBadge
import com.nexus.android.ui.state.HostStatusCategory
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun DeviceDetailsScreen(
    hostDeviceId: String,
    state: NexusUiState,
    onConnect: (String) -> Unit,
    onDisconnect: () -> Unit,
    onTogglePreferred: (String, Boolean) -> Unit,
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
                .padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            NexusCard {
                Text("Device No Longer Available", style = MaterialTheme.typography.titleMedium)
                Text(
                    "This host was removed from your trusted devices list.",
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                Button(onClick = onNavigateBack, modifier = Modifier.heightIn(min = 48.dp)) {
                    Text("Back to My Devices")
                }
            }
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
        HostStatusCategory.CONNECTING -> "Connecting" to MaterialTheme.colorScheme.primary
        HostStatusCategory.RECONNECTING -> "Reconnecting" to semantic.warning
        HostStatusCategory.TRUSTED_OFFLINE -> "Trusted • Offline" to MaterialTheme.colorScheme.onSurfaceVariant
        HostStatusCategory.REVOKED -> "Revoked" to semantic.danger
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        NexusCard {
            Text(text = host.hostName, style = MaterialTheme.typography.headlineMedium)
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                StatusBadge(label = badgeLabel, color = badgeColor)
                if (host.isPreferred) {
                    StatusBadge(label = "Preferred Auto-Connect Host", color = MaterialTheme.colorScheme.primary)
                }
            }
            if (host.statusCategory == HostStatusCategory.AUTHENTICATED_ACTIVE && state.lastRttMs != null) {
                Text(
                    text = "Live Latency: ${state.lastRttMs} ms",
                    style = MaterialTheme.typography.bodyMedium,
                    color = semantic.success
                )
            }
        }

        NexusCard {
            Text("Identity & Certificate Pin", style = MaterialTheme.typography.titleMedium)
            Text("Host Device ID", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(host.hostDeviceId, style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace)

            Text("Pinned TLS SHA-256", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(
                host.tlsCertSha256.chunked(4).joinToString(" "),
                style = MaterialTheme.typography.bodySmall,
                fontFamily = FontFamily.Monospace
            )

            Text("Paired At (UTC)", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(host.pairedAtUtc, style = MaterialTheme.typography.bodySmall)

            if (host.revokedAtUtc != null) {
                Text("Revoked At (UTC)", style = MaterialTheme.typography.bodySmall, color = semantic.danger)
                Text(host.revokedAtUtc, style = MaterialTheme.typography.bodySmall, color = semantic.danger)
            }
        }

        NexusCard {
            Text("Known Endpoints", style = MaterialTheme.typography.titleMedium)
            val allEndpoints = (host.discoveredEndpoints + host.endpoints).distinct()
            if (allEndpoints.isEmpty()) {
                Text("No saved endpoints.", style = MaterialTheme.typography.bodySmall)
            } else {
                allEndpoints.forEach { ep ->
                    Text(ep, style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace)
                }
            }
        }

        NexusCard {
            Text("Actions", style = MaterialTheme.typography.titleMedium)
            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                if (host.statusCategory == HostStatusCategory.AUTHENTICATED_ACTIVE ||
                    host.statusCategory == HostStatusCategory.CONNECTING ||
                    host.statusCategory == HostStatusCategory.RECONNECTING
                ) {
                    OutlinedButton(onClick = onDisconnect, modifier = Modifier.heightIn(min = 48.dp)) {
                        Text("Disconnect")
                    }
                } else {
                    Button(
                        enabled = host.statusCategory != HostStatusCategory.REVOKED,
                        onClick = { onConnect(host.hostDeviceId) },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Connect")
                    }
                }

                OutlinedButton(
                    enabled = host.statusCategory != HostStatusCategory.REVOKED,
                    onClick = { onTogglePreferred(host.hostDeviceId, !host.isPreferred) },
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text(if (host.isPreferred) "Unpin Preferred" else "Set as Preferred")
                }

                Button(
                    onClick = { showConfirmForget = true },
                    colors = ButtonDefaults.buttonColors(containerColor = semantic.danger),
                    modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                ) {
                    Text("Forget Device")
                }
            }
        }
    }
}
