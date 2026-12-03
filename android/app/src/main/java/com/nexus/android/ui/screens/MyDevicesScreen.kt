package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.OutlinedButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.components.ConfirmForgetHostDialog
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.TrustedDeviceCard
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.TrustedHostUiItem

@Composable
fun MyDevicesScreen(
    state: NexusUiState,
    onConnect: (String) -> Unit,
    onDisconnect: () -> Unit,
    onTogglePreferred: (TrustedHostUiItem) -> Unit,
    onOpenDetails: (String) -> Unit,
    onForgetHost: (String) -> Unit,
    onOpenPairing: () -> Unit,
    modifier: Modifier = Modifier
) {
    var pendingForgetHost by remember { mutableStateOf<TrustedHostUiItem?>(null) }

    pendingForgetHost?.let { host ->
        ConfirmForgetHostDialog(
            hostName = host.hostName,
            onConfirm = {
                pendingForgetHost = null
                onForgetHost(host.hostDeviceId)
            },
            onDismiss = { pendingForgetHost = null }
        )
    }

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(
                    text = "My Devices",
                    style = MaterialTheme.typography.headlineMedium,
                    modifier = Modifier.semantics { heading() }
                )
                Text(
                    text = "Windows PCs paired with this phone.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }

        if (state.trustedHosts.isEmpty()) {
            item {
                NexusCard {
                    Text(
                        text = "No Paired Devices Yet",
                        style = MaterialTheme.typography.titleMedium
                    )
                    Text(
                        text = "Pair with Nexus Desktop on your Windows PC by scanning its QR code on the same local Wi-Fi network.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                    Button(
                        onClick = onOpenPairing,
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Pair New Device")
                    }
                }
            }
        } else {
            item {
                OutlinedButton(onClick = onOpenPairing, modifier = Modifier.heightIn(min = 48.dp)) {
                    Text("Pair another PC")
                }
            }
            items(state.trustedHosts, key = { it.hostDeviceId }) { host ->
                TrustedDeviceCard(
                    host = host,
                    onConnect = { onConnect(host.hostDeviceId) },
                    onDisconnect = onDisconnect,
                    onTogglePreferred = { onTogglePreferred(host) },
                    onOpenDetails = { onOpenDetails(host.hostDeviceId) },
                    onRequestForget = { pendingForgetHost = host }
                )
            }
        }
    }
}
