package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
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
import com.nexus.android.ui.components.NexusEmptyState
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.TrustedDeviceCard
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.TrustedHostUiItem
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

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
    val semantic = LocalNexusSemanticColors.current
    var pendingForgetHost by remember { mutableStateOf<TrustedHostUiItem?>(null) }

    // Hide revoked devices from normal selection.
    val visibleHosts = remember(state.trustedHosts) {
        state.trustedHosts.filter { it.revokedAtUtc == null }
    }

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
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(
                    text = "My devices",
                    style = MaterialTheme.typography.headlineMedium,
                    color = semantic.textPrimary,
                    modifier = Modifier.semantics { heading() }
                )
                Text(
                    text = "Windows PCs paired with this phone.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary
                )
            }
        }

        if (visibleHosts.isEmpty()) {
            item {
                NexusEmptyState(
                    icon = NexusIcons.Laptop,
                    title = "No paired PCs yet",
                    subtitle = "Pair with Nexus Desktop on your Windows PC by scanning its QR code on the same local Wi-Fi network.",
                    actionLabel = "Pair new device",
                    onAction = onOpenPairing
                )
            }
        } else {
            item {
                NexusPrimaryButton(
                    text = "Pair new device",
                    icon = NexusIcons.Qr,
                    onClick = onOpenPairing,
                    modifier = Modifier.fillMaxWidth()
                )
            }
            items(visibleHosts, key = { it.hostDeviceId }) { host ->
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
