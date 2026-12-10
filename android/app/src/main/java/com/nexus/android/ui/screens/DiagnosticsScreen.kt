package com.nexus.android.ui.screens

import android.Manifest
import android.app.Activity
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.animateContentSize
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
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
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusSecondaryCard
import com.nexus.android.ui.components.NexusSwitch
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusTokens

/**
 * Troubleshoot connection screen: shows understandable consumer guidance first,
 * with technical identifiers and sanitized diagnostic logs behind an expandable disclosure.
 */
@Composable
fun DiagnosticsScreen(
    state: NexusUiState,
    onSendPing: () -> Unit,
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
    var showAdvanced by rememberSaveable { mutableStateOf(false) }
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
            companionStatusNotice = "Select a preferred trusted PC in My devices first."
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
            .animateContentSize()
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        // 1. Understandable Troubleshooting Guidance First
        item {
            NexusCard {
                Text("Connection checklist", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
                NexusSecondaryCard {
                    Text("1. Same Wi-Fi network", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                    Text(
                        "Ensure your phone and Windows PC are connected to the same local Wi-Fi network without guest isolation.",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                }
                NexusSecondaryCard {
                    Text("2. Nexus Desktop running", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                    Text(
                        "Check that Nexus Desktop is open or running in the Windows system tray.",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                }
                NexusSecondaryCard {
                    Text("3. Re-pair if trust changed", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                    Text(
                        "If Windows was reinstalled or the PC was removed, remove the old device in My devices and scan a new QR code.",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                }
            }
        }

        // 2. Additional Advanced Disclosure
        item {
            NexusSecondaryButton(
                text = if (showAdvanced) "Hide advanced diagnostics" else "Show advanced diagnostics",
                onClick = { showAdvanced = !showAdvanced },
                modifier = Modifier.fillMaxWidth()
            )
        }

        if (showAdvanced) {
            item {
                NexusCard {
                    Text("Session & identity", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
                    Text("State: ${state.connectionState}", style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)
                    Text("Local Device ID: ${state.localDeviceId}", style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = semantic.textSecondary)
                    Text("Active Endpoint: ${state.activeEndpoint ?: "None"}", style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = semantic.textSecondary)
                    Text(
                        "Last Ping RTT: ${state.lastRttMs?.let { "${it} ms" } ?: "Not measured"}",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                    NexusPrimaryButton(
                        text = "Send Ping",
                        enabled = isReady,
                        onClick = onSendPing,
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            }

            item {
                NexusCard {
                    Text("Background & companion standby", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
                    Text(
                        text = "Service state: ${if (state.isBackgroundServiceRunning) "Running" else "Stopped"}",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text(
                            text = "Start on boot",
                            style = MaterialTheme.typography.bodyMedium,
                            color = semantic.textPrimary,
                            modifier = Modifier.weight(1f)
                        )
                        NexusSwitch(
                            checked = state.startOnBootEnabled,
                            onCheckedChange = onStartOnBootChanged
                        )
                    }
                    if (companionStatusNotice != null) {
                        Text(
                            text = companionStatusNotice!!,
                            style = MaterialTheme.typography.bodySmall,
                            color = semantic.textSecondary
                        )
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        NexusSecondaryButton(
                            text = "Associate companion",
                            enabled = state.isCompanionSupported && state.preferredHostDeviceId != null,
                            onClick = {
                                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
                                    ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_SCAN) != PackageManager.PERMISSION_GRANTED
                                ) {
                                    btScanLauncher.launch(Manifest.permission.BLUETOOTH_SCAN)
                                } else {
                                    startCompanionFlow()
                                }
                            },
                            modifier = Modifier.weight(1f)
                        )
                        if (state.isCompanionAssociated) {
                            NexusSecondaryButton(
                                text = "Unlink",
                                isDanger = true,
                                onClick = onRemoveCompanionAssociation
                            )
                        }
                    }
                }
            }

            item {
                NexusCard {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text("Diagnostic logs", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
                        Row {
                            TextButton(onClick = {
                                clipboard.setText(AnnotatedString(onBuildExport()))
                                copiedNotice = true
                            }) {
                                Text(if (copiedNotice) "Copied" else "Copy sanitized", color = semantic.accent)
                            }
                            TextButton(onClick = onClearLogs) {
                                Text("Clear", color = semantic.textSecondary)
                            }
                        }
                    }
                    Text(
                        text = "Sensitive clipboard contents, notification contents, and private keys are excluded from exported logs.",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textMuted
                    )
                }
            }

            items(state.diagnosticLogs.takeLast(40).reversed()) { logLine ->
                Text(
                    text = logLine,
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace,
                    color = semantic.textSecondary
                )
            }
        }
    }
}
