package com.nexus.android.ui.screens

import android.app.role.RoleManager
import android.Manifest
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.tween
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Checkbox
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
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
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.NotificationMirrorStatuses
import com.nexus.android.storage.ThemeMode
import com.nexus.android.ui.components.NexusCapabilityBanner
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusConfirmDialog
import com.nexus.android.ui.components.NexusErrorBanner
import com.nexus.android.ui.components.NexusSearchField
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusSecondaryCard
import com.nexus.android.ui.components.NexusSegmentedControl
import com.nexus.android.ui.components.NexusSettingsRow
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.components.NexusSwitch
import com.nexus.android.ui.components.WindowsPcIllustration
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusExpandableSection
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusMotion
import com.nexus.android.ui.theme.NexusTokens
import com.nexus.android.ui.theme.isReducedMotionActive

private fun phoneGalleryPermissions(): Array<String> = when {
    Build.VERSION.SDK_INT >= 34 -> arrayOf(
        Manifest.permission.READ_MEDIA_IMAGES,
        Manifest.permission.READ_MEDIA_VIDEO,
        Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED
    )
    Build.VERSION.SDK_INT >= 33 -> arrayOf(
        Manifest.permission.READ_MEDIA_IMAGES,
        Manifest.permission.READ_MEDIA_VIDEO
    )
    else -> arrayOf(Manifest.permission.READ_EXTERNAL_STORAGE)
}

private fun phoneGalleryPermissionSummary(context: Context): Pair<Boolean, String> {
    val allFilesAccess = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R &&
        android.os.Environment.isExternalStorageManager()
    val images = ContextCompat.checkSelfPermission(context, Manifest.permission.READ_MEDIA_IMAGES) ==
        PackageManager.PERMISSION_GRANTED
    val videos = ContextCompat.checkSelfPermission(context, Manifest.permission.READ_MEDIA_VIDEO) ==
        PackageManager.PERMISSION_GRANTED
    val selected = Build.VERSION.SDK_INT >= 34 &&
        ContextCompat.checkSelfPermission(context, Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED) ==
        PackageManager.PERMISSION_GRANTED
    val legacy = Build.VERSION.SDK_INT < 33 &&
        ContextCompat.checkSelfPermission(context, Manifest.permission.READ_EXTERNAL_STORAGE) ==
        PackageManager.PERMISSION_GRANTED
    return when {
        allFilesAccess || images && videos || legacy -> true to "Full access"
        images || videos || selected -> true to "Selected photos & videos"
        else -> false to "Needed to browse phone photos & videos"
    }
}

@Composable
private fun ResponsiveSettingsContainer(
    modifier: Modifier = Modifier,
    content: @Composable () -> Unit
) {
    val reduced = isReducedMotionActive()
    BoxWithConstraints(modifier = modifier.fillMaxSize()) {
        val horizontalPadding = if (maxWidth >= 600.dp) 28.dp else NexusTokens.ScreenHorizontalPadding
        Box(
            modifier = Modifier
                .fillMaxSize()
                .verticalScroll(rememberScrollState()),
            contentAlignment = Alignment.TopCenter
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .widthIn(max = 640.dp)
                    .padding(horizontal = horizontalPadding, vertical = NexusTokens.Space16)
                    .animateContentSize(
                        animationSpec = tween(
                            durationMillis = if (reduced) 0 else NexusMotion.EXPAND_MS,
                            easing = NexusMotion.StandardEasing
                        )
                    ),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                content()
            }
        }
    }
}

@Composable
private fun SettingsSectionLabel(
    text: String,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    Text(
        text = text,
        style = MaterialTheme.typography.labelLarge,
        color = semantic.textSecondary,
        modifier = modifier
            .padding(start = 4.dp, top = 4.dp)
            .semantics { heading() }
    )
}

@Composable
private fun CompactPermissionRow(
    title: String,
    subtitle: String,
    granted: Boolean,
    statusLabel: String = if (granted) "Allowed" else "Turn on",
    icon: androidx.compose.ui.graphics.vector.ImageVector? = null,
    onClick: () -> Unit,
    actionButtonLabel: String? = null,
    helperWarning: String? = null,
    secondaryActionLabel: String? = null,
    onSecondaryAction: (() -> Unit)? = null
) {
    val semantic = LocalNexusSemanticColors.current
    val reduced = isReducedMotionActive()
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .animateContentSize(
                animationSpec = tween(
                    durationMillis = if (reduced) 0 else NexusMotion.EXPAND_MS,
                    easing = NexusMotion.StandardEasing
                )
            ),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        NexusSettingsRow(
            title = title,
            subtitle = subtitle,
            icon = icon,
            trailingContent = {
                NexusStatusIndicator(
                    label = statusLabel,
                    color = if (granted) semantic.success else semantic.warning
                )
            },
            showChevron = true,
            onClick = onClick
        )
        NexusExpandableSection(visible = !granted && (actionButtonLabel != null || helperWarning != null)) {
            Column(
                modifier = Modifier.padding(start = if (icon != null) 44.dp else 0.dp, bottom = 4.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                if (!helperWarning.isNullOrBlank()) {
                    Text(
                        text = helperWarning,
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.warning
                    )
                }
                if (actionButtonLabel != null) {
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        NexusSecondaryButton(text = actionButtonLabel, onClick = onClick)
                        if (secondaryActionLabel != null && onSecondaryAction != null) {
                            NexusSecondaryButton(text = secondaryActionLabel, onClick = onSecondaryAction)
                        }
                    }
                }
            }
        }
    }
}

