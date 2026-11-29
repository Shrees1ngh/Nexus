package com.nexus.android.ui.screens

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.provider.Settings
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
import androidx.compose.ui.unit.dp
import androidx.core.app.NotificationManagerCompat
import androidx.core.content.ContextCompat
import com.nexus.android.BuildConfig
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
    @Suppress("UNUSED_PARAMETER") onStartOnBootChanged: (Boolean) -> Unit = {},
    @Suppress("UNUSED_PARAMETER") onCompanionPresenceChanged: (Boolean) -> Unit = {},
    onThemeModeChanged: (ThemeMode) -> Unit,
    onOpenDiagnostics: () -> Unit,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var notificationPermissionDenied by rememberSaveable { mutableStateOf(false) }

    val hasNotificationPermission = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
        ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
    } else {
        NotificationManagerCompat.from(context).areNotificationsEnabled()
    }

    val backgroundPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        notificationPermissionDenied = !granted
        if (granted) {
            onBackgroundConnectivityChanged(true)
        } else {
            onBackgroundConnectivityChanged(false)
        }
    }

    val notificationOnlyLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        notificationPermissionDenied = !granted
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
                text = "Connectivity",
                style = MaterialTheme.typography.titleMedium
            )
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text(
                        text = "Automatic connection",
                        style = MaterialTheme.typography.bodyLarge
                    )
                    Text(
                        text = if (state.preferredHostName != null) {
                            "Automatically reconnect to ${state.preferredHostName} when available."
                        } else {
                            "Automatically reconnect to your preferred trusted PC when available."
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
                        text = "Background connectivity",
                        style = MaterialTheme.typography.bodyLarge
                    )
                    Text(
                        text = "Keep Nexus connected while minimized or locked. Uses a silent status notification until OS-managed companion standby is verified.",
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
                        } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !hasNotificationPermission) {
                            backgroundPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                        } else {
                            notificationPermissionDenied = false
                            onBackgroundConnectivityChanged(true)
                        }
                    }
                )
            }
            if (state.backgroundServiceError != null) {
                Text(
                    text = state.backgroundServiceError,
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.danger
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
                text = "Device name",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = state.localDeviceName,
                style = MaterialTheme.typography.bodyLarge
            )
        }

        NexusCard {
            Text(
                text = "Notifications",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = if (hasNotificationPermission) {
                    "Allowed. Nexus can display connection status and quick Disconnect controls."
                } else {
                    "Not allowed. Grant notification permission for status and quick Disconnect controls."
                },
                style = MaterialTheme.typography.bodySmall,
                color = if (hasNotificationPermission && !notificationPermissionDenied) {
                    MaterialTheme.colorScheme.onSurfaceVariant
                } else {
                    semantic.warning
                }
            )
            OutlinedButton(
                onClick = {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !hasNotificationPermission) {
                        notificationOnlyLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                    } else {
                        val intent = Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).apply {
                            putExtra(Settings.EXTRA_APP_PACKAGE, context.packageName)
                        }
                        runCatching { context.startActivity(intent) }
                    }
                },
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            ) {
                Text(if (hasNotificationPermission) "Manage Notification Settings" else "Allow Notifications")
            }
        }

        NexusCard {
            Text(
                text = "Advanced & Diagnostics",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = "View companion association, BLE status, reboot connectivity, service state, device identity, and connection logs.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            OutlinedButton(
                onClick = onOpenDiagnostics,
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            ) {
                Text("Open Advanced & Diagnostics")
            }
        }

        NexusCard {
            Text(
                text = "About Nexus",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = "Nexus — Local-first Windows & Android link",
                style = MaterialTheme.typography.bodyLarge
            )
            Text(
                text = "Version ${BuildConfig.VERSION_NAME} (code ${BuildConfig.VERSION_CODE}, commit ${BuildConfig.GIT_COMMIT})",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            Text(
                text = "Encrypted with TLS 1.2/1.3 leaf certificate pinning and ECDSA P-256 device identity. No cloud relay.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
        }
    }
}
