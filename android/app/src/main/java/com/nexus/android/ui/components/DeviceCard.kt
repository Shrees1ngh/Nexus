package com.nexus.android.ui.components

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.state.HostStatusCategory
import com.nexus.android.ui.state.TrustedHostUiItem
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@OptIn(ExperimentalLayoutApi::class)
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
    val (badgeLabel, badgeColor) = when (host.statusCategory) {
        HostStatusCategory.AUTHENTICATED_ACTIVE -> "Connected" to semantic.success
        HostStatusCategory.CONNECTING -> "Connecting" to MaterialTheme.colorScheme.primary
        HostStatusCategory.RECONNECTING -> "Reconnecting" to semantic.warning
        HostStatusCategory.TRUSTED_OFFLINE -> "Trusted • Offline" to MaterialTheme.colorScheme.onSurfaceVariant
        HostStatusCategory.REVOKED -> "Revoked" to semantic.danger
    }

    NexusCard(modifier = modifier) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = host.hostName,
                    style = MaterialTheme.typography.titleMedium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = "ID: ${host.hostDeviceId.take(16)}...",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
            Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                if (host.isPreferred) {
                    StatusBadge(label = "Preferred", color = MaterialTheme.colorScheme.primary)
                }
                StatusBadge(
                    label = badgeLabel,
                    color = badgeColor,
                    modifier = Modifier.testTag("host_status_badge_${host.hostDeviceId}")
                )
            }
        }

        val endpointHint = host.discoveredEndpoints.firstOrNull() ?: host.endpoints.firstOrNull()
        if (!endpointHint.isNullOrBlank()) {
            Text(
                text = endpointHint,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }

        FlowRow(
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            when (host.statusCategory) {
                HostStatusCategory.AUTHENTICATED_ACTIVE,
                HostStatusCategory.CONNECTING,
                HostStatusCategory.RECONNECTING -> {
                    OutlinedButton(
                        onClick = onDisconnect,
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Disconnect")
                    }
                }
                HostStatusCategory.TRUSTED_OFFLINE -> {
                    Button(
                        onClick = onConnect,
                        modifier = Modifier
                            .heightIn(min = 48.dp)
                            .testTag("host_connect_button_${host.hostDeviceId}")
                    ) {
                        Text("Connect")
                    }
                }
                HostStatusCategory.REVOKED -> {
                    Button(
                        onClick = onConnect,
                        enabled = false,
                        modifier = Modifier
                            .heightIn(min = 48.dp)
                            .testTag("host_connect_button_${host.hostDeviceId}")
                    ) {
                        Text("Revoked")
                    }
                }
            }

            OutlinedButton(
                onClick = onTogglePreferred,
                enabled = host.statusCategory != HostStatusCategory.REVOKED,
                modifier = Modifier.heightIn(min = 48.dp)
            ) {
                Text(if (host.isPreferred) "Unpin" else "Set Preferred")
            }

            OutlinedButton(
                onClick = onOpenDetails,
                modifier = Modifier.heightIn(min = 48.dp)
            ) {
                Text("Details")
            }

            TextButton(
                onClick = onRequestForget,
                colors = ButtonDefaults.textButtonColors(contentColor = semantic.danger),
                modifier = Modifier.heightIn(min = 48.dp)
            ) {
                Text("Forget")
            }
        }
    }
}

@Composable
fun ConfirmForgetHostDialog(
    hostName: String,
    onConfirm: () -> Unit,
    onDismiss: () -> Unit
) {
    val semantic = LocalNexusSemanticColors.current
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Forget \"$hostName\"?") },
        text = {
            Text(
                "This removes the saved certificate pin and trust record for $hostName from this phone. You will need to scan a new QR code to pair again."
            )
        },
        confirmButton = {
            Button(
                onClick = onConfirm,
                colors = ButtonDefaults.buttonColors(containerColor = semantic.danger)
            ) {
                Text("Forget Device")
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("Cancel")
            }
        }
    )
}