enum class SettingsCategory(val routeSegment: String, val title: String) {
    APPEARANCE("appearance", "Appearance"),
    GENERAL("general", "General"),
    MY_DEVICES("my_devices", "My devices"),
    PERMISSIONS_NOTIFICATIONS("permissions", "Permissions & Notifications"),
    FILES_SYNC("files_sync", "Files & Sync"),
    STORAGE_PRIVACY("storage_privacy", "Storage & Privacy"),
    ABOUT("about", "About Nexus")
}

@Composable
fun SettingsScreen(
    state: NexusUiState,
    onOpenCategory: (SettingsCategory) -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val pairedCount = state.trustedHosts.count { it.revokedAtUtc == null }

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            Text(
                text = "Settings",
                style = MaterialTheme.typography.headlineMedium,
                color = semantic.textPrimary,
                modifier = Modifier.semantics { heading() }
            )
        }

        item {
            NexusCard {
                NexusSettingsRow(
                    title = "Appearance",
                    subtitle = "Theme mode, background pattern, and motion",
                    icon = NexusIcons.Palette,
                    trailingText = when (state.themeMode) {
                        ThemeMode.SYSTEM -> "System"
                        ThemeMode.DARK -> "Dark"
                        ThemeMode.LIGHT -> "Light"
                    },
                    showChevron = true,
                    onClick = { onOpenCategory(SettingsCategory.APPEARANCE) }
                )
                HorizontalDivider(color = semantic.cardBorder)
                NexusSettingsRow(
                    title = "General",
                    subtitle = "Automatic connection, background sync, and device name",
                    icon = NexusIcons.Sliders,
                    showChevron = true,
                    onClick = { onOpenCategory(SettingsCategory.GENERAL) }
                )
                HorizontalDivider(color = semantic.cardBorder)
                NexusSettingsRow(
                    title = "My devices",
                    subtitle = if (pairedCount == 0) "No paired Windows PCs" else "$pairedCount paired PC${if (pairedCount > 1) "s" else ""}",
                    icon = NexusIcons.Laptop,
                    showChevron = true,
                    onClick = { onOpenCategory(SettingsCategory.MY_DEVICES) }
                )
            }
        }

        item {
            NexusCard {
                NexusSettingsRow(
                    title = "Permissions & Notifications",
                    subtitle = "App notifications and phone notification mirroring",
                    icon = NexusIcons.Bell,
                    showChevron = true,
                    onClick = { onOpenCategory(SettingsCategory.PERMISSIONS_NOTIFICATIONS) }
                )
                HorizontalDivider(color = semantic.cardBorder)
                NexusSettingsRow(
                    title = "Files & Sync",
                    subtitle = "Auto-accept files, clipboard sync, and save location",
                    icon = NexusIcons.Files,
                    showChevron = true,
                    onClick = { onOpenCategory(SettingsCategory.FILES_SYNC) }
                )
                HorizontalDivider(color = semantic.cardBorder)
                NexusSettingsRow(
                    title = "Storage & Privacy",
                    subtitle = "Clipboard history, transfer log, and notification privacy",
                    icon = NexusIcons.Shield,
                    showChevron = true,
                    onClick = { onOpenCategory(SettingsCategory.STORAGE_PRIVACY) }
                )
            }
        }

        item {
            NexusCard {
                NexusSettingsRow(
                    title = "About Nexus",
                    subtitle = "Version ${BuildConfig.VERSION_NAME} · Troubleshoot connection",
                    icon = NexusIcons.Info,
                    showChevron = true,
                    onClick = { onOpenCategory(SettingsCategory.ABOUT) }
                )
            }
        }
    }
}

