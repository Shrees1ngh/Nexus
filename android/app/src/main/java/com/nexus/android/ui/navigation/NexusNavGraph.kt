package com.nexus.android.ui.navigation

import android.net.Uri
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.widthIn
import androidx.compose.ui.Alignment
import androidx.compose.ui.res.painterResource
import com.nexus.android.R
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.NavigationRail
import androidx.compose.material3.NavigationRailItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.unit.dp
import androidx.navigation.NavGraph.Companion.findStartDestination
import androidx.navigation.NavType
import androidx.navigation.compose.NavHost
import androidx.navigation.compose.composable
import androidx.navigation.compose.currentBackStackEntryAsState
import androidx.navigation.compose.rememberNavController
import androidx.navigation.navArgument
import com.nexus.android.storage.ThemeMode
import com.nexus.android.ui.screens.DeviceDetailsScreen
import com.nexus.android.ui.screens.DiagnosticsScreen
import com.nexus.android.ui.screens.FilesScreen
import com.nexus.android.ui.screens.HomeDashboardScreen
import com.nexus.android.ui.screens.MyDevicesScreen
import com.nexus.android.ui.screens.NearbyDiscoveryScreen
import com.nexus.android.ui.screens.PairingScreen
import com.nexus.android.ui.screens.SettingsScreen
import com.nexus.android.ui.state.NexusUiState

object NexusRoutes {
    const val HOME = "home"
    const val DEVICES = "devices"
    const val FILES = "files"
    const val NEARBY = "nearby"
    const val SETTINGS = "settings"
    const val PAIRING = "pairing"
    const val DIAGNOSTICS = "diagnostics"
    const val DEVICE_DETAILS_PATTERN = "device_details/{hostId}"

    fun deviceDetails(hostId: String): String = "device_details/${Uri.encode(hostId)}"
}

private data class TopLevelDestination(
    val route: String,
    val label: String,
    val icon: ImageVector? = null
)

private val topLevelDestinations = listOf(
    TopLevelDestination(NexusRoutes.HOME, "Home", Icons.Filled.Home),
    TopLevelDestination(NexusRoutes.DEVICES, "Devices"),
    TopLevelDestination(NexusRoutes.FILES, "Files"),
    TopLevelDestination(NexusRoutes.SETTINGS, "Settings", Icons.Filled.Settings)
)

