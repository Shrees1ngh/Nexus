package com.nexus.android.ui.components

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.width
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.state.HostStatusCategory
import com.nexus.android.ui.state.TrustedHostUiItem
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons

@Composable
fun TrustedDeviceCard(
    host: TrustedHostUiItem,
    onConnect: () -> Unit,
    onDisconnect: () -> Unit,
    onTogglePreferred: () -> Unit,
    onOpenDetails: () -> Unit,
    onRequestForget: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    var menuExpanded by remember { mutableStateOf(false) }

    val (statusLabel, statusColor) = when (host.statusCategory) {
        HostStatusCategory.AUTHENTICATED_ACTIVE -> "Connected" to semantic.success
        HostStatusCategory.CONNECTING -> "Connecting" to semantic.accent
        HostStatusCategory.RECONNECTING -> "Reconnecting" to semantic.warning
        HostStatusCategory.TRUSTED_OFFLINE -> "Offline" to semantic.offline
        HostStatusCategory.REVOKED -> "Revoked" to semantic.danger
    }

    NexusCard(modifier = modifier) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            WindowsPcIllustration(
                isConnected = host.statusCategory == HostStatusCategory.AUTHENTICATED_ACTIVE,
                width = 56.dp,
                height = 44.dp
            )
            Column(
                modifier = Modifier.weight(1f),
                verticalArrangement = Arrangement.spacedBy(4.dp)
            ) {
                Text(
                    text = host.hostName,
                    style = MaterialTheme.typography.titleMedium,
                    color = semantic.textPrimary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Row(
                    horizontalArrangement = Arrangement.spacedBy(10.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    NexusStatusIndicator(
                        label = statusLabel,
                        color = statusColor,
                        modifier = Modifier.testTag("host_status_badge_${host.hostDeviceId}")
                    )
                    if (host.isPreferred) {
                        Text(
                            text = "Preferred",
                            style = MaterialTheme.typography.labelMedium,
                            color = semantic.accent
                        )
                    }
                }
            }

            Box {
                IconButton(onClick = { menuExpanded = true }) {
                    Icon(
                        imageVector = NexusIcons.More,
                        contentDescription = "More options for ${host.hostName}",
                        tint = semantic.textSecondary
                    )
                }
                DropdownMenu(
                    expanded = menuExpanded,
                    onDismissRequest = { menuExpanded = false },
                    containerColor = semantic.cardBackground
                ) {
                    DropdownMenuItem(
                        text = {
                            Text(
                                if (host.isPreferred) "Unpin preferred PC" else "Set as preferred PC",
                                color = semantic.textPrimary
                            )
                        },
                        enabled = host.statusCategory != HostStatusCategory.REVOKED,
                        onClick = {
                            menuExpanded = false
                            onTogglePreferred()
                        }
                    )
                    DropdownMenuItem(
                        text = { Text("Device details", color = semantic.textPrimary) },
                        onClick = {
                            menuExpanded = false
                            onOpenDetails()
                        }
                    )
                    DropdownMenuItem(
                        text = { Text("Remove device", color = semantic.danger) },
                        onClick = {
                            menuExpanded = false
                            onRequestForget()
                        }
                    )
                }
            }
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            when (host.statusCategory) {
                HostStatusCategory.AUTHENTICATED_ACTIVE,
                HostStatusCategory.CONNECTING,
                HostStatusCategory.RECONNECTING -> {
                    NexusSecondaryButton(
                        text = "Disconnect",
                        onClick = onDisconnect,
                        modifier = Modifier.weight(1f)
                    )
                }
                HostStatusCategory.TRUSTED_OFFLINE -> {
                    NexusPrimaryButton(
                        text = "Connect",
                        onClick = onConnect,
                        modifier = Modifier
                            .weight(1f)
                            .testTag("host_connect_button_${host.hostDeviceId}")
                    )
                }
                HostStatusCategory.REVOKED -> {
                    NexusSecondaryButton(
                        text = "Revoked",
                        onClick = onConnect,
                        enabled = false,
                        modifier = Modifier
                            .weight(1f)
                            .testTag("host_connect_button_${host.hostDeviceId}")
                    )
                }
            }
            Spacer(Modifier.width(0.dp))
            NexusSecondaryButton(
                text = "Details",
                onClick = onOpenDetails
            )
        }
    }
}

@Composable
fun ConfirmForgetHostDialog(
    hostName: String,
    onConfirm: () -> Unit,
    onDismiss: () -> Unit
) {
    NexusConfirmDialog(
        title = "Remove \"$hostName\"?",
        message = "This removes the saved trust record for $hostName from this phone. You will need to scan a new QR code to pair again.",
        confirmLabel = "Remove Device",
        onConfirm = onConfirm,
        onDismiss = onDismiss,
        isDestructive = true
    )
}