@Composable
fun AppearanceSettingsScreen(
    state: NexusUiState,
    onThemeModeChanged: (ThemeMode) -> Unit,
    onDoodlePatternChanged: (Boolean) -> Unit,
    onDoodleInteractiveChanged: (Boolean) -> Unit,
    onReducedMotionChanged: (Boolean) -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        NexusCard {
            Text("Theme", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            Text(
                text = "Design identity: Graphite & Citron",
                style = MaterialTheme.typography.bodySmall,
                color = semantic.textSecondary
            )
            NexusSegmentedControl(
                options = listOf(
                    ThemeMode.SYSTEM to "System",
                    ThemeMode.DARK to "Dark",
                    ThemeMode.LIGHT to "Light"
                ),
                selected = state.themeMode,
                onSelected = onThemeModeChanged
            )
        }

        NexusCard {
            Text("Background", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            NexusSettingsRow(
                title = "Background pattern",
                subtitle = "Subtle Nexus connectivity illustrations behind pages",
                trailingContent = {
                    NexusSwitch(
                        checked = state.doodlePatternEnabled,
                        onCheckedChange = onDoodlePatternChanged
                    )
                }
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Touch illumination",
                subtitle = "Briefly tint nearby pattern outlines on touch",
                trailingContent = {
                    NexusSwitch(
                        checked = state.doodleInteractiveEnabled,
                        enabled = state.doodlePatternEnabled && !state.reducedMotionEnabled,
                        onCheckedChange = onDoodleInteractiveChanged
                    )
                }
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Reduced motion",
                subtitle = "Disable interactive background animations",
                trailingContent = {
                    NexusSwitch(
                        checked = state.reducedMotionEnabled,
                        onCheckedChange = onReducedMotionChanged
                    )
                }
            )
        }
    }
}

@Composable
fun GeneralSettingsScreen(
    state: NexusUiState,
    onAutoConnectChanged: (Boolean) -> Unit,
    onBackgroundConnectivityChanged: (Boolean) -> Unit,
    onOpenNearby: () -> Unit,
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
        onBackgroundConnectivityChanged(granted)
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        NexusCard {
            Text("Connectivity", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            NexusSettingsRow(
                title = "Automatic connection",
                subtitle = if (state.preferredHostName != null) {
                    "Reconnect to ${state.preferredHostName} when on the same Wi-Fi."
                } else {
                    "Reconnect to your preferred PC when available."
                },
                trailingContent = {
                    NexusSwitch(checked = state.autoConnectEnabled, onCheckedChange = onAutoConnectChanged)
                }
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Background connectivity",
                subtitle = "Keep Nexus connected while minimized or locked.",
                trailingContent = {
                    NexusSwitch(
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
            )
            if (notificationPermissionDenied) {
                Text(
                    text = "Notification permission is required for background connectivity.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.warning
                )
            }
            if (state.backgroundServiceError != null) {
                NexusErrorBanner(
                    title = "Background service error",
                    message = state.backgroundServiceError
                )
            }
        }

        NexusCard {
            Text("This phone", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            NexusSettingsRow(
                title = "Device name",
                subtitle = state.localDeviceName,
                icon = NexusIcons.Smartphone
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Nearby PCs",
                subtitle = "Scan local Wi-Fi for Nexus Desktop",
                icon = NexusIcons.Wifi,
                showChevron = true,
                onClick = onOpenNearby
            )
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun PermissionsNotificationsSettingsScreen(
    state: NexusUiState,
    onBackgroundConnectivityChanged: (Boolean) -> Unit,
    onNotificationMirrorForActiveHostChanged: (Boolean) -> Unit,
    onNotificationMirrorPausedChanged: (Boolean) -> Unit,
    onNotificationHideContentChanged: (Boolean) -> Unit,
    onNotificationAllowedPackagesChanged: (Set<String>) -> Unit,
    onNotificationBlockedPackagesChanged: (Set<String>) -> Unit,
    onNotificationAllowlistModeChanged: (Boolean) -> Unit,
    onDismissPendingNotificationEnableRequest: () -> Unit,
    onRefreshNotificationMirrorPermission: () -> Unit,
    onListInstalledMirrorableApps: () -> List<Pair<String, String>>,
    onMediaControlsForActiveHostChanged: (Boolean) -> Unit = {},
    onMediaSharingPausedChanged: (Boolean) -> Unit = {},
    onMediaHideMetadataChanged: (Boolean) -> Unit = {},
    onDeviceControlsForActiveHostChanged: (Boolean) -> Unit = {},
    onRefreshDeviceControlsPermission: () -> Unit = {},
    onCallsEnabledForActiveHostChanged: (Boolean) -> Unit = {},
    onRefreshCallsPermission: () -> Unit = {},
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val semantic = LocalNexusSemanticColors.current

    var hasListenerAccess by remember { mutableStateOf(NexusNotificationListenerService.isPermissionGranted(context)) }
    var showAppFilterDialog by rememberSaveable { mutableStateOf(false) }

    LaunchedEffect(state.notificationMirrorState.permissionGranted, state.notificationMirrorState.listenerBound) {
        hasListenerAccess = NexusNotificationListenerService.isPermissionGranted(context)
    }

    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                hasListenerAccess = NexusNotificationListenerService.isPermissionGranted(context)
                onRefreshNotificationMirrorPermission()
                onRefreshDeviceControlsPermission()
                onRefreshCallsPermission()
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    val hasPostNotifications = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
        ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
    } else {
        NotificationManagerCompat.from(context).areNotificationsEnabled()
    }

    val postNotificationLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) onBackgroundConnectivityChanged(true)
    }

    val callsPermissionsLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ ->
        onRefreshCallsPermission()
    }

    val mirrorState = state.notificationMirrorState
    val targetHostId = state.activeHostDeviceId ?: state.selectedHostDeviceId ?: state.preferredHostDeviceId
    val targetHostName = state.activeHostName ?: state.preferredHostName ?: "selected PC"
    val hasTargetHost = targetHostId != null
    val accessGranted = hasListenerAccess

    val statusText = when {
        !accessGranted -> "Needed to mirror phone alerts & media"
        !hasTargetHost -> "Select a PC to start syncing"
        !state.notificationMirrorForActiveHost -> "Turned off for $targetHostName"
        state.notificationMirrorPaused || mirrorState.status == NotificationMirrorStatuses.PAUSED ->
            "Paused"
        state.connectionState != ConnectionState.PairedReady ->
            "Waiting for $targetHostName"
        mirrorState.status == NotificationMirrorStatuses.CONNECTED ->
            "Live · ${mirrorState.managedCount} active${if (mirrorState.truncatedBeyondCap) " (top 100)" else ""}"
        mirrorState.status == NotificationMirrorStatuses.LISTENER_DISCONNECTED ->
            "Reconnecting (${mirrorState.rebindAttempts}/5)…"
        else -> "Connecting to $targetHostName…"
    }

    ResponsiveSettingsContainer(modifier = modifier) {
        if (mirrorState.pendingEnableRequestHostId != null && (!accessGranted || !state.notificationMirrorForActiveHost)) {
            NexusCapabilityBanner(
                title = "Setup requested by $targetHostName",
                detail = if (!accessGranted) {
                    "Grant Notification access below to sync alerts."
                } else {
                    "Turn on Mirror notifications below to start syncing."
                },
                actionLabel = "Dismiss",
                onAction = onDismissPendingNotificationEnableRequest
            )
        }

        // System permissions — compact rows when granted; expand only if action is needed.
        SettingsSectionLabel("Permissions")
        NexusCard {
            CompactPermissionRow(
                title = "App notifications",
                subtitle = "Transfer progress & connection status",
                granted = hasPostNotifications,
                statusLabel = if (hasPostNotifications) "Allowed" else "Allow",
                icon = NexusIcons.Bell,
                actionButtonLabel = "Allow notifications",
                onClick = {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !hasPostNotifications) {
                        postNotificationLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                    } else {
                        val intent = Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).apply {
                            putExtra(Settings.EXTRA_APP_PACKAGE, context.packageName)
                        }
                        runCatching { context.startActivity(intent) }
                    }
                }
            )
            HorizontalDivider(color = semantic.cardBorder)
            CompactPermissionRow(
                title = "Notification access",
                subtitle = statusText,
                granted = accessGranted,
                statusLabel = if (accessGranted) "Granted" else "Grant",
                icon = NexusIcons.Shield,
                actionButtonLabel = "Grant access",
                helperWarning = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !accessGranted) {
                    "If blocked under Restricted settings, open App Info › More › Allow restricted settings."
                } else null,
                secondaryActionLabel = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !accessGranted) {
                    "App Info"
                } else null,
                onSecondaryAction = {
                    val appInfoIntent = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                        data = Uri.fromParts("package", context.packageName, null)
                    }
                    runCatching { context.startActivity(appInfoIntent) }
                },
                onClick = {
                    runCatching {
                        context.startActivity(NexusNotificationListenerService.createNotificationAccessIntent(context))
                    }
                }
            )
        }

        // Notifications mirroring
        SettingsSectionLabel("Notifications · $targetHostName")
        NexusCard {
            NexusExpandableSection(visible = state.notificationMirrorForActiveHost && !state.backgroundConnectivityEnabled) {
                Column(modifier = Modifier.padding(bottom = 8.dp)) {
                    NexusCapabilityBanner(
                        title = "Background sync is off",
                        detail = "Alerts only mirror while Nexus is open.",
                        isWarning = true,
                        actionLabel = "Enable",
                        onAction = {
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !hasPostNotifications) {
                                postNotificationLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                            } else {
                                onBackgroundConnectivityChanged(true)
                            }
                        }
                    )
                }
            }
            NexusSettingsRow(
                title = "Mirror notifications",
                subtitle = if (hasTargetHost) "Show phone alerts on $targetHostName" else "Select a PC first",
                trailingContent = {
                    NexusSwitch(
                        checked = state.notificationMirrorForActiveHost,
                        enabled = hasTargetHost,
                        onCheckedChange = { enabled ->
                            onNotificationMirrorForActiveHostChanged(enabled)
                            if (enabled && !state.backgroundConnectivityEnabled) {
                                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !hasPostNotifications) {
                                    postNotificationLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                                } else {
                                    onBackgroundConnectivityChanged(true)
                                }
                            }
                        }
                    )
                }
            )
            NexusExpandableSection(visible = state.notificationMirrorForActiveHost) {
                Column {
                    HorizontalDivider(color = semantic.cardBorder)
                    NexusSettingsRow(
                        title = "Pause mirroring",
                        subtitle = "Hold new alerts; keep dismissals synced",
                        trailingContent = {
                            NexusSwitch(
                                checked = state.notificationMirrorPaused,
                                onCheckedChange = onNotificationMirrorPausedChanged
                            )
                        }
                    )
                    HorizontalDivider(color = semantic.cardBorder)
                    NexusSettingsRow(
                        title = "Hide notification content",
                        subtitle = "Show app name only on PC",
                        trailingContent = {
                            NexusSwitch(
                                checked = state.notificationHideContent,
                                onCheckedChange = onNotificationHideContentChanged
                            )
                        }
                    )
                    HorizontalDivider(color = semantic.cardBorder)
                    val filterLabel = when {
                        state.notificationAllowlistMode ->
                            "Allowlist (${state.notificationAllowedPackages.size} app${if (state.notificationAllowedPackages.size == 1) "" else "s"})"
                        state.notificationBlockedPackages.isNotEmpty() ->
                            "Blocklist (${state.notificationBlockedPackages.size} blocked)"
                        else -> "All apps (except Nexus)"
                    }
                    NexusSettingsRow(
                        title = "App filters",
                        subtitle = filterLabel,
                        showChevron = true,
                        onClick = if (hasTargetHost) ({ showAppFilterDialog = true }) else null
                    )
                }
            }
        }

        // Media Controls
        val mediaState = state.mediaControlsState
        val mediaSubtitle = when {
            !hasTargetHost -> "Select a PC first"
            !state.mediaControlsEnabledForActiveHost -> "Let $targetHostName control playback"
            !accessGranted -> "Requires Notification access above"
            !mediaState.listenerBound -> "Connecting to media service…"
            state.mediaSharingPaused -> "Paused"
            mediaState.activeSessionCount > 0 ->
                "Active · ${mediaState.primaryAppName ?: "Media"}"
            else -> "Ready (no media playing)"
        }
        SettingsSectionLabel("Media controls")
        NexusCard {
            NexusSettingsRow(
                title = "Share media controls",
                subtitle = mediaSubtitle,
                trailingContent = {
                    NexusSwitch(
                        checked = state.mediaControlsEnabledForActiveHost,
                        enabled = hasTargetHost,
                        onCheckedChange = onMediaControlsForActiveHostChanged
                    )
                }
            )
            NexusExpandableSection(visible = state.mediaControlsEnabledForActiveHost) {
                Column {
                    HorizontalDivider(color = semantic.cardBorder)
                    NexusSettingsRow(
                        title = "Pause media sharing",
                        subtitle = "Keep notifications mirroring normally",
                        trailingContent = {
                            NexusSwitch(
                                checked = state.mediaSharingPaused,
                                enabled = hasTargetHost,
                                onCheckedChange = onMediaSharingPausedChanged
                            )
                        }
                    )
                    HorizontalDivider(color = semantic.cardBorder)
                    NexusSettingsRow(
                        title = "Hide track info & artwork",
                        subtitle = "Don't send titles, artists, or cover art",
                        trailingContent = {
                            NexusSwitch(
                                checked = state.mediaHideMetadata,
                                onCheckedChange = onMediaHideMetadataChanged
                            )
                        }
                    )
                }
            }
        }

        // Phone Controls
        val controlsState = state.deviceControlsState
        SettingsSectionLabel("Phone controls")
        NexusCard {
            NexusSettingsRow(
                title = "Share phone controls",
                subtitle = if (!hasTargetHost) {
                    "Select a PC first"
                } else {
                    "Volume, brightness, DND, torch & ring mode"
                },
                trailingContent = {
                    NexusSwitch(
                        checked = state.deviceControlsEnabledForActiveHost,
                        enabled = hasTargetHost,
                        onCheckedChange = onDeviceControlsForActiveHostChanged
                    )
                }
            )
            NexusExpandableSection(visible = state.deviceControlsEnabledForActiveHost) {
                Column {
                    HorizontalDivider(color = semantic.cardBorder)
                    CompactPermissionRow(
                        title = "Screen brightness",
                        subtitle = "Modify system settings",
                        granted = controlsState.writeSettingsGranted,
                        statusLabel = if (controlsState.writeSettingsGranted) "Allowed" else "Grant",
                        onClick = {
                            val intent = Intent(
                                Settings.ACTION_MANAGE_WRITE_SETTINGS,
                                Uri.parse("package:${context.packageName}")
                            ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                            runCatching { context.startActivity(intent) }
                        }
                    )
                    HorizontalDivider(color = semantic.cardBorder)
                    CompactPermissionRow(
                        title = "Do Not Disturb & Silent",
                        subtitle = "Notification policy access",
                        granted = controlsState.dndAccessGranted,
                        statusLabel = if (controlsState.dndAccessGranted) "Allowed" else "Grant",
                        onClick = {
                            val intent = Intent(Settings.ACTION_NOTIFICATION_POLICY_ACCESS_SETTINGS)
                                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                            runCatching { context.startActivity(intent) }
                        }
                    )
                }
            }
        }

        // Phone Calls & Contacts
        val callsState = state.callsState
        val perms = callsState.permissions
        val missingList = buildList {
            if (!perms.hasCallLog) add("Call log")
            if (!perms.hasContacts) add("Contacts")
            if (!perms.hasCallPhone) add("Calls")
            if (!perms.hasPhoneState) add("Call status")
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P && !perms.hasAnswerCalls) add("Answer/End")
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && !perms.hasBluetoothConnect) add("Bluetooth")
        }
        val requestCallsPerms: () -> Unit = {
            val req = buildList {
                add(Manifest.permission.READ_CALL_LOG)
                add(Manifest.permission.READ_CONTACTS)
                add(Manifest.permission.CALL_PHONE)
                add(Manifest.permission.READ_PHONE_STATE)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    add(Manifest.permission.ANSWER_PHONE_CALLS)
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    add(Manifest.permission.BLUETOOTH_CONNECT)
                }
            }.toTypedArray()
            callsPermissionsLauncher.launch(req)
        }
        SettingsSectionLabel("Calls & contacts")
        NexusCard {
            NexusSettingsRow(
                title = "Share calls & contacts",
                subtitle = when {
                    !hasTargetHost -> "Select a PC first"
                    state.callsEnabledForActiveHost -> "${callsState.recentCount} recents · ${callsState.contactCount} contacts"
                    else -> "View recents, contacts & answer on PC"
                },
                trailingContent = {
                    NexusSwitch(
                        checked = state.callsEnabledForActiveHost,
                        enabled = hasTargetHost,
                        onCheckedChange = onCallsEnabledForActiveHostChanged
                    )
                }
            )
            NexusExpandableSection(visible = state.callsEnabledForActiveHost) {
                Column {
                    HorizontalDivider(color = semantic.cardBorder)
                    CompactPermissionRow(
                        title = "Call permissions",
                        subtitle = if (missingList.isEmpty()) "All granted" else "Missing: ${missingList.joinToString(", ")}",
                        granted = missingList.isEmpty(),
                        statusLabel = if (missingList.isEmpty()) "Granted" else "Grant",
                        actionButtonLabel = if (missingList.isEmpty()) null else "Grant permissions",
                        onClick = requestCallsPerms
                    )
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        val roleLauncher = rememberLauncherForActivityResult(
                            ActivityResultContracts.StartActivityForResult()
                        ) { _ ->
                            onRefreshCallsPermission()
                        }
                        HorizontalDivider(color = semantic.cardBorder)
                        CompactPermissionRow(
                            title = "Caller ID (optional)",
                            subtitle = "Show incoming caller name while keeping default dialer",
                            granted = perms.hasCallScreeningRole,
                            statusLabel = if (perms.hasCallScreeningRole) "Enabled" else "Optional",
                            onClick = {
                                val rm = context.getSystemService(RoleManager::class.java)
                                if (rm != null && rm.isRoleAvailable(RoleManager.ROLE_CALL_SCREENING) &&
                                    !rm.isRoleHeld(RoleManager.ROLE_CALL_SCREENING)
                                ) {
                                    runCatching {
                                        roleLauncher.launch(rm.createRequestRoleIntent(RoleManager.ROLE_CALL_SCREENING))
                                    }
                                }
                            }
                        )
                    }
                }
            }
        }
    }

    if (showAppFilterDialog) {
        val installedApps = remember(showAppFilterDialog) { onListInstalledMirrorableApps() }
        val allowlistMode = state.notificationAllowlistMode
        var query by rememberSaveable { mutableStateOf("") }
        val filteredApps = remember(installedApps, query) {
            val q = query.trim().lowercase()
            if (q.isEmpty()) installedApps
            else installedApps.filter { (pkg, label) -> label.lowercase().contains(q) || pkg.lowercase().contains(q) }
        }

        AlertDialog(
            onDismissRequest = { showAppFilterDialog = false },
            containerColor = semantic.cardBackground,
            titleContentColor = semantic.textPrimary,
            textContentColor = semantic.textSecondary,
            shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
            title = { Text("App notification filters", style = MaterialTheme.typography.titleLarge) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        FilterChip(
                            selected = !allowlistMode,
                            onClick = { onNotificationAllowlistModeChanged(false) },
                            label = { Text("Blocklist") }
                        )
                        FilterChip(
                            selected = allowlistMode,
                            onClick = { onNotificationAllowlistModeChanged(true) },
                            label = { Text("Allowlist") }
                        )
                    }
                    Text(
                        text = if (allowlistMode) {
                            "Only selected apps are mirrored. Empty selection mirrors no apps."
                        } else {
                            "All apps are mirrored except unchecked ones."
                        },
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                    NexusSearchField(
                        value = query,
                        onValueChange = { query = it },
                        placeholder = "Search installed apps"
                    )
                    LazyColumn(modifier = Modifier.fillMaxWidth().height(240.dp)) {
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
                                            if (isAllowed) nextAllowed.remove(pkg) else {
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
                                Checkbox(checked = isAllowed, onCheckedChange = null)
                                Column(modifier = Modifier.padding(start = 8.dp)) {
                                    Text(label, style = MaterialTheme.typography.bodyMedium, color = semantic.textPrimary)
                                    Text(pkg, style = MaterialTheme.typography.bodySmall, color = semantic.textMuted)
                                }
                            }
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { showAppFilterDialog = false }) {
                    Text("Done", color = semantic.accent, style = MaterialTheme.typography.labelLarge)
                }
            }
        )
    }
}

