package com.nexus.android.ui.screens

import android.Manifest
import android.app.Activity
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.core.content.ContextCompat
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
import androidx.compose.material3.LinearProgressIndicator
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
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.transfers.FileTransferSnapshot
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
    onEnableBackgroundConnectivity: () -> Unit = {},
    onRequestCompanionAssociation: (String, (IntentSender) -> Unit, (String) -> Unit) -> Unit = { _, _, onUnavail -> onUnavail("Unavailable") },
    onCompanionAssociationCompleted: (Int?, String?) -> Unit = { _, _ -> },
    onOfferFile: (String) -> Boolean = { false },
    onAcceptFileTransfer: (String) -> Boolean = { false },
    onRejectFileTransfer: (String) -> Boolean = { false },
    onCancelFileTransfer: (String) -> Unit = {},
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var onboardingDismissed by rememberSaveable { mutableStateOf(false) }
    var companionOnboardingError by rememberSaveable { mutableStateOf<String?>(null) }

    val filePickerLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri ->
        if (uri != null) {
            onOfferFile(uri.toString())
        }
    }

    val cdmLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK) {
            val assocInfo = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                result.data?.getParcelableExtra(
                    android.companion.CompanionDeviceManager.EXTRA_ASSOCIATION,
                    android.companion.AssociationInfo::class.java
                )
            } else null
            val assocId = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) assocInfo?.id else null
            val mac = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) assocInfo?.deviceMacAddress?.toString() else null
            onCompanionAssociationCompleted(assocId, mac)
        }
    }

    val startCompanionSetup = {
        val hostId = state.preferredHostDeviceId ?: state.activeHostDeviceId
        if (hostId != null && state.isCompanionSupported && !state.isCompanionAssociated && state.isBluetoothEnabled) {
            companionOnboardingError = null
            onRequestCompanionAssociation(
                hostId,
                { sender -> cdmLauncher.launch(IntentSenderRequest.Builder(sender).build()) },
                { err -> companionOnboardingError = err }
            )
        }
    }

    val btScanLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            startCompanionSetup()
        } else {
            companionOnboardingError = "Bluetooth scan permission denied; LAN foreground fallback will be used."
        }
    }

    val notificationLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (!granted) {
            companionOnboardingError = "Notification permission is required for background connectivity."
            return@rememberLauncherForActivityResult
        }
        onEnableBackgroundConnectivity()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
            ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_SCAN) != PackageManager.PERMISSION_GRANTED
        ) {
            if (state.isCompanionSupported && !state.isCompanionAssociated && state.isBluetoothEnabled) {
                btScanLauncher.launch(Manifest.permission.BLUETOOTH_SCAN)
            }
        } else {
            startCompanionSetup()
        }
    }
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

        if (state.connectionState == ConnectionState.PairedReady &&
            !onboardingDismissed &&
            (!state.backgroundConnectivityEnabled ||
                (state.isCompanionSupported && !state.isCompanionAssociated && state.isBluetoothEnabled))
        ) {
            NexusCard {
                Text(
                    text = "Keep Link Seamless in Background",
                    style = MaterialTheme.typography.titleMedium
                )
                Text(
                    text = "Allow Nexus to stay ready for ${state.activeHostName ?: "your PC"} when minimized or locked.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                if (companionOnboardingError != null) {
                    Text(
                        text = companionOnboardingError!!,
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.warning
                    )
                }
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(
                        onClick = {
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                                ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                            ) {
                                notificationLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                            } else {
                                onEnableBackgroundConnectivity()
                                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
                                    ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_SCAN) != PackageManager.PERMISSION_GRANTED &&
                                    state.isCompanionSupported && !state.isCompanionAssociated && state.isBluetoothEnabled
                                ) {
                                    btScanLauncher.launch(Manifest.permission.BLUETOOTH_SCAN)
                                } else {
                                    startCompanionSetup()
                                }
                            }
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Enable Seamless Link")
                    }
                    OutlinedButton(
                        onClick = { onboardingDismissed = true },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Not Now")
                    }
                }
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

        // Phase 5A File Transfer Card
        NexusCard {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "File Transfer",
                    style = MaterialTheme.typography.titleMedium
                )
                Button(
                    onClick = { filePickerLauncher.launch(arrayOf("*/*")) },
                    enabled = state.connectionState == ConnectionState.PairedReady,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Send File")
                }
            }
            if (state.fileTransfers.isEmpty()) {
                Text(
                    text = if (state.connectionState == ConnectionState.PairedReady) {
                        "Pick any file to send to ${state.activeHostName ?: "Windows"}, or accept incoming files here."
                    } else {
                        "Connect to your Windows PC to send or receive files."
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            } else {
                state.fileTransfers.take(5).forEach { tx ->
                    FileTransferItemRow(
                        transfer = tx,
                        onAccept = { onAcceptFileTransfer(tx.transferId) },
                        onReject = { onRejectFileTransfer(tx.transferId) },
                        onCancel = { onCancelFileTransfer(tx.transferId) }
                    )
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
            title = "Clipboard Sync",
            description = "Cross-device clipboard handoff is planned for a future release."
        )
        PlaceholderFeatureCard(
            title = "Notifications",
            description = "Phone-to-PC notification mirroring is planned for a future release."
        )
    }
}

@Composable
private fun FileTransferItemRow(
    transfer: FileTransferSnapshot,
    onAccept: () -> Unit,
    onReject: () -> Unit,
    onCancel: () -> Unit
) {
    val pct = if (transfer.totalBytes > 0L) {
        (transfer.bytesTransferred.toFloat() / transfer.totalBytes.toFloat()).coerceIn(0f, 1f)
    } else if (transfer.state == FileTransferState.Completed) 1f else 0f
    val isIncomingOffer = transfer.direction == FileTransferDirection.WindowsToAndroid &&
        transfer.state == FileTransferState.Offered
    val isActive = transfer.state == FileTransferState.Offered ||
        transfer.state == FileTransferState.Accepted ||
        transfer.state == FileTransferState.Transferring ||
        transfer.state == FileTransferState.Verifying

    Column(
        modifier = Modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(4.dp)
    ) {
        Text(
            text = "${transfer.fileName} (${formatBytesForUi(transfer.totalBytes)})",
            style = MaterialTheme.typography.bodyMedium
        )
        Text(
            text = "${if (transfer.direction == FileTransferDirection.AndroidToWindows) "Sending" else "Receiving"} • ${transfer.state.name}" +
                if (transfer.speedBytesPerSec > 0L) " • ${formatBytesForUi(transfer.speedBytesPerSec)}/s" else "",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
        if (isActive || transfer.state == FileTransferState.Completed) {
            LinearProgressIndicator(
                progress = { pct },
                modifier = Modifier.fillMaxWidth()
            )
        }
        transfer.savedLocation?.let { loc ->
            Text(
                text = "Saved: $loc",
                style = MaterialTheme.typography.bodySmall,
                color = LocalNexusSemanticColors.current.success
            )
        }
        transfer.errorMessage?.let { err ->
            Text(
                text = err,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.error
            )
        }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            if (isIncomingOffer) {
                Button(onClick = onAccept, modifier = Modifier.heightIn(min = 40.dp)) { Text("Accept") }
                OutlinedButton(onClick = onReject, modifier = Modifier.heightIn(min = 40.dp)) { Text("Reject") }
            } else if (isActive) {
                OutlinedButton(onClick = onCancel, modifier = Modifier.heightIn(min = 40.dp)) { Text("Cancel") }
            }
        }
    }
}

private fun formatBytesForUi(bytes: Long): String {
    if (bytes < 1024L) return "$bytes B"
    if (bytes < 1024L * 1024L) return "%.1f KB".format(bytes / 1024.0)
    if (bytes < 1024L * 1024L * 1024L) return "%.1f MB".format(bytes / (1024.0 * 1024.0))
    return "%.2f GB".format(bytes / (1024.0 * 1024.0 * 1024.0))
}
