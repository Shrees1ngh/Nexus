package com.nexus.android.ui.screens

import android.Manifest
import android.app.Activity
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@Composable
fun DiagnosticsScreen(
    state: NexusUiState,
    onSendPing: () -> Unit,
    onSendMessage: (String) -> Boolean,
    onClearLogs: () -> Unit,
    onBuildExport: () -> String,
    onStartOnBootChanged: (Boolean) -> Unit = {},
    onRequestCompanionAssociation: (String, (IntentSender) -> Unit, (String) -> Unit) -> Unit = { _, _, onUnavail -> onUnavail("Unavailable") },
    onCompanionAssociationCompleted: (Int?, String?) -> Unit = { _, _ -> },
    onRemoveCompanionAssociation: () -> Unit = {},
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    val clipboard = LocalClipboardManager.current
    var messageInput by remember { mutableStateOf("") }
    var copiedNotice by remember { mutableStateOf(false) }
    var companionStatusNotice by remember { mutableStateOf<String?>(null) }
    val isReady = state.connectionState == ConnectionState.PairedReady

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
            companionStatusNotice = "Companion PC associated."
        } else {
            companionStatusNotice = "Companion association cancelled."
        }
    }

    val startCompanionFlow = {
        val hostId = state.preferredHostDeviceId
        if (hostId == null) {
            companionStatusNotice = "Select a preferred trusted PC in My Devices first."
        } else {
            companionStatusNotice = "Scanning for nearby Windows BLE beacon..."
            onRequestCompanionAssociation(
                hostId,
                { intentSender ->
                    cdmLauncher.launch(IntentSenderRequest.Builder(intentSender).build())
                },
                { err ->
                    companionStatusNotice = err
                }
            )
        }
    }

    val btScanLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            startCompanionFlow()
        } else {
            companionStatusNotice = "Bluetooth scan permission denied; using LAN foreground service fallback."
        }
    }

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .imePadding()
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            NexusCard {
                Text("Advanced Connectivity & Identity", style = MaterialTheme.typography.titleMedium)
                Text(
                    "Background service: " + if (state.isBackgroundServiceRunning) "Running" else "Stopped",
                    style = MaterialTheme.typography.bodySmall,
                    color = if (state.isBackgroundServiceRunning) semantic.success else MaterialTheme.colorScheme.onSurfaceVariant
                )
                Text(
                    "Companion association: " + when {
                        !state.isCompanionSupported -> "Not supported on this device"
                        state.isCompanionAssociated && state.isCompanionObserving -> "Associated · OS presence observing"
                        state.isCompanionAssociated -> "Associated · Standby fallback active"
                        else -> "Not associated (using foreground service fallback)"
                    },
                    style = MaterialTheme.typography.bodySmall
                )
                Text(
                    "BLE & Bluetooth status: " + when {
                        !state.isCompanionSupported -> "Unavailable · Foreground service fallback active"
                        !state.isBluetoothEnabled -> "Bluetooth disabled · LAN fallback active"
                        state.isCompanionObserving -> "Bluetooth enabled · Companion presence active"
                        else -> "Bluetooth enabled · Awaiting companion association"
                    },
                    style = MaterialTheme.typography.bodySmall
                )
                if (state.isCompanionSupported) {
                    if (state.isCompanionAssociated) {
                        OutlinedButton(
                            onClick = {
                                onRemoveCompanionAssociation()
                                companionStatusNotice = "Companion association removed."
                            },
                            modifier = Modifier.heightIn(min = 48.dp)
                        ) {
                            Text("Remove Companion Association")
                        }
                    } else {
                        OutlinedButton(
                            onClick = {
                                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
                                    ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_SCAN) != PackageManager.PERMISSION_GRANTED
                                ) {
                                    btScanLauncher.launch(Manifest.permission.BLUETOOTH_SCAN)
                                } else {
                                    startCompanionFlow()
                                }
                            },
                            modifier = Modifier.heightIn(min = 48.dp)
                        ) {
                            Text("Set up Companion Presence")
                        }
                    }
                    if (companionStatusNotice != null) {
                        Text(
                            text = companionStatusNotice!!,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                }
                Text(
                    "Discovery: " + if (state.isDiscovering) "Active (mDNS + UDP)" else "Paused / Idle",
                    style = MaterialTheme.typography.bodySmall
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                        Text("Start after device reboot", style = MaterialTheme.typography.bodyMedium)
                        Text(
                            "Resume background connectivity after reboot when Android permits.",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                    Switch(
                        checked = state.startOnBootEnabled,
                        onCheckedChange = onStartOnBootChanged
                    )
                }
                Text(
                    "Device Identity",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                Text(
                    state.localDeviceId,
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace
                )
            }
        }

        item {
            NexusCard {
                Text("Session Telemetry", style = MaterialTheme.typography.titleMedium)
                Text("State: ${state.connectionState}", style = MaterialTheme.typography.bodySmall)
                Text(
                    "Active Host: ${state.activeHostName ?: "None"}",
                    style = MaterialTheme.typography.bodySmall
                )
                Text(
                    "Endpoint: ${state.activeEndpoint ?: "None"}",
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace
                )
                Text(
                    "Measured Ping RTT: ${state.lastRttMs?.let { "$it ms" } ?: "Not measured"}",
                    style = MaterialTheme.typography.bodySmall,
                    color = if (state.lastRttMs != null) semantic.success else MaterialTheme.colorScheme.onSurfaceVariant
                )
                OutlinedButton(
                    enabled = isReady,
                    onClick = onSendPing,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Send Ping")
                }
            }
        }

        item {
            NexusCard {
                Text("Diagnostic Messaging", style = MaterialTheme.typography.titleMedium)
                Text(
                    "Verify bidirectional encrypted message delivery with Nexus Desktop.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    OutlinedTextField(
                        value = messageInput,
                        onValueChange = { messageInput = it },
                        enabled = isReady,
                        label = { Text("Diagnostic Message") },
                        modifier = Modifier.weight(1f),
                        maxLines = 2
                    )
                    Button(
                        enabled = isReady && messageInput.isNotBlank(),
                        onClick = {
                            if (onSendMessage(messageInput)) {
                                messageInput = ""
                            }
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Send")
                    }
                }
                state.diagnosticMessages.takeLast(6).forEach { msg ->
                    Text(
                        text = "[${msg.deliveryLabel}] ${msg.sender}: ${msg.text}",
                        style = MaterialTheme.typography.bodySmall,
                        color = if (msg.isIncoming) semantic.success else MaterialTheme.colorScheme.onSurface
                    )
                }
            }
        }

        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "Sanitized Event Log (${state.diagnosticLogs.size})",
                    style = MaterialTheme.typography.titleMedium
                )
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(
                        onClick = {
                            clipboard.setText(AnnotatedString(onBuildExport()))
                            copiedNotice = true
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text(if (copiedNotice) "Copied" else "Copy")
                    }
                    OutlinedButton(
                        onClick = {
                            copiedNotice = false
                            onClearLogs()
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Clear")
                    }
                }
            }
        }

        if (state.diagnosticLogs.isEmpty()) {
            item {
                Text(
                    text = "No diagnostic events recorded.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        } else {
            items(state.diagnosticLogs) { entry ->
                Text(
                    text = entry,
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }
    }
}