@Composable
fun FilesSyncSettingsScreen(
    state: NexusUiState,
    onAutoAcceptForActiveHostChanged: (Boolean) -> Unit,
    onClipboardSyncForActiveHostChanged: (Boolean) -> Unit,
    onClipboardAutoSendChanged: (Boolean) -> Unit,
    onClipboardAutoReceiveChanged: (Boolean) -> Unit,
    onRefreshPhoneStorageAccess: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val context = LocalContext.current
    val targetHostId = state.activeHostDeviceId ?: state.selectedHostDeviceId ?: state.preferredHostDeviceId
    val targetHostName = state.activeHostName ?: state.preferredHostName ?: "selected PC"
    val hasTargetHost = targetHostId != null
    var galleryAccessSummary by remember { mutableStateOf(phoneGalleryPermissionSummary(context)) }
    val phoneStorageSettingsLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { onRefreshPhoneStorageAccess() }
    val legacyStoragePermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { onRefreshPhoneStorageAccess() }
    val galleryPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        galleryAccessSummary = phoneGalleryPermissionSummary(context)
        onRefreshPhoneStorageAccess()
    }
    val openPhoneStorageAccessSettings = {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val appSettingsIntent = Intent(
                Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION,
                Uri.parse("package:${context.packageName}")
            )
            try {
                phoneStorageSettingsLauncher.launch(appSettingsIntent)
            } catch (_: ActivityNotFoundException) {
                phoneStorageSettingsLauncher.launch(Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION))
            }
        } else if (state.phoneStorageState.granted) {
            phoneStorageSettingsLauncher.launch(
                Intent(
                    Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                    Uri.parse("package:${context.packageName}")
                )
            )
        } else {
            legacyStoragePermissionLauncher.launch(Manifest.permission.READ_EXTERNAL_STORAGE)
        }
    }

    ResponsiveSettingsContainer(modifier = modifier) {
        if (!hasTargetHost) {
            NexusCapabilityBanner(
                title = "No PC selected",
                detail = "Pair or select a PC to adjust file and clipboard settings."
            )
        } else {
            Text(
                text = "Preferences for $targetHostName",
                style = MaterialTheme.typography.bodySmall,
                color = semantic.accent,
                modifier = Modifier.padding(start = 4.dp)
            )
        }

        SettingsSectionLabel("File transfers")
        NexusCard {
            NexusSettingsRow(
                title = "Auto-accept incoming files",
                subtitle = "Save files from $targetHostName without asking",
                trailingContent = {
                    NexusSwitch(
                        checked = state.autoAcceptForActiveHost,
                        enabled = hasTargetHost,
                        onCheckedChange = onAutoAcceptForActiveHostChanged
                    )
                }
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Save location",
                subtitle = "Downloads/Nexus",
                icon = NexusIcons.FolderOpen
            )
        }

        SettingsSectionLabel("Phone access")
        NexusCard {
            CompactPermissionRow(
                title = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) "All-files access" else "Storage access",
                subtitle = "Let $targetHostName browse phone folders",
                granted = state.phoneStorageState.granted,
                icon = NexusIcons.FolderOpen,
                onClick = openPhoneStorageAccessSettings
            )
            HorizontalDivider(color = semantic.cardBorder)
            CompactPermissionRow(
                title = "Photos and videos",
                subtitle = galleryAccessSummary.second,
                granted = galleryAccessSummary.first,
                icon = NexusIcons.Image,
                onClick = { galleryPermissionLauncher.launch(phoneGalleryPermissions()) }
            )
        }

        SettingsSectionLabel("Clipboard sync")
        NexusCard {
            NexusSettingsRow(
                title = "Sync clipboard",
                subtitle = "Share text & images with $targetHostName",
                trailingContent = {
                    NexusSwitch(
                        checked = state.clipboardSyncForActiveHost,
                        enabled = hasTargetHost,
                        onCheckedChange = onClipboardSyncForActiveHostChanged
                    )
                }
            )
            NexusExpandableSection(visible = state.clipboardSyncForActiveHost) {
                Column {
                    HorizontalDivider(color = semantic.cardBorder)
                    NexusSettingsRow(
                        title = "Auto-send in focus",
                        subtitle = "Send copied text while Nexus is open",
                        trailingContent = {
                            NexusSwitch(
                                checked = state.clipboardAutoSendForActiveHost,
                                enabled = hasTargetHost,
                                onCheckedChange = onClipboardAutoSendChanged
                            )
                        }
                    )
                    HorizontalDivider(color = semantic.cardBorder)
                    NexusSettingsRow(
                        title = "Auto-receive from PC",
                        subtitle = "Apply clips sent by $targetHostName",
                        trailingContent = {
                            NexusSwitch(
                                checked = state.clipboardAutoReceiveForActiveHost,
                                enabled = hasTargetHost,
                                onCheckedChange = onClipboardAutoReceiveChanged
                            )
                        }
                    )
                }
            }
        }
    }
}