@Composable
private fun DestinationIcon(destination: TopLevelDestination) {
    if (destination.icon != null) {
        Icon(destination.icon, contentDescription = null)
    } else {
        val resource = if (destination.route == NexusRoutes.FILES) R.drawable.ic_files else R.drawable.ic_devices
        Icon(painterResource(resource), contentDescription = null)
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun NexusAppShell(
    state: NexusUiState,
    onConnectHost: (String) -> Unit,
    onDisconnect: () -> Unit,
    onTogglePreferred: (String, Boolean) -> Unit,
    onForgetHost: (String) -> Unit,
    onAutoConnectChanged: (Boolean) -> Unit,
    onBackgroundConnectivityChanged: (Boolean) -> Unit = {},
    onStartOnBootChanged: (Boolean) -> Unit = {},
    onCompanionPresenceChanged: (Boolean) -> Unit = {},
    onThemeModeChanged: (ThemeMode) -> Unit,
    onSubmitRawPayload: (String) -> Boolean,
    onClearPairingFeedback: () -> Unit,
    onRefreshDiscovery: () -> Unit,
    onSendPing: () -> Unit,
    onSendDiagnosticMessage: (String) -> Boolean,
    onClearLogs: () -> Unit,
    onBuildDiagnosticsExport: () -> String,
    onRequestCompanionAssociation: (String, (android.content.IntentSender) -> Unit, (String) -> Unit) -> Unit = { _, _, onUnavail -> onUnavail("Unavailable") },
    onCompanionAssociationCompleted: (Int?, String?) -> Unit = { _, _ -> },
    onRemoveCompanionAssociation: () -> Unit = {},
    onSetExplicitDiscovery: (Boolean) -> Unit = {},
    onAddSelectedFiles: (List<com.nexus.android.ui.state.SelectedAndroidFile>) -> Unit = {},
    onRemoveSelectedFile: (String) -> Unit = {},
    onClearSelectedFiles: () -> Unit = {},
    onSendSelectedFilesBatch: () -> Int = { 0 },
    onAcceptFileTransfer: (String) -> Boolean = { false },
    onRejectFileTransfer: (String) -> Boolean = { false },
    onCancelFileTransfer: (String) -> Unit = {},
    onRemoveQueuedTransfer: (String) -> Boolean = { false },
    onRetryTransfer: (String) -> Boolean = { false },
    onPauseTransfer: (String) -> Boolean = { false },
    onResumeTransfer: (String) -> Boolean = { false },
    onEnqueueFolder: (String) -> Int = { 0 },
    onCancelAllTransfers: () -> Unit = {},
    onAcceptIncomingBatch: (String) -> Unit = {},
    onRejectIncomingBatch: (String) -> Unit = {},
    onClearTransferHistory: () -> Unit = {},
    openFilesRequested: Boolean = false,
    onFilesOpened: () -> Unit = {},
    onAutoAcceptForActiveHostChanged: (Boolean) -> Unit = {},
    onClipboardSyncForActiveHostChanged: (Boolean) -> Unit = {},
    onClipboardAutoSendChanged: (Boolean) -> Unit = {},
    onClipboardAutoReceiveChanged: (Boolean) -> Unit = {},
    onSendClipboard: () -> Unit = {},
    onCopyReceivedClipboard: () -> Unit = {},
    onSaveClipboardImageToGallery: () -> Unit = {},
    onClipboardPausedChanged: (Boolean) -> Unit = {},
    onClipboardHistoryEnabledChanged: (Boolean) -> Unit = {},
    onCopyClipboardHistoryEntry: (com.nexus.android.clipboard.ClipboardHistoryEntry) -> Unit = {},
    onDeleteClipboardHistoryEntry: (String) -> Unit = {},
    onClearClipboardHistory: () -> Unit = {},
    onNotificationMirrorForActiveHostChanged: (Boolean) -> Unit = {},
    onNotificationMirrorPausedChanged: (Boolean) -> Unit = {},
    onNotificationHideContentChanged: (Boolean) -> Unit = {},
    onNotificationAllowedPackagesChanged: (Set<String>) -> Unit = {},
    onNotificationBlockedPackagesChanged: (Set<String>) -> Unit = {},
    onRefreshNotificationMirrorPermission: () -> Unit = {},
    onListInstalledMirrorableApps: () -> List<Pair<String, String>> = { emptyList() }
) {
    val navController = rememberNavController()
    val backStackEntry by navController.currentBackStackEntryAsState()
    val currentRoute = backStackEntry?.destination?.route
    val isTopLevel = topLevelDestinations.any { it.route == currentRoute }

    fun navigateTopLevel(route: String) {
        navController.navigate(route) {
            popUpTo(navController.graph.findStartDestination().id) { saveState = true }
            launchSingleTop = true
            restoreState = true
        }
    }

    androidx.compose.runtime.LaunchedEffect(openFilesRequested) {
        if (openFilesRequested) {
            navController.navigate(NexusRoutes.FILES) { launchSingleTop = true }
            onFilesOpened()
        }
    }

    val topTitle = when {
        currentRoute == NexusRoutes.NEARBY -> "Discovery"
        currentRoute == NexusRoutes.PAIRING -> "Pair Windows PC"
        currentRoute == NexusRoutes.DIAGNOSTICS -> "Advanced & Diagnostics"
        currentRoute?.startsWith("device_details") == true -> "Device Details"
        else -> null
    }

    BoxWithConstraints(modifier = Modifier.fillMaxSize()) {
        val useRail = maxWidth >= 600.dp

        Scaffold(
            topBar = {
                if (!isTopLevel && topTitle != null) {
                    TopAppBar(
                        title = { Text(topTitle) },
                        navigationIcon = {
                            IconButton(onClick = { navController.popBackStack() }) {
                                Icon(
                                    imageVector = Icons.AutoMirrored.Filled.ArrowBack,
                                    contentDescription = "Back"
                                )
                            }
                        }
                    )
                }
            },
            bottomBar = {
                if (!useRail && isTopLevel) {
                    NavigationBar {
                        topLevelDestinations.forEach { dest ->
                            NavigationBarItem(
                                selected = currentRoute == dest.route,
                                onClick = { navigateTopLevel(dest.route) },
                                icon = { DestinationIcon(dest) },
                                label = { Text(dest.label) }
                            )
                        }
                    }
                }
            }
        ) { innerPadding ->
            Row(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(innerPadding)
            ) {
                if (useRail && isTopLevel) {
                    NavigationRail {
                        topLevelDestinations.forEach { dest ->
                            NavigationRailItem(
                                selected = currentRoute == dest.route,
                                onClick = { navigateTopLevel(dest.route) },
                                icon = { DestinationIcon(dest) },
                                label = { Text(dest.label) }
                            )
                        }
                    }
                }

                Box(Modifier.weight(1f), contentAlignment = Alignment.TopCenter) {
                NavHost(
                    navController = navController,
                    startDestination = NexusRoutes.HOME,
                    enterTransition = { fadeIn(tween(160)) + slideInVertically(tween(180)) { it / 48 } },
                    exitTransition = { fadeOut(tween(90)) },
                    modifier = Modifier.widthIn(max = 760.dp).fillMaxSize()
                ) {
                    composable(NexusRoutes.HOME) {
                        HomeDashboardScreen(
                            state = state,
                            onConnectHost = onConnectHost,
                            onOpenDevices = { navigateTopLevel(NexusRoutes.DEVICES) },
                            onOpenFiles = { navController.navigate(NexusRoutes.FILES) { launchSingleTop = true } },
                            onDisconnect = onDisconnect,
                            onOpenPairing = { navController.navigate(NexusRoutes.PAIRING) },
                            onOpenNearby = { navController.navigate(NexusRoutes.NEARBY) },
                            onEnableBackgroundConnectivity = { onBackgroundConnectivityChanged(true) },
                            onRequestCompanionAssociation = onRequestCompanionAssociation,
                            onCompanionAssociationCompleted = onCompanionAssociationCompleted
                        )
                    }

                    composable(NexusRoutes.FILES) {
                        FilesScreen(
                            state = state,
                            onAddSelectedFiles = onAddSelectedFiles,
                            onRemoveSelectedFile = onRemoveSelectedFile,
                            onClearSelectedFiles = onClearSelectedFiles,
                            onSendSelectedFilesBatch = onSendSelectedFilesBatch,
                            onAcceptFileTransfer = onAcceptFileTransfer,
                            onRejectFileTransfer = onRejectFileTransfer,
                            onCancelFileTransfer = onCancelFileTransfer,
                            onRemoveQueuedTransfer = onRemoveQueuedTransfer,
                            onRetryTransfer = onRetryTransfer,
                            onPauseTransfer = onPauseTransfer,
                            onResumeTransfer = onResumeTransfer,
                            onEnqueueFolder = onEnqueueFolder,
                            onCancelAllTransfers = onCancelAllTransfers,
                            onAcceptIncomingBatch = onAcceptIncomingBatch,
                            onRejectIncomingBatch = onRejectIncomingBatch,
                            onClearTransferHistory = onClearTransferHistory,
                            onAutoAcceptForActiveHostChanged = onAutoAcceptForActiveHostChanged,
                            onClipboardSyncForActiveHostChanged = onClipboardSyncForActiveHostChanged,
                            onClipboardAutoSendChanged = onClipboardAutoSendChanged,
                            onClipboardAutoReceiveChanged = onClipboardAutoReceiveChanged,
                            onSendClipboard = onSendClipboard,
                            onCopyReceivedClipboard = onCopyReceivedClipboard,
                            onSaveClipboardImageToGallery = onSaveClipboardImageToGallery,
                            onClipboardPausedChanged = onClipboardPausedChanged,
                            onClipboardHistoryEnabledChanged = onClipboardHistoryEnabledChanged,
                            onCopyClipboardHistoryEntry = onCopyClipboardHistoryEntry,
                            onDeleteClipboardHistoryEntry = onDeleteClipboardHistoryEntry,
                            onClearClipboardHistory = onClearClipboardHistory
                        )
                    }

                    composable(NexusRoutes.DEVICES) {
                        MyDevicesScreen(
                            state = state,
                            onConnect = onConnectHost,
                            onDisconnect = onDisconnect,
                            onTogglePreferred = { host ->
                                onTogglePreferred(host.hostDeviceId, !host.isPreferred)
                            },
                            onOpenDetails = { hostId ->
                                navController.navigate(NexusRoutes.deviceDetails(hostId))
                            },
                            onForgetHost = onForgetHost,
                            onOpenPairing = { navController.navigate(NexusRoutes.PAIRING) }
                        )
                    }

                    composable(NexusRoutes.NEARBY) {
                        androidx.compose.runtime.DisposableEffect(Unit) {
                            onSetExplicitDiscovery(true)
                            onDispose { onSetExplicitDiscovery(false) }
                        }
                        NearbyDiscoveryScreen(
                            state = state,
                            onRefresh = onRefreshDiscovery,
                            onConnectPaired = onConnectHost,
                            onOpenPairing = { navController.navigate(NexusRoutes.PAIRING) }
                        )
                    }

                    composable(NexusRoutes.SETTINGS) {
                        SettingsScreen(
                            state = state,
                            onAutoConnectChanged = onAutoConnectChanged,
                            onBackgroundConnectivityChanged = onBackgroundConnectivityChanged,
                            onStartOnBootChanged = onStartOnBootChanged,
                            onCompanionPresenceChanged = onCompanionPresenceChanged,
                            onThemeModeChanged = onThemeModeChanged,
                            onOpenDiagnostics = { navController.navigate(NexusRoutes.DIAGNOSTICS) },
                            onNotificationMirrorForActiveHostChanged = onNotificationMirrorForActiveHostChanged,
                            onNotificationMirrorPausedChanged = onNotificationMirrorPausedChanged,
                            onNotificationHideContentChanged = onNotificationHideContentChanged,
                            onNotificationAllowedPackagesChanged = onNotificationAllowedPackagesChanged,
                            onNotificationBlockedPackagesChanged = onNotificationBlockedPackagesChanged,
                            onRefreshNotificationMirrorPermission = onRefreshNotificationMirrorPermission,
                            onListInstalledMirrorableApps = onListInstalledMirrorableApps
                        )
                    }

                    composable(NexusRoutes.PAIRING) {
                        PairingScreen(
                            state = state,
                            onSubmitRawPayload = onSubmitRawPayload,
                            onClearFeedback = onClearPairingFeedback,
                            onDone = { navController.popBackStack() }
                        )
                    }

                    composable(NexusRoutes.DIAGNOSTICS) {
                        DiagnosticsScreen(
                            state = state,
                            onSendPing = onSendPing,
                            onSendMessage = onSendDiagnosticMessage,
                            onClearLogs = onClearLogs,
                            onBuildExport = onBuildDiagnosticsExport,
                            onStartOnBootChanged = onStartOnBootChanged,
                            onRequestCompanionAssociation = onRequestCompanionAssociation,
                            onCompanionAssociationCompleted = onCompanionAssociationCompleted,
                            onRemoveCompanionAssociation = onRemoveCompanionAssociation
                        )
                    }

                    composable(
                        route = NexusRoutes.DEVICE_DETAILS_PATTERN,
                        arguments = listOf(navArgument("hostId") { type = NavType.StringType })
                    ) { entry ->
                        val encoded = entry.arguments?.getString("hostId").orEmpty()
                        val hostId = Uri.decode(encoded)
                        DeviceDetailsScreen(
                            hostDeviceId = hostId,
                            state = state,
                            onConnect = onConnectHost,
                            onDisconnect = onDisconnect,
                            onTogglePreferred = onTogglePreferred,
                            onForgetHost = onForgetHost,
                            onNavigateBack = { navController.popBackStack() }
                        )
                    }
                }
                }
            }
        }
    }
}
