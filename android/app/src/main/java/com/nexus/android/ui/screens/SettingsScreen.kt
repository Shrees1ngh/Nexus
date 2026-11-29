package com.nexus.android.ui.screens

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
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
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.nexus.android.storage.ThemeMode
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun SettingsScreen(
    state: NexusUiState,
    onAutoConnectChanged: (Boolean) -> Unit,
    onBackgroundConnectivityChanged: (Boolean) -> Unit,
    onStartOnBootChanged: (Boolean) -> Unit = {},
    onCompanionPresenceChanged: (Boolean) -> Unit = {},
    onThemeModeChanged: (ThemeMode) -> Unit,
    onOpenDiagnostics: () -> Unit,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var notificationPermissionDenied by rememberSaveable { mutableStateOf(false) }

    val notificationPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        notificationPermissionDenied = !granted
        onBackgroundConnectivityChanged(true)
    }
    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Text(
            text = "Settings",
            style = MaterialTheme.typography.headlineMedium,
            modifier = Modifier.semantics { heading() }
        )

        NexusCard {
            Text(
                text = "Connection Behavior",
                style = MaterialTheme.typography.titleMedium
            )
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text(
                        text = "Foreground Auto-Connect",
                        style = MaterialTheme.typography.bodyLarge
                    )
                    Text(
                        text = if (state.preferredHostName != null) {
                            "Preferred host: ${state.preferredHostName}"
                        } else {
                            "Select a preferred host in My Devices first."
                        },
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                Switch(
                    checked = state.autoConnectEnabled,
                    onCheckedChange = onAutoConnectChanged
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text(
                        text = "Keep connected in background",
                        style = MaterialTheme.typography.bodyLarge
                    )
                    Text(
                        text = "Uses an ongoing silent notification and moderate battery while minimized or locked. Android Doze, Battery Saver, or Force Stop may pause or end background connections.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                Switch(
                    checked = state.backgroundConnectivityEnabled,
                    onCheckedChange = { enabled ->
                        if (!enabled) {
                            notificationPermissionDenied = false
                            onBackgroundConnectivityChanged(false)
                        } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                            ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                        ) {
                            notificationPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                        } else {
                            notificationPermissionDenied = false
                            onBackgroundConnectivityChanged(true)
                        }
                    }
                )
            }
            Text(
                text = "Background service: " + if (state.isBackgroundServiceRunning) "Running" else "Stopped",
                style = MaterialTheme.typography.bodySmall,
                color = if (state.isBackgroundServiceRunning) semantic.success else MaterialTheme.colorScheme.onSurfaceVariant
            )
            if (notificationPermissionDenied) {
                Text(
                    text = "Notification permission is denied. Android may display the running service in Active Apps rather than the notification drawer.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.warning
                )
            }
            if (state.backgroundServiceError != null) {
                Text(
                    text = state.backgroundServiceError,
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.danger
                )
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text(text = "Start after device reboot", style = MaterialTheme.typography.bodyLarge)
                    Text(
                        text = "Optional. Attempts to resume background connectivity after reboot when Android permits.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                Switch(
                    checked = state.startOnBootEnabled,
                    onCheckedChange = onStartOnBootChanged
                )
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text(text = "Companion BLE presence (Beta)", style = MaterialTheme.typography.bodyLarge)
                    Text(
                        text = if (state.isCompanionSupported) {
                            "Optional. Uses BLE presence signals to wake LAN discovery; all traffic remains TLS-pinned."
                        } else {
                            "CompanionDeviceManager is unavailable on this device; LAN foreground service fallback is used."
                        },
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                Switch(
                    checked = state.companionPresenceEnabled,
                    enabled = state.isCompanionSupported,
                    onCheckedChange = onCompanionPresenceChanged
                )
            }
        }

        NexusCard {
            Text(
                text = "Appearance",
                style = MaterialTheme.typography.titleMedium
            )
            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                ThemeMode.entries.forEach { mode ->
                    val label = when (mode) {
                        ThemeMode.SYSTEM -> "System"
                        ThemeMode.DARK -> "Dark"
                        ThemeMode.LIGHT -> "Light"
                    }
                    FilterChip(
                        selected = state.themeMode == mode,
                        onClick = { onThemeModeChanged(mode) },
                        label = { Text(label) },
                        modifier = Modifier.heightIn(min = 48.dp)
                    )
                }
            }
        }

        NexusCard {
            Text(
                text = "This Android Device",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = state.localDeviceName,
                style = MaterialTheme.typography.bodyLarge
            )
            Text(
                text = "Device ID",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            Text(
                text = state.localDeviceId,
                style = MaterialTheme.typography.bodySmall,
                fontFamily = FontFamily.Monospace
            )
        }

        NexusCard {
            Text(
                text = "Diagnostics",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = "Inspect sanitized connection events, test latency with Ping, and exchange diagnostic messages with Nexus Desktop.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            OutlinedButton(
                onClick = onOpenDiagnostics,
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            ) {
                Text("Open Connection Diagnostics")
            }
        }
    }
}