@Composable
fun StoragePrivacySettingsScreen(
    state: NexusUiState,
    onClipboardHistoryEnabledChanged: (Boolean) -> Unit,
    onClearClipboardHistory: () -> Unit,
    onClearTransferHistory: () -> Unit,
    onNotificationHideContentChanged: (Boolean) -> Unit,
    onDeviceTelemetryForActiveHostChanged: (Boolean) -> Unit = {},
    onMediaControlsForActiveHostChanged: (Boolean) -> Unit = {},
    onMediaHideMetadataChanged: (Boolean) -> Unit = {},
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val activeHosts = remember(state.trustedHosts) { state.trustedHosts.filter { it.revokedAtUtc == null } }
    val targetHostId = state.activeHostDeviceId ?: state.selectedHostDeviceId ?: state.preferredHostDeviceId
    val targetHostName = state.activeHostName
        ?: activeHosts.firstOrNull { it.hostDeviceId == targetHostId }?.hostName
        ?: state.preferredHostName
        ?: activeHosts.firstOrNull()?.hostName
    var confirmClearClipboard by rememberSaveable { mutableStateOf(false) }
    var confirmClearTransfers by rememberSaveable { mutableStateOf(false) }

    if (confirmClearClipboard) {
        NexusConfirmDialog(
            title = "Clear clipboard history?",
            message = "This removes all saved clipboard history entries from encrypted storage. Trusted devices and security keys are not affected.",
            confirmLabel = "Clear clipboard history",
            isDestructive = true,
            onConfirm = {
                confirmClearClipboard = false
                onClearClipboardHistory()
            },
            onDismiss = { confirmClearClipboard = false }
        )
    }

    if (confirmClearTransfers) {
        NexusConfirmDialog(
            title = "Clear transfer history?",
            message = "This clears the transfer log only. Files already saved to Downloads/Nexus will remain on your phone.",
            confirmLabel = "Clear transfer history",
            isDestructive = true,
            onConfirm = {
                confirmClearTransfers = false
                onClearTransferHistory()
            },
            onDismiss = { confirmClearTransfers = false }
        )
    }

    ResponsiveSettingsContainer(modifier = modifier) {
        SettingsSectionLabel("Clipboard")
        NexusCard {
            NexusSettingsRow(
                title = "Encrypted clipboard history",
                subtitle = "Keep up to 50 recent clips on this phone",
                trailingContent = {
                    NexusSwitch(
                        checked = state.clipboardHistoryEnabled,
                        onCheckedChange = onClipboardHistoryEnabledChanged
                    )
                }
            )
            NexusExpandableSection(visible = state.clipboardHistoryEnabled || state.clipboardHistoryEntries.isNotEmpty()) {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    HorizontalDivider(color = semantic.cardBorder)
                    NexusSettingsRow(
                        title = "Saved entries",
                        subtitle = "${state.clipboardHistoryEntries.size} of 50",
                        icon = NexusIcons.Clipboard
                    )
                    if (state.clipboardHistoryEntries.isNotEmpty()) {
                        NexusSecondaryButton(
                            text = "Clear clipboard history",
                            isDanger = true,
                            onClick = { confirmClearClipboard = true },
                            modifier = Modifier.fillMaxWidth()
                        )
                    }
                }
            }
        }

        SettingsSectionLabel("Device & transfer data")
        NexusCard {
            NexusSettingsRow(
                title = "Share battery & device status",
                subtitle = if (targetHostName != null) {
                    "Battery %, charging & Android version with $targetHostName"
                } else {
                    "Select a PC to configure"
                },
                trailingContent = {
                    NexusSwitch(
                        checked = state.deviceTelemetryEnabledForActiveHost,
                        enabled = targetHostName != null,
                        onCheckedChange = onDeviceTelemetryForActiveHostChanged
                    )
                }
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Transfer log",
                subtitle = "${state.transferHistory.size} recorded transfer${if (state.transferHistory.size == 1) "" else "s"}",
                icon = NexusIcons.Storage
            )
            NexusExpandableSection(visible = state.transferHistory.isNotEmpty()) {
                NexusSecondaryButton(
                    text = "Clear transfer log",
                    isDanger = true,
                    onClick = { confirmClearTransfers = true },
                    modifier = Modifier.fillMaxWidth()
                )
            }
        }

        Text(
            text = "Notification & media privacy controls are in Permissions & Notifications.",
            style = MaterialTheme.typography.bodySmall,
            color = semantic.textMuted,
            modifier = Modifier.padding(horizontal = 4.dp, vertical = 2.dp)
        )
    }
}

