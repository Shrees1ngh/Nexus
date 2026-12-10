package com.nexus.android.ui.screens

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Checkbox
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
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
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.nexus.android.BuildConfig
import com.nexus.android.notifications.NexusNotificationListenerService
import com.nexus.android.protocol.NotificationMirrorStatuses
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
    onNotificationMirrorForActiveHostChanged: (Boolean) -> Unit = {},
    onNotificationMirrorPausedChanged: (Boolean) -> Unit = {},
    onNotificationHideContentChanged: (Boolean) -> Unit = {},
    onNotificationAllowedPackagesChanged: (Set<String>) -> Unit = {},
    onNotificationBlockedPackagesChanged: (Set<String>) -> Unit = {},
    onRefreshNotificationMirrorPermission: () -> Unit = {},
    onListInstalledMirrorableApps: () -> List<Pair<String, String>> = { emptyList() },
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val semantic = LocalNexusSemanticColors.current
    var notificationPermissionDenied by rememberSaveable { mutableStateOf(false) }
    var hasListenerAccess by remember { mutableStateOf(NexusNotificationListenerService.isPermissionGranted(context)) }
    var showAppFilterDialog by rememberSaveable { mutableStateOf(false) }

    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                hasListenerAccess = NexusNotificationListenerService.isPermissionGranted(context)
                onRefreshNotificationMirrorPermission()
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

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
                text = "Phone Notification Mirroring",
                style = MaterialTheme.typography.titleMedium
            )
            val mirrorState = state.notificationMirrorState
            val hasTargetHost = (state.activeHostDeviceId ?: state.selectedHostDeviceId ?: state.preferredHostDeviceId) != null
            val accessGranted = hasListenerAccess || mirrorState.permissionGranted
            val detailSuffix = buildString {
                if (mirrorState.osActiveCount != mirrorState.managedCount || mirrorState.filteredOutCount > 0) {
                    append(" OS active: ${mirrorState.osActiveCount}")
                    if (mirrorState.filteredOutCount > 0) {
                        append(", filtered: ${mirrorState.filteredOutCount}")
                    }
                    append(".")
                }
            }
            val statusSummary = when {
                !accessGranted -> "Notification access not granted."
                mirrorState.status == NotificationMirrorStatuses.CONNECTED ->
                    "Connected and bound (${mirrorState.managedCount} active${if (mirrorState.truncatedBeyondCap) ", top 100 mirrored" else ""}).$detailSuffix"
                mirrorState.status == NotificationMirrorStatuses.PAUSED -> "Mirroring paused (dismissals/removals continue)."
                mirrorState.status == NotificationMirrorStatuses.LISTENER_DISCONNECTED ->
                    "Listener unbound — attempting recovery (${mirrorState.rebindAttempts}/5)."
                else -> "Disabled for target PC."
            }
            Text(
                text = statusSummary,
                style = MaterialTheme.typography.bodySmall,
                color = if (accessGranted && mirrorState.status == NotificationMirrorStatuses.CONNECTED) {
                    MaterialTheme.colorScheme.onSurfaceVariant
                } else {
                    semantic.warning
                }
            )
            if (state.notificationMirrorForActiveHost && !state.backgroundConnectivityEnabled) {
                Text(
                    text = "Background connectivity is off — notifications only mirror while Nexus stays open on screen.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.warning
                )
                OutlinedButton(
                    onClick = {
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !hasNotificationPermission) {
                            backgroundPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                        } else {
                            notificationPermissionDenied = false
                            onBackgroundConnectivityChanged(true)
                        }
                    },
                    modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                ) {
                    Text("Enable Background Sync for Notifications")
                }
            }
            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                OutlinedButton(
                    onClick = {
                        runCatching {
                            context.startActivity(NexusNotificationListenerService.createNotificationAccessIntent())
                        }
                    },
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text(if (accessGranted) "Notification Access Settings" else "Grant Notification Access")
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !accessGranted) {
                    OutlinedButton(
                        onClick = {
                            val appInfoIntent = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                                data = Uri.fromParts("package", context.packageName, null)
                            }
                            runCatching { context.startActivity(appInfoIntent) }
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Open App Info")
                    }
                }
                OutlinedButton(
                    onClick = {
                        hasListenerAccess = NexusNotificationListenerService.isPermissionGranted(context)
                        onRefreshNotificationMirrorPermission()
                    },
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Re-check Access")
                }
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !accessGranted) {
                Text(
                    text = "If Android disables Nexus in Notification Access (Restricted setting), open App Info > More (⋮) > Allow restricted settings first.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text("Mirror notifications to PC", style = MaterialTheme.typography.bodyLarge)
                    Text(
                        text = if (hasTargetHost) "Sync live phone notifications to Windows over TLS WebSocket." else "Pair or select a Windows PC to enable notification mirroring.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                Switch(
                    checked = state.notificationMirrorForActiveHost,
                    enabled = hasTargetHost,
                    onCheckedChange = { enabled ->
                        onNotificationMirrorForActiveHostChanged(enabled)
                        if (enabled && !state.backgroundConnectivityEnabled) {
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !hasNotificationPermission) {
                                backgroundPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                            } else {
                                notificationPermissionDenied = false
                                onBackgroundConnectivityChanged(true)
                            }
                        }
                    }
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text("Pause notification mirroring", style = MaterialTheme.typography.bodyLarge)
                    Text(
                        text = "Temporarily hold new mirrored notifications while continuing dismissals.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                Switch(
                    checked = state.notificationMirrorPaused,
                    onCheckedChange = onNotificationMirrorPausedChanged
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
                    Text("Hide notification content on PC", style = MaterialTheme.typography.bodyLarge)
                    Text(
                        text = "Show app name only; redact titles and message text before sending.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                Switch(
                    checked = state.notificationHideContent,
                    onCheckedChange = onNotificationHideContentChanged
                )
            }
            val filterLabel = when {
                state.notificationAllowedPackages.isNotEmpty() ->
                    "Allowlist active (${state.notificationAllowedPackages.size} allowed, ${state.notificationBlockedPackages.size} blocked)"
                state.notificationBlockedPackages.isNotEmpty() ->
                    "Blocklist active (${state.notificationBlockedPackages.size} blocked app(s))"
                else -> "All installed apps mirrored (except Nexus itself)"
            }
            Text(
                text = filterLabel,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            OutlinedButton(
                enabled = hasTargetHost,
                onClick = { showAppFilterDialog = true },
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            ) {
                Text("Manage App Filters")
            }
        }

        if (showAppFilterDialog) {
            val installedApps = remember(showAppFilterDialog) {
                if (showAppFilterDialog) onListInstalledMirrorableApps() else emptyList()
            }
            var allowlistMode by remember(state.activeHostDeviceId, state.selectedHostDeviceId, state.preferredHostDeviceId, showAppFilterDialog) {
                mutableStateOf(state.notificationAllowedPackages.isNotEmpty())
            }
            var query by rememberSaveable { mutableStateOf("") }
            val filteredApps = remember(installedApps, query) {
                val q = query.trim().lowercase()
                if (q.isEmpty()) installedApps
                else installedApps.filter { (pkg, label) -> label.lowercase().contains(q) || pkg.lowercase().contains(q) }
            }

            AlertDialog(
                onDismissRequest = { showAppFilterDialog = false },
                title = { Text("App Notification Filters") },
                text = {
                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            FilterChip(
                                selected = !allowlistMode,
                                onClick = {
                                    allowlistMode = false
                                    onNotificationAllowedPackagesChanged(emptySet())
                                },
                                label = { Text("Blocklist mode") }
                            )
                            FilterChip(
                                selected = allowlistMode,
                                onClick = { allowlistMode = true },
                                label = { Text("Allowlist mode") }
                            )
                        }
                        Text(
                            text = if (allowlistMode) {
                                "Only checked apps are mirrored."
                            } else {
                                "Checked apps are mirrored; uncheck any app to block it."
                            },
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        OutlinedTextField(
                            value = query,
                            onValueChange = { query = it },
                            label = { Text("Filter apps") },
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth()
                        )
                        LazyColumn(modifier = Modifier.fillMaxWidth().height(260.dp)) {
                            items(filteredApps, key = { it.first }) { (pkg, label) ->
                                val isAllowed = if (allowlistMode) {
                                    state.notificationAllowedPackages.contains(pkg) && !state.notificationBlockedPackages.contains(pkg)
                                } else {
                                    !state.notificationBlockedPackages.contains(pkg)
                                }
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clickable {
                                            if (allowlistMode) {
                                                val nextAllowed = state.notificationAllowedPackages.toMutableSet()
                                                val nextBlocked = state.notificationBlockedPackages.toMutableSet()
                                                if (isAllowed) {
                                                    nextAllowed.remove(pkg)
                                                } else {
                                                    nextAllowed.add(pkg)
                                                    nextBlocked.remove(pkg)
                                                }
                                                onNotificationAllowedPackagesChanged(nextAllowed)
                                                onNotificationBlockedPackagesChanged(nextBlocked)
                                            } else {
                                                val nextBlocked = state.notificationBlockedPackages.toMutableSet()
                                                if (isAllowed) nextBlocked.add(pkg) else nextBlocked.remove(pkg)
                                                onNotificationBlockedPackagesChanged(nextBlocked)
                                            }
                                        }
                                        .padding(vertical = 6.dp),
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Checkbox(
                                        checked = isAllowed,
                                        onCheckedChange = null
                                    )
                                    Column(modifier = Modifier.padding(start = 8.dp)) {
                                        Text(label, style = MaterialTheme.typography.bodyMedium)
                                        Text(pkg, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                    }
                                }
                            }
                        }
                    }
                },
                confirmButton = {
                    TextButton(onClick = { showAppFilterDialog = false }) {
                        Text("Done")
                    }
                }
            )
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
