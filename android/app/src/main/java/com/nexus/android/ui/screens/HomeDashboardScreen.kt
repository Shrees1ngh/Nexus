package com.nexus.android.ui.screens

import androidx.compose.foundation.Image
import androidx.compose.foundation.clickable
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.ui.text.style.TextAlign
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
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.Surface
import androidx.compose.ui.res.painterResource
import com.nexus.android.R
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun HomeDashboardScreen(
    state: NexusUiState,
    onConnectHost: (String) -> Unit,
    onOpenDevices: () -> Unit,
    onOpenFiles: () -> Unit,
    onDisconnect: () -> Unit,
    onOpenPairing: () -> Unit,
    onOpenNearby: () -> Unit,
    onEnableBackgroundConnectivity: () -> Unit = {},
    onRequestCompanionAssociation: (String, (IntentSender) -> Unit, (String) -> Unit) -> Unit = { _, _, onUnavail -> onUnavail("Unavailable") },
    onCompanionAssociationCompleted: (Int?, String?) -> Unit = { _, _ -> },
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var onboardingDismissed by rememberSaveable { mutableStateOf(false) }
    var companionOnboardingError by rememberSaveable { mutableStateOf<String?>(null) }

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

    val savedPc = state.trustedHosts.firstOrNull { it.hostDeviceId == state.preferredHostDeviceId && it.revokedAtUtc == null }
        ?: state.trustedHosts.filter { it.revokedAtUtc == null }.singleOrNull()
    val ready = state.connectionState == ConnectionState.PairedReady
    val busy = state.connectionState in setOf(ConnectionState.Connecting, ConnectionState.Discovering,
        ConnectionState.Authenticating, ConnectionState.PinningVerified, ConnectionState.Reconnecting)
    val deviceName = state.activeHostName.takeIf { ready || busy } ?: savedPc?.hostName
    val pending = state.fileTransfers.count {
        it.direction == FileTransferDirection.WindowsToAndroid && it.state == FileTransferState.Offered
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp, vertical = 18.dp),
        verticalArrangement = Arrangement.spacedBy(16.dp)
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

        Column(
            Modifier.fillMaxWidth().padding(vertical = 8.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Image(painterResource(R.drawable.workspace_devices), contentDescription = null,
                modifier = Modifier.size(216.dp, 106.dp))
            Text(
                text = deviceName ?: if (state.trustedHosts.isEmpty()) "Pair your first PC" else "Your Windows PCs",
                style = MaterialTheme.typography.headlineMedium,
                textAlign = TextAlign.Center
            )
            if (deviceName != null || busy || ready || state.connectionState == ConnectionState.Failed ||
                state.connectionState == ConnectionState.Revoked) {
                Text(state.friendlyStatusTitle, style = MaterialTheme.typography.bodyMedium, color = statusColor)
            }
            if (state.connectionState == ConnectionState.Failed || state.connectionState == ConnectionState.Revoked) {
                Text(state.friendlyStatusSubtitle, style = MaterialTheme.typography.bodyMedium, textAlign = TextAlign.Center)
            } else if (state.trustedHosts.isEmpty() && !busy && !ready) {
                Text("Scan the QR code in Nexus on your PC.", color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(top = 4.dp)) {
                when {
                    ready -> Button(onClick = onOpenFiles) { Text("Open transfers") }
                    busy -> OutlinedButton(onClick = onDisconnect) { Text("Cancel connection") }
                    savedPc != null -> Button(onClick = { onConnectHost(savedPc.hostDeviceId) }) { Text("Connect") }
                    state.trustedHosts.any { it.revokedAtUtc == null } ->
                        Button(onClick = onOpenDevices) { Text("Choose a PC") }
                    else -> Button(onClick = onOpenPairing) { Text("Pair a PC") }
                }
                if (ready) TextButton(onClick = onDisconnect) { Text("Disconnect") }
            }
        }
        HorizontalDivider()
        if (pending > 0) {
            HomeLink("Incoming files", if (pending == 1) "1 file awaiting approval" else "$pending files awaiting approval",
                R.drawable.ic_files, onOpenFiles)
        }
        HomeLink("Nearby devices", "Find a PC on your network", R.drawable.ic_devices, onOpenNearby)
        if (pending == 0 && !ready) {
            HomeLink("File transfers", "View your queue and history", R.drawable.ic_files, onOpenFiles)
        }

        if (state.connectionState == ConnectionState.PairedReady &&
            !onboardingDismissed &&
            (!state.backgroundConnectivityEnabled ||
                (state.isCompanionSupported && !state.isCompanionAssociated && state.isBluetoothEnabled))
        ) {
            NexusCard {
                Text(
                    text = "Stay connected in the background",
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
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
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
                        Text("Enable background link")
                    }
                    OutlinedButton(
                        onClick = { onboardingDismissed = true },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Later")
                    }
                }
            }
        }

    }
}

@Composable
private fun HomeLink(title: String, subtitle: String, icon: Int, onClick: () -> Unit) {
    Row(
        Modifier.fillMaxWidth().clickable(onClick = onClick).padding(vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Surface(shape = RoundedCornerShape(10.dp), color = MaterialTheme.colorScheme.surfaceVariant) {
            Icon(painterResource(icon), contentDescription = null, modifier = Modifier.padding(10.dp).size(22.dp))
        }
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.titleMedium)
            Text(subtitle, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, contentDescription = null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}