@Composable
fun AboutNexusSettingsScreen(
    onOpenTroubleshoot: () -> Unit,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var showLicences by rememberSaveable { mutableStateOf(false) }

    val figtreeLicense = remember(showLicences) {
        if (!showLicences) ""
        else runCatching {
            context.assets.open("fonts/OFL.txt").bufferedReader().use { it.readText() }
        }.getOrDefault("Figtree font — SIL Open Font License 1.1.")
    }

    if (showLicences) {
        AlertDialog(
            onDismissRequest = { showLicences = false },
            containerColor = semantic.cardBackground,
            titleContentColor = semantic.textPrimary,
            textContentColor = semantic.textSecondary,
            shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
            title = { Text("Open-source licences", style = MaterialTheme.typography.titleLarge) },
            text = {
                Column(modifier = Modifier.height(320.dp).verticalScroll(rememberScrollState())) {
                    Text(
                        text = "Figtree Typography (SIL OFL 1.1)\n\n$figtreeLicense",
                        style = MaterialTheme.typography.bodySmall
                    )
                }
            },
            confirmButton = {
                TextButton(onClick = { showLicences = false }) {
                    Text("Close", color = semantic.accent, style = MaterialTheme.typography.labelLarge)
                }
            }
        )
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        NexusCard {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(14.dp)
            ) {
                WindowsPcIllustration(isConnected = true, width = 64.dp, height = 48.dp)
                Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    Text("Nexus", style = MaterialTheme.typography.titleLarge, color = semantic.textPrimary)
                    Text(
                        text = "Your phone and PC, connected.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = semantic.accent
                    )
                    Text(
                        text = "Version ${BuildConfig.VERSION_NAME} (${BuildConfig.VERSION_CODE})",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                }
            }
        }

        NexusCard {
            NexusSettingsRow(
                title = "Troubleshoot connection",
                subtitle = "Guided steps and advanced diagnostic export",
                icon = NexusIcons.Activity,
                showChevron = true,
                onClick = onOpenTroubleshoot
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Project repository",
                subtitle = "github.com/Shrees1ngh/Nexus",
                icon = NexusIcons.OpenExternal,
                showChevron = true,
                onClick = {
                    runCatching {
                        context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/Shrees1ngh/Nexus")))
                    }
                }
            )
            HorizontalDivider(color = semantic.cardBorder)
            NexusSettingsRow(
                title = "Open-source licences",
                subtitle = "Figtree (SIL OFL 1.1) and AndroidX libraries",
                icon = NexusIcons.Info,
                showChevron = true,
                onClick = { showLicences = true }
            )
        }
    }
}
