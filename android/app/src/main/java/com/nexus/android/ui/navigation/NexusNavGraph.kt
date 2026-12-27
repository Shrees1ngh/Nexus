package com.nexus.android.ui.navigation

import android.net.Uri
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.displayCutout
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.union
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationRail
import androidx.compose.material3.NavigationRailItem
import androidx.compose.material3.NavigationRailItemDefaults
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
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
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.navigation.NavGraph.Companion.findStartDestination
import androidx.navigation.NavType
import androidx.navigation.compose.NavHost
import androidx.navigation.compose.composable
import androidx.navigation.compose.currentBackStackEntryAsState
import androidx.navigation.compose.rememberNavController
import androidx.navigation.navArgument
import com.nexus.android.clipboard.ClipboardHistoryEntry
import com.nexus.android.storage.ThemeMode
import com.nexus.android.ui.components.NexusDoodleBackground
import com.nexus.android.ui.components.WindowsPcIllustration
import com.nexus.android.ui.screens.AboutNexusSettingsScreen
import com.nexus.android.ui.screens.AppearanceSettingsScreen
import com.nexus.android.ui.screens.ClipboardScreen
import com.nexus.android.ui.screens.DeviceDetailsScreen
import com.nexus.android.ui.screens.DiagnosticsScreen
import com.nexus.android.ui.screens.FilesScreen
import com.nexus.android.ui.screens.FilesSyncSettingsScreen
import com.nexus.android.ui.screens.GeneralSettingsScreen
import com.nexus.android.ui.screens.HomeDashboardScreen
import com.nexus.android.ui.screens.MyDevicesScreen
import com.nexus.android.ui.screens.NearbyDiscoveryScreen
import com.nexus.android.ui.screens.OnboardingScreen
import com.nexus.android.ui.screens.PairingScreen
import com.nexus.android.ui.screens.PermissionsNotificationsSettingsScreen
import com.nexus.android.ui.screens.SettingsCategory
import com.nexus.android.ui.screens.SettingsScreen
import com.nexus.android.ui.screens.StoragePrivacySettingsScreen
import com.nexus.android.ui.screens.ToolsScreen
import com.nexus.android.ui.screens.PcRemoteMode
import com.nexus.android.ui.screens.PcRemoteScreen
import com.nexus.android.ui.screens.ScreenMirrorScreen
import com.nexus.android.ui.screens.PcDisplayViewerScreen
import com.nexus.android.ui.screens.WebcamScreen
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.SelectedAndroidFile
import com.nexus.android.ui.state.StartupState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusMotion
import com.nexus.android.ui.theme.NexusTokens
import com.nexus.android.ui.theme.isReducedMotionActive
import com.nexus.android.ui.theme.nexusPressScale

object NexusRoutes {
    const val HOME = "home"
    const val FILES = "files"
    const val CLIPBOARD = "clipboard"
    const val TOOLS = "tools"
    const val SETTINGS = "settings"

    const val DEVICES = "devices"
    const val NEARBY = "nearby"
    const val PAIRING = "pairing"
    const val DIAGNOSTICS = "diagnostics"
    const val WEBCAM = "tools/webcam"
    const val PC_REMOTE = "tools/pc_remote"
    const val PC_REMOTE_WITH_MODE = "tools/pc_remote?mode={mode}"
    const val AUDIO_MEDIA_WITH_MODE = "tools/audio_media?mode={mode}"
    const val SYSTEM_POWER_WITH_ACTION = "tools/system_power?action={action}"
    const val SCREEN_MIRROR = "tools/screen_mirror"
    const val PC_DISPLAY = "tools/pc_display"
    const val PRODUCTIVITY_WITH_TAB = "tools/productivity?tab={tab}"
    const val DEVICE_DETAILS_PATTERN = "device_details/{hostId}"
    const val SETTINGS_APPEARANCE = "settings/appearance"
    const val SETTINGS_GENERAL = "settings/general"
    const val SETTINGS_PERMISSIONS = "settings/permissions"
    const val SETTINGS_FILES_SYNC = "settings/files_sync"
    const val SETTINGS_STORAGE_PRIVACY = "settings/storage_privacy"
    const val SETTINGS_ABOUT = "settings/about"

    fun deviceDetails(hostId: String): String = "device_details/${Uri.encode(hostId)}"
    fun pcRemote(mode: PcRemoteMode = PcRemoteMode.ALL): String = "tools/pc_remote?mode=${mode.routeArg}"
    fun audioMedia(mode: String? = null): String = "tools/audio_media?mode=${Uri.encode(mode.orEmpty())}"
    fun systemPower(action: String? = null): String = "tools/system_power?action=${Uri.encode(action.orEmpty())}"
    fun productivity(tab: String = "continuity"): String = "tools/productivity?tab=${Uri.encode(tab)}"
}

private data class TopLevelDestination(
    val route: String,
    val label: String,
    val icon: ImageVector
)

private val topLevelDestinations = listOf(
    TopLevelDestination(NexusRoutes.HOME, "Home", NexusIcons.Home),
    TopLevelDestination(NexusRoutes.FILES, "Files", NexusIcons.Files),
    TopLevelDestination(NexusRoutes.CLIPBOARD, "Clipboard", NexusIcons.Clipboard),
    TopLevelDestination(NexusRoutes.TOOLS, "Tools", NexusIcons.Tools),
    TopLevelDestination(NexusRoutes.SETTINGS, "Settings", NexusIcons.Settings)
)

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
    @Suppress("UNUSED_PARAMETER") onCompanionPresenceChanged: (Boolean) -> Unit = {},
    onThemeModeChanged: (ThemeMode) -> Unit,
    onDoodlePatternChanged: (Boolean) -> Unit = {},
    onDoodleInteractiveChanged: (Boolean) -> Unit = {},
    onReducedMotionChanged: (Boolean) -> Unit = {},
    onDismissOnboarding: () -> Unit = {},
    onSubmitRawPayload: (String) -> Boolean,
    onClearPairingFeedback: () -> Unit,
    onRefreshDiscovery: () -> Unit,
    onSendPing: () -> Unit,
    onClearLogs: () -> Unit,
    onBuildDiagnosticsExport: () -> String,
    onRequestCompanionAssociation: (String, (android.content.IntentSender) -> Unit, (String) -> Unit) -> Unit = { _, _, onUnavail -> onUnavail("Unavailable") },
    onCompanionAssociationCompleted: (Int?, String?) -> Unit = { _, _ -> },
    onRemoveCompanionAssociation: () -> Unit = {},
    onSetExplicitDiscovery: (Boolean) -> Unit = {},
    onAddSelectedFiles: (List<SelectedAndroidFile>) -> Unit = {},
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
    onRefreshPhoneStorageAccess: () -> Unit = {},
    onEnsurePcStorageLoaded: () -> Unit = {},
    onNavigatePcStorageTo: (String) -> Unit = {},
    onNavigatePcStorageBack: () -> Unit = {},
    onNavigatePcStorageForward: () -> Unit = {},
    onNavigatePcStorageUp: () -> Unit = {},
    onRefreshPcStorage: () -> Unit = {},
    onDownloadPcStoragePaths: (List<String>) -> Boolean = { false },
    openFilesRequested: Boolean = false,
    onFilesOpened: () -> Unit = {},
    openWebcamRequested: Boolean = false,
    onWebcamOpened: () -> Unit = {},
    onEnterWebcamPip: () -> Unit = {},
    isInPip: Boolean = false,
    onAutoAcceptForActiveHostChanged: (Boolean) -> Unit = {},
    onClipboardSyncForActiveHostChanged: (Boolean) -> Unit = {},
    onClipboardAutoSendChanged: (Boolean) -> Unit = {},
    onClipboardAutoReceiveChanged: (Boolean) -> Unit = {},
    onSendClipboard: () -> Unit = {},
    onCopyReceivedClipboard: () -> Unit = {},
    onSaveClipboardImageToGallery: () -> Unit = {},
    onClipboardPausedChanged: (Boolean) -> Unit = {},
    onClipboardHistoryEnabledChanged: (Boolean) -> Unit = {},
    onCopyClipboardHistoryEntry: (ClipboardHistoryEntry) -> Unit = {},
    onDeleteClipboardHistoryEntry: (String) -> Unit = {},
    onClearClipboardHistory: () -> Unit = {},
    onNotificationMirrorForActiveHostChanged: (Boolean) -> Unit = {},
    onNotificationMirrorPausedChanged: (Boolean) -> Unit = {},
    onNotificationHideContentChanged: (Boolean) -> Unit = {},
    onNotificationAllowedPackagesChanged: (Set<String>) -> Unit = {},
    onNotificationBlockedPackagesChanged: (Set<String>) -> Unit = {},
    onNotificationAllowlistModeChanged: (Boolean) -> Unit = {},
    onDismissPendingNotificationEnableRequest: () -> Unit = {},
    onRefreshNotificationMirrorPermission: () -> Unit = {},
    onListInstalledMirrorableApps: () -> List<Pair<String, String>> = { emptyList() },
    onDeviceTelemetryForHostChanged: (String, Boolean) -> Unit = { _, _ -> },
    onDeviceTelemetryForActiveHostChanged: (Boolean) -> Unit = {},
    onMediaControlsForHostChanged: (String, Boolean) -> Unit = { _, _ -> },
    onMediaControlsForActiveHostChanged: (Boolean) -> Unit = {},
    onMediaSharingPausedChanged: (Boolean) -> Unit = {},
    onMediaHideMetadataChanged: (Boolean) -> Unit = {},
    onDeviceControlsForHostChanged: (String, Boolean) -> Unit = { _, _ -> },
    onDeviceControlsForActiveHostChanged: (Boolean) -> Unit = {},
    onRefreshDeviceControlsPermission: () -> Unit = {},
    onFindPhoneForHostChanged: (String, Boolean) -> Unit = { _, _ -> },
    onStopFindPhoneAlert: () -> Unit = {},
    onCallsForActiveHostChanged: (Boolean) -> Unit = {},
    onRefreshCallsPermission: () -> Unit = {},
    pcRemoteController: com.nexus.android.pcremote.PcRemoteController? = null,
    pcDisplayController: com.nexus.android.pcdisplay.PcDisplayController? = null
) {
    val semantic = LocalNexusSemanticColors.current
    val reducedMotion = isReducedMotionActive()
    val wallpaperMultiplier = if (state.startupState == StartupState.NEEDS_ONBOARDING) 0.45f else 1f

    NexusDoodleBackground(
        patternEnabled = state.doodlePatternEnabled && state.startupState != StartupState.INITIALIZING,
        interactiveEnabled = state.doodleInteractiveEnabled,
        reducedMotion = reducedMotion,
        opacityMultiplier = wallpaperMultiplier,
        modifier = Modifier
            .fillMaxSize()
            .background(semantic.background)
    ) {
        when (state.startupState) {
            StartupState.INITIALIZING -> {
                NexusStartupSurface()
            }
            StartupState.NEEDS_ONBOARDING -> {
                OnboardingFlow(
                    state = state,
                    onSubmitRawPayload = onSubmitRawPayload,
                    onClearPairingFeedback = onClearPairingFeedback,
                    onDismissOnboarding = onDismissOnboarding
                )
            }
            StartupState.READY -> {
                NexusMainScaffold(
                    state = state,
                    onConnectHost = onConnectHost,
                    onDisconnect = onDisconnect,
                    onTogglePreferred = onTogglePreferred,
                    onForgetHost = onForgetHost,
                    onAutoConnectChanged = onAutoConnectChanged,
                    onBackgroundConnectivityChanged = onBackgroundConnectivityChanged,
                    onStartOnBootChanged = onStartOnBootChanged,
                    onThemeModeChanged = onThemeModeChanged,
                    onDoodlePatternChanged = onDoodlePatternChanged,
                    onDoodleInteractiveChanged = onDoodleInteractiveChanged,
                    onReducedMotionChanged = onReducedMotionChanged,
                    onSubmitRawPayload = onSubmitRawPayload,
                    onClearPairingFeedback = onClearPairingFeedback,
                    onRefreshDiscovery = onRefreshDiscovery,
                    onSendPing = onSendPing,
                    onClearLogs = onClearLogs,
                    onBuildDiagnosticsExport = onBuildDiagnosticsExport,
                    onRequestCompanionAssociation = onRequestCompanionAssociation,
                    onCompanionAssociationCompleted = onCompanionAssociationCompleted,
                    onRemoveCompanionAssociation = onRemoveCompanionAssociation,
                    onSetExplicitDiscovery = onSetExplicitDiscovery,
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
                    onRefreshPhoneStorageAccess = onRefreshPhoneStorageAccess,
                    onEnsurePcStorageLoaded = onEnsurePcStorageLoaded,
                    onNavigatePcStorageTo = onNavigatePcStorageTo,
                    onNavigatePcStorageBack = onNavigatePcStorageBack,
                    onNavigatePcStorageForward = onNavigatePcStorageForward,
                    onNavigatePcStorageUp = onNavigatePcStorageUp,
                    onRefreshPcStorage = onRefreshPcStorage,
                    onDownloadPcStoragePaths = onDownloadPcStoragePaths,
                    openFilesRequested = openFilesRequested,
                    onFilesOpened = onFilesOpened,
                    openWebcamRequested = openWebcamRequested,
                    onWebcamOpened = onWebcamOpened,
                    onEnterWebcamPip = onEnterWebcamPip,
                    isInPip = isInPip,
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
                    onClearClipboardHistory = onClearClipboardHistory,
                    onNotificationMirrorForActiveHostChanged = onNotificationMirrorForActiveHostChanged,
                    onNotificationMirrorPausedChanged = onNotificationMirrorPausedChanged,
                    onNotificationHideContentChanged = onNotificationHideContentChanged,
                    onNotificationAllowedPackagesChanged = onNotificationAllowedPackagesChanged,
                    onNotificationBlockedPackagesChanged = onNotificationBlockedPackagesChanged,
                    onNotificationAllowlistModeChanged = onNotificationAllowlistModeChanged,
                    onDismissPendingNotificationEnableRequest = onDismissPendingNotificationEnableRequest,
                    onRefreshNotificationMirrorPermission = onRefreshNotificationMirrorPermission,
                    onListInstalledMirrorableApps = onListInstalledMirrorableApps,
                    onDeviceTelemetryForHostChanged = onDeviceTelemetryForHostChanged,
                    onDeviceTelemetryForActiveHostChanged = onDeviceTelemetryForActiveHostChanged,
                    onMediaControlsForHostChanged = onMediaControlsForHostChanged,
                    onMediaControlsForActiveHostChanged = onMediaControlsForActiveHostChanged,
                    onMediaSharingPausedChanged = onMediaSharingPausedChanged,
                    onMediaHideMetadataChanged = onMediaHideMetadataChanged,
                    onDeviceControlsForHostChanged = onDeviceControlsForHostChanged,
                    onDeviceControlsForActiveHostChanged = onDeviceControlsForActiveHostChanged,
                    onRefreshDeviceControlsPermission = onRefreshDeviceControlsPermission,
                    onFindPhoneForHostChanged = onFindPhoneForHostChanged,
                    onStopFindPhoneAlert = onStopFindPhoneAlert,
                    onCallsForActiveHostChanged = onCallsForActiveHostChanged,
                    onRefreshCallsPermission = onRefreshCallsPermission,
                    pcRemoteController = pcRemoteController,
                    pcDisplayController = pcDisplayController
                )
            }
        }
    }
}

@Composable
private fun NexusStartupSurface() {
    val semantic = LocalNexusSemanticColors.current
    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(semantic.background)
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun OnboardingFlow(
    state: NexusUiState,
    onSubmitRawPayload: (String) -> Boolean,
    onClearPairingFeedback: () -> Unit,
    onDismissOnboarding: () -> Unit
) {
    val semantic = LocalNexusSemanticColors.current
    var showPairing by rememberSaveable { mutableStateOf(false) }

    Scaffold(
        containerColor = Color.Transparent,
        contentWindowInsets = WindowInsets.statusBars.union(WindowInsets.displayCutout),
        topBar = {
            if (showPairing) {
                TopAppBar(
                    title = {
                        Text(
                            text = "Pair Windows PC",
                            style = MaterialTheme.typography.titleLarge,
                            color = semantic.textPrimary
                        )
                    },
                    navigationIcon = {
                        IconButton(onClick = { showPairing = false }) {
                            Icon(
                                imageVector = NexusIcons.ChevronLeft,
                                contentDescription = "Back",
                                tint = semantic.textPrimary
                            )
                        }
                    },
                    colors = TopAppBarDefaults.topAppBarColors(
                        containerColor = semantic.background.copy(alpha = 0.92f),
                        titleContentColor = semantic.textPrimary
                    )
                )
            }
        }
    ) { innerPadding ->
        Box(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding)
                .navigationBarsPadding(),
            contentAlignment = Alignment.TopCenter
        ) {
            Box(modifier = Modifier.widthIn(max = 600.dp).fillMaxSize()) {
                if (showPairing) {
                    PairingScreen(
                        state = state,
                        onSubmitRawPayload = onSubmitRawPayload,
                        onClearFeedback = onClearPairingFeedback,
                        onDone = onDismissOnboarding
                    )
                } else {
                    OnboardingScreen(
                        onPairWithPc = { showPairing = true },
                        onContinueWithoutPairing = onDismissOnboarding
                    )
                }
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun NexusMainScaffold(
    state: NexusUiState,
    onConnectHost: (String) -> Unit,
    onDisconnect: () -> Unit,
    onTogglePreferred: (String, Boolean) -> Unit,
    onForgetHost: (String) -> Unit,
    onAutoConnectChanged: (Boolean) -> Unit,
    onBackgroundConnectivityChanged: (Boolean) -> Unit,
    onStartOnBootChanged: (Boolean) -> Unit,
    onThemeModeChanged: (ThemeMode) -> Unit,
    onDoodlePatternChanged: (Boolean) -> Unit,
    onDoodleInteractiveChanged: (Boolean) -> Unit,
    onReducedMotionChanged: (Boolean) -> Unit,
    onSubmitRawPayload: (String) -> Boolean,
    onClearPairingFeedback: () -> Unit,
    onRefreshDiscovery: () -> Unit,
    onSendPing: () -> Unit,
    onClearLogs: () -> Unit,
    onBuildDiagnosticsExport: () -> String,
    onRequestCompanionAssociation: (String, (android.content.IntentSender) -> Unit, (String) -> Unit) -> Unit,
    onCompanionAssociationCompleted: (Int?, String?) -> Unit,
    onRemoveCompanionAssociation: () -> Unit,
    onSetExplicitDiscovery: (Boolean) -> Unit,
    onAddSelectedFiles: (List<SelectedAndroidFile>) -> Unit,
    onRemoveSelectedFile: (String) -> Unit,
    onClearSelectedFiles: () -> Unit,
    onSendSelectedFilesBatch: () -> Int,
    onAcceptFileTransfer: (String) -> Boolean,
    onRejectFileTransfer: (String) -> Boolean,
    onCancelFileTransfer: (String) -> Unit,
    onRemoveQueuedTransfer: (String) -> Boolean,
    onRetryTransfer: (String) -> Boolean,
    onPauseTransfer: (String) -> Boolean,
    onResumeTransfer: (String) -> Boolean,
    onEnqueueFolder: (String) -> Int,
    onCancelAllTransfers: () -> Unit,
    onAcceptIncomingBatch: (String) -> Unit,
    onRejectIncomingBatch: (String) -> Unit,
    onClearTransferHistory: () -> Unit,
    onRefreshPhoneStorageAccess: () -> Unit,
    onEnsurePcStorageLoaded: () -> Unit,
    onNavigatePcStorageTo: (String) -> Unit,
    onNavigatePcStorageBack: () -> Unit,
    onNavigatePcStorageForward: () -> Unit,
    onNavigatePcStorageUp: () -> Unit,
    onRefreshPcStorage: () -> Unit,
    onDownloadPcStoragePaths: (List<String>) -> Boolean,
    openFilesRequested: Boolean,
    onFilesOpened: () -> Unit,
    openWebcamRequested: Boolean,
    onWebcamOpened: () -> Unit,
    onEnterWebcamPip: () -> Unit,
    isInPip: Boolean,
    onAutoAcceptForActiveHostChanged: (Boolean) -> Unit,
    onClipboardSyncForActiveHostChanged: (Boolean) -> Unit,
    onClipboardAutoSendChanged: (Boolean) -> Unit,
    onClipboardAutoReceiveChanged: (Boolean) -> Unit,
    onSendClipboard: () -> Unit,
    onCopyReceivedClipboard: () -> Unit,
    onSaveClipboardImageToGallery: () -> Unit,
    onClipboardPausedChanged: (Boolean) -> Unit,
    onClipboardHistoryEnabledChanged: (Boolean) -> Unit,
    onCopyClipboardHistoryEntry: (ClipboardHistoryEntry) -> Unit,
    onDeleteClipboardHistoryEntry: (String) -> Unit,
    onClearClipboardHistory: () -> Unit,
    onNotificationMirrorForActiveHostChanged: (Boolean) -> Unit,
    onNotificationMirrorPausedChanged: (Boolean) -> Unit,
    onNotificationHideContentChanged: (Boolean) -> Unit,
    onNotificationAllowedPackagesChanged: (Set<String>) -> Unit,
    onNotificationBlockedPackagesChanged: (Set<String>) -> Unit,
    onNotificationAllowlistModeChanged: (Boolean) -> Unit,
    onDismissPendingNotificationEnableRequest: () -> Unit,
    onRefreshNotificationMirrorPermission: () -> Unit,
    onListInstalledMirrorableApps: () -> List<Pair<String, String>>,
    onDeviceTelemetryForHostChanged: (String, Boolean) -> Unit,
    onDeviceTelemetryForActiveHostChanged: (Boolean) -> Unit,
    onMediaControlsForHostChanged: (String, Boolean) -> Unit,
    onMediaControlsForActiveHostChanged: (Boolean) -> Unit,
    onMediaSharingPausedChanged: (Boolean) -> Unit,
    onMediaHideMetadataChanged: (Boolean) -> Unit,
    onDeviceControlsForHostChanged: (String, Boolean) -> Unit,
    onDeviceControlsForActiveHostChanged: (Boolean) -> Unit,
    onRefreshDeviceControlsPermission: () -> Unit,
    onFindPhoneForHostChanged: (String, Boolean) -> Unit,
    onStopFindPhoneAlert: () -> Unit,
    onCallsForActiveHostChanged: (Boolean) -> Unit,
    onRefreshCallsPermission: () -> Unit,
    pcRemoteController: com.nexus.android.pcremote.PcRemoteController?,
    pcDisplayController: com.nexus.android.pcdisplay.PcDisplayController?
) {
    val semantic = LocalNexusSemanticColors.current
    val reducedMotion = isReducedMotionActive()
    val navController = rememberNavController()
    val backStackEntry by navController.currentBackStackEntryAsState()
    val currentRoute = backStackEntry?.destination?.route
    val isTopLevel = topLevelDestinations.any { it.route == currentRoute }

    fun navigateTopLevel(route: String) {
        if (currentRoute == route) return
        navController.navigate(route) {
            popUpTo(navController.graph.findStartDestination().id) { saveState = true }
            launchSingleTop = true
            restoreState = true
        }
    }

    LaunchedEffect(openFilesRequested) {
        if (openFilesRequested) {
            navigateTopLevel(NexusRoutes.FILES)
            onFilesOpened()
        }
    }

    LaunchedEffect(openWebcamRequested) {
        if (openWebcamRequested) {
            navController.navigate(NexusRoutes.WEBCAM) { launchSingleTop = true }
            onWebcamOpened()
        }
    }

    val topTitle = when {
        currentRoute == NexusRoutes.DEVICES -> "My devices"
        currentRoute == NexusRoutes.NEARBY -> "Nearby PCs"
        currentRoute == NexusRoutes.PAIRING -> "Pair Windows PC"
        currentRoute == NexusRoutes.DIAGNOSTICS -> "Troubleshoot connection"
        currentRoute == NexusRoutes.SETTINGS_APPEARANCE -> "Appearance"
        currentRoute == NexusRoutes.SETTINGS_GENERAL -> "General"
        currentRoute == NexusRoutes.SETTINGS_PERMISSIONS -> "Permissions & Notifications"
        currentRoute == NexusRoutes.SETTINGS_FILES_SYNC -> "Files & Sync"
        currentRoute == NexusRoutes.SETTINGS_STORAGE_PRIVACY -> "Storage & Privacy"
        currentRoute == NexusRoutes.SETTINGS_ABOUT -> "About Nexus"
        currentRoute?.startsWith("device_details") == true -> "Device details"
        else -> null
    }

    BoxWithConstraints(modifier = Modifier.fillMaxSize()) {
        val useRail = maxWidth >= 600.dp

        Scaffold(
            containerColor = Color.Transparent,
            contentWindowInsets = if (isInPip) {
                WindowInsets(0, 0, 0, 0)
            } else {
                WindowInsets.statusBars.union(WindowInsets.displayCutout)
            },
            topBar = {
                if (!isTopLevel && topTitle != null) {
                    TopAppBar(
                        title = {
                            Text(
                                text = topTitle,
                                style = MaterialTheme.typography.titleLarge,
                                color = semantic.textPrimary
                            )
                        },
                        navigationIcon = {
                            IconButton(onClick = { navController.popBackStack() }) {
                                Icon(
                                    imageVector = NexusIcons.ChevronLeft,
                                    contentDescription = "Back",
                                    tint = semantic.textPrimary
                                )
                            }
                        },
                        colors = TopAppBarDefaults.topAppBarColors(
                            containerColor = semantic.background.copy(alpha = 0.94f),
                            titleContentColor = semantic.textPrimary
                        )
                    )
                }
            },
            bottomBar = {
                if (!useRail && isTopLevel) {
                    NexusBottomNavigationBar(
                        currentRoute = currentRoute,
                        onSelect = ::navigateTopLevel
                    )
                }
            }
        ) { innerPadding ->
            Row(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(innerPadding)
            ) {
                if (useRail && isTopLevel) {
                    NavigationRail(
                        containerColor = semantic.railBackground,
                        contentColor = semantic.textPrimary,
                        modifier = Modifier.windowInsetsPadding(WindowInsets.statusBars)
                    ) {
                        topLevelDestinations.forEach { dest ->
                            val selected = currentRoute == dest.route
                            NavigationRailItem(
                                selected = selected,
                                onClick = { navigateTopLevel(dest.route) },
                                icon = {
                                    Icon(
                                        imageVector = dest.icon,
                                        contentDescription = null,
                                        modifier = Modifier.size(NexusTokens.NavIconSize)
                                    )
                                },
                                label = {
                                    Text(
                                        text = dest.label,
                                        style = MaterialTheme.typography.labelSmall,
                                        maxLines = 1
                                    )
                                },
                                colors = NavigationRailItemDefaults.colors(
                                    selectedIconColor = semantic.accent,
                                    selectedTextColor = semantic.accent,
                                    indicatorColor = semantic.selectedBackground,
                                    unselectedIconColor = semantic.textSecondary,
                                    unselectedTextColor = semantic.textSecondary
                                )
                            )
                        }
                    }
                }

                Box(
                    modifier = Modifier.weight(1f),
                    contentAlignment = Alignment.TopCenter
                ) {
                    NavHost(
                        navController = navController,
                        startDestination = NexusRoutes.HOME,
                        enterTransition = { NexusMotion.pageEnter(reducedMotion) },
                        exitTransition = { NexusMotion.pageExit(reducedMotion) },
                        popEnterTransition = { NexusMotion.pageEnter(reducedMotion) },
                        popExitTransition = { NexusMotion.pageExit(reducedMotion) },
                        modifier = Modifier.widthIn(max = 760.dp).fillMaxSize()
                    ) {
                        composable(NexusRoutes.HOME) {
                            HomeDashboardScreen(
                                state = state,
                                onConnectHost = onConnectHost,
                                onDisconnect = onDisconnect,
                                onOpenDevices = { navController.navigate(NexusRoutes.DEVICES) },
                                onOpenNearby = { navController.navigate(NexusRoutes.NEARBY) },
                                onOpenPairing = { navController.navigate(NexusRoutes.PAIRING) },
                                onOpenFiles = { navigateTopLevel(NexusRoutes.FILES) },
                                onOpenTools = { navigateTopLevel(NexusRoutes.TOOLS) },
                                onOpenNotificationSettings = { navController.navigate(NexusRoutes.SETTINGS_PERMISSIONS) },
                                onOpenAudioMedia = { navController.navigate(NexusRoutes.audioMedia(null)) },
                                onOpenSystemPower = { action -> navController.navigate(NexusRoutes.systemPower(action)) },
                                onAddSelectedFiles = onAddSelectedFiles,
                                onEnqueueFolder = onEnqueueFolder,
                                onSendClipboard = onSendClipboard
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
                                onEnsurePcStorageLoaded = onEnsurePcStorageLoaded,
                                onNavigatePcStorageTo = onNavigatePcStorageTo,
                                onNavigatePcStorageBack = onNavigatePcStorageBack,
                                onNavigatePcStorageForward = onNavigatePcStorageForward,
                                onNavigatePcStorageUp = onNavigatePcStorageUp,
                                onRefreshPcStorage = onRefreshPcStorage,
                                onDownloadPcStoragePaths = onDownloadPcStoragePaths
                            )
                        }
                        composable(NexusRoutes.CLIPBOARD) {
                            ClipboardScreen(
                                state = state,
                                onSendClipboard = onSendClipboard,
                                onCopyReceivedClipboard = onCopyReceivedClipboard,
                                onSaveClipboardImageToGallery = onSaveClipboardImageToGallery,
                                onClipboardPausedChanged = onClipboardPausedChanged,
                                onCopyClipboardHistoryEntry = onCopyClipboardHistoryEntry,
                                onDeleteClipboardHistoryEntry = onDeleteClipboardHistoryEntry,
                                onClearClipboardHistory = onClearClipboardHistory,
                                onOpenSettings = { navController.navigate(NexusRoutes.SETTINGS_FILES_SYNC) }
                            )
                        }
                        composable(NexusRoutes.TOOLS) {
                            ToolsScreen(
                                state = state,
                                onOpenWebcam = { navController.navigate(NexusRoutes.WEBCAM) },
                                onOpenPcRemote = { mode -> navController.navigate(NexusRoutes.pcRemote(mode)) },
                                onOpenAudioMedia = { mode -> navController.navigate(NexusRoutes.audioMedia(mode)) },
                                onOpenSystemPower = { action -> navController.navigate(NexusRoutes.systemPower(action)) },
                                onOpenScreenMirror = { navController.navigate(NexusRoutes.SCREEN_MIRROR) },
                                onOpenPcDisplay = { navController.navigate(NexusRoutes.PC_DISPLAY) },
                                onOpenProductivity = { tab -> navController.navigate(NexusRoutes.productivity(tab)) },
                                onStopFindPhoneAlert = onStopFindPhoneAlert
                            )
                        }
                        composable(
                            route = NexusRoutes.AUDIO_MEDIA_WITH_MODE,
                            arguments = listOf(
                                navArgument("mode") {
                                    type = NavType.StringType
                                    defaultValue = ""
                                }
                            )
                        ) { backStackEntry ->
                            val initialMode = backStackEntry.arguments?.getString("mode")?.takeIf { it.isNotBlank() }
                            com.nexus.android.ui.screens.AudioMediaScreen(
                                isConnected = state.connectionState == com.nexus.android.protocol.ConnectionState.PairedReady,
                                audioState = state.audioBridgeState,
                                pcRemoteState = state.pcRemoteState,
                                pcRemoteController = pcRemoteController,
                                initialMode = initialMode,
                                onNavigateBack = { navController.popBackStack() }
                            )
                        }
                        composable(
                            route = NexusRoutes.SYSTEM_POWER_WITH_ACTION,
                            arguments = listOf(
                                navArgument("action") {
                                    type = NavType.StringType
                                    defaultValue = ""
                                }
                            )
                        ) { backStackEntry ->
                            val ctrl = pcRemoteController
                            if (ctrl != null) {
                                val initialAction = backStackEntry.arguments?.getString("action")?.takeIf { it.isNotBlank() }
                                com.nexus.android.ui.screens.SystemPowerScreen(
                                    state = state.pcRemoteState,
                                    controller = ctrl,
                                    initialConfirmAction = initialAction,
                                    onNavigateBack = { navController.popBackStack() }
                                )
                            }
                        }
                        composable(
                            route = NexusRoutes.PC_REMOTE_WITH_MODE,
                            arguments = listOf(
                                navArgument("mode") {
                                    type = NavType.StringType
                                    defaultValue = PcRemoteMode.ALL.routeArg
                                }
                            )
                        ) { backStackEntry ->
                            val ctrl = pcRemoteController
                            if (ctrl != null) {
                                val mode = PcRemoteMode.fromRouteArg(backStackEntry.arguments?.getString("mode"))
                                PcRemoteScreen(
                                    state = state.pcRemoteState,
                                    controller = ctrl,
                                    mode = mode,
                                    onNavigateBack = { navController.popBackStack() }
                                )
                            }
                        }
                        composable(NexusRoutes.SCREEN_MIRROR) {
                            ScreenMirrorScreen(
                                state = state.screenMirrorState,
                                isConnectedToPc = state.connectionState == com.nexus.android.protocol.ConnectionState.PairedReady,
                                onNavigateBack = { navController.popBackStack() }
                            )
                        }
                        composable(
                            route = NexusRoutes.PRODUCTIVITY_WITH_TAB,
                            arguments = listOf(
                                navArgument("tab") {
                                    type = NavType.StringType
                                    defaultValue = "continuity"
                                }
                            )
                        ) { backStackEntry ->
                            val initialTab = com.nexus.android.ui.screens.ProductivityTab.fromRouteArg(
                                backStackEntry.arguments?.getString("tab")
                            )
                            com.nexus.android.ui.screens.ProductivityScreen(
                                state = state,
                                initialTab = initialTab,
                                onSendClipboard = onSendClipboard,
                                onSendPing = onSendPing,
                                onOpenFiles = { navController.navigate(NexusRoutes.FILES) },
                                onOpenScreenMirror = { navController.navigate(NexusRoutes.SCREEN_MIRROR) },
                                onOpenPcDisplay = { navController.navigate(NexusRoutes.PC_DISPLAY) },
                                onOpenWebcam = { navController.navigate(NexusRoutes.WEBCAM) },
                                onNavigateBack = { navController.popBackStack() }
                            )
                        }
                        composable(NexusRoutes.PC_DISPLAY) {
                            val ctrl = pcDisplayController
                            if (ctrl != null) {
                                PcDisplayViewerScreen(
                                    state = state.pcDisplayState,
                                    controller = ctrl,
                                    onNavigateBack = { navController.popBackStack() }
                                )
                            }
                        }
                        composable(NexusRoutes.WEBCAM) {
                            WebcamScreen(
                                onBack = { navController.popBackStack() },
                                onEnterPip = onEnterWebcamPip,
                                isInPip = isInPip
                            )
                        }
                        composable(NexusRoutes.SETTINGS) {
                            SettingsScreen(
                                state = state,
                                onOpenCategory = { category ->
                                    val route = when (category) {
                                        SettingsCategory.APPEARANCE -> NexusRoutes.SETTINGS_APPEARANCE
                                        SettingsCategory.GENERAL -> NexusRoutes.SETTINGS_GENERAL
                                        SettingsCategory.MY_DEVICES -> NexusRoutes.DEVICES
                                        SettingsCategory.PERMISSIONS_NOTIFICATIONS -> NexusRoutes.SETTINGS_PERMISSIONS
                                        SettingsCategory.FILES_SYNC -> NexusRoutes.SETTINGS_FILES_SYNC
                                        SettingsCategory.STORAGE_PRIVACY -> NexusRoutes.SETTINGS_STORAGE_PRIVACY
                                        SettingsCategory.ABOUT -> NexusRoutes.SETTINGS_ABOUT
                                    }
                                    navController.navigate(route)
                                }
                            )
                        }
                        composable(NexusRoutes.SETTINGS_APPEARANCE) {
                            AppearanceSettingsScreen(
                                state = state,
                                onThemeModeChanged = onThemeModeChanged,
                                onDoodlePatternChanged = onDoodlePatternChanged,
                                onDoodleInteractiveChanged = onDoodleInteractiveChanged,
                                onReducedMotionChanged = onReducedMotionChanged
                            )
                        }
                        composable(NexusRoutes.SETTINGS_GENERAL) {
                            GeneralSettingsScreen(
                                state = state,
                                onAutoConnectChanged = onAutoConnectChanged,
                                onBackgroundConnectivityChanged = onBackgroundConnectivityChanged,
                                onOpenNearby = { navController.navigate(NexusRoutes.NEARBY) }
                            )
                        }
                        composable(NexusRoutes.SETTINGS_PERMISSIONS) {
                            PermissionsNotificationsSettingsScreen(
                                state = state,
                                onBackgroundConnectivityChanged = onBackgroundConnectivityChanged,
                                onNotificationMirrorForActiveHostChanged = onNotificationMirrorForActiveHostChanged,
                                onNotificationMirrorPausedChanged = onNotificationMirrorPausedChanged,
                                onNotificationHideContentChanged = onNotificationHideContentChanged,
                                onNotificationAllowedPackagesChanged = onNotificationAllowedPackagesChanged,
                                onNotificationBlockedPackagesChanged = onNotificationBlockedPackagesChanged,
                                onNotificationAllowlistModeChanged = onNotificationAllowlistModeChanged,
                                onDismissPendingNotificationEnableRequest = onDismissPendingNotificationEnableRequest,
                                onRefreshNotificationMirrorPermission = onRefreshNotificationMirrorPermission,
                                onListInstalledMirrorableApps = onListInstalledMirrorableApps,
                                onMediaControlsForActiveHostChanged = onMediaControlsForActiveHostChanged,
                                onMediaSharingPausedChanged = onMediaSharingPausedChanged,
                                onMediaHideMetadataChanged = onMediaHideMetadataChanged,
                                onDeviceControlsForActiveHostChanged = onDeviceControlsForActiveHostChanged,
                                onRefreshDeviceControlsPermission = onRefreshDeviceControlsPermission,
                                onCallsEnabledForActiveHostChanged = onCallsForActiveHostChanged,
                                onRefreshCallsPermission = onRefreshCallsPermission
                            )
                        }
                        composable(NexusRoutes.SETTINGS_FILES_SYNC) {
                            FilesSyncSettingsScreen(
                                state = state,
                                onAutoAcceptForActiveHostChanged = onAutoAcceptForActiveHostChanged,
                                onClipboardSyncForActiveHostChanged = onClipboardSyncForActiveHostChanged,
                                onClipboardAutoSendChanged = onClipboardAutoSendChanged,
                                onClipboardAutoReceiveChanged = onClipboardAutoReceiveChanged,
                                onRefreshPhoneStorageAccess = onRefreshPhoneStorageAccess
                            )
                        }
                        composable(NexusRoutes.SETTINGS_STORAGE_PRIVACY) {
                            StoragePrivacySettingsScreen(
                                state = state,
                                onClipboardHistoryEnabledChanged = onClipboardHistoryEnabledChanged,
                                onClearClipboardHistory = onClearClipboardHistory,
                                onClearTransferHistory = onClearTransferHistory,
                                onNotificationHideContentChanged = onNotificationHideContentChanged,
                                onDeviceTelemetryForActiveHostChanged = onDeviceTelemetryForActiveHostChanged,
                                onMediaControlsForActiveHostChanged = onMediaControlsForActiveHostChanged,
                                onMediaHideMetadataChanged = onMediaHideMetadataChanged
                            )
                        }
                        composable(NexusRoutes.SETTINGS_ABOUT) {
                            AboutNexusSettingsScreen(
                                onOpenTroubleshoot = { navController.navigate(NexusRoutes.DIAGNOSTICS) }
                            )
                        }
                        composable(NexusRoutes.DEVICES) {
                            MyDevicesScreen(
                                state = state,
                                onConnect = { id -> onConnectHost(id) },
                                onDisconnect = onDisconnect,
                                onTogglePreferred = { host -> onTogglePreferred(host.hostDeviceId, !host.isPreferred) },
                                onOpenDetails = { hostId -> navController.navigate(NexusRoutes.deviceDetails(hostId)) },
                                onForgetHost = onForgetHost,
                                onOpenPairing = { navController.navigate(NexusRoutes.PAIRING) }
                            )
                        }
                        composable(NexusRoutes.NEARBY) {
                            DisposableEffect(Unit) {
                                onSetExplicitDiscovery(true)
                                onDispose { onSetExplicitDiscovery(false) }
                            }
                            NearbyDiscoveryScreen(
                                state = state,
                                onRefresh = onRefreshDiscovery,
                                onConnectPaired = { id ->
                                    onConnectHost(id)
                                    navController.popBackStack()
                                },
                                onOpenPairing = { navController.navigate(NexusRoutes.PAIRING) }
                            )
                        }
                        composable(NexusRoutes.PAIRING) {
                            PairingScreen(
                                state = state,
                                onSubmitRawPayload = onSubmitRawPayload,
                                onClearFeedback = onClearPairingFeedback,
                                onDone = {
                                    navController.navigate(NexusRoutes.HOME) {
                                        popUpTo(navController.graph.findStartDestination().id) { inclusive = false }
                                        launchSingleTop = true
                                    }
                                }
                            )
                        }
                        composable(NexusRoutes.DIAGNOSTICS) {
                            DiagnosticsScreen(
                                state = state,
                                onSendPing = onSendPing,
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
                            val hostId = Uri.decode(entry.arguments?.getString("hostId") ?: "")
                            DeviceDetailsScreen(
                                hostDeviceId = hostId,
                                state = state,
                                onConnect = onConnectHost,
                                onDisconnect = onDisconnect,
                                onTogglePreferred = onTogglePreferred,
                                onDeviceTelemetryChanged = onDeviceTelemetryForHostChanged,
                                onMediaControlsChanged = onMediaControlsForHostChanged,
                                onDeviceControlsChanged = onDeviceControlsForHostChanged,
                                onFindPhoneChanged = onFindPhoneForHostChanged,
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

@Composable
private fun NexusBottomNavigationBar(
    currentRoute: String?,
    onSelect: (String) -> Unit
) {
    val semantic = LocalNexusSemanticColors.current
    val reducedMotion = isReducedMotionActive()
    val haptics = LocalHapticFeedback.current
    val selectedIndex = topLevelDestinations.indexOfFirst { it.route == currentRoute }.coerceAtLeast(0)

    Box(
        modifier = Modifier
            .fillMaxWidth()
            .navigationBarsPadding()
            .padding(horizontal = 12.dp, vertical = 8.dp)
    ) {
        Surface(
            modifier = Modifier.fillMaxWidth(),
            shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
            color = semantic.railBackground,
            border = BorderStroke(1.dp, semantic.borderStrong),
            tonalElevation = 0.dp,
            shadowElevation = 4.dp
        ) {
            BoxWithConstraints(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 6.dp, vertical = 6.dp)
            ) {
                val itemWidth = maxWidth / topLevelDestinations.size
                val indicatorOffset by animateDpAsState(
                    targetValue = itemWidth * selectedIndex,
                    animationSpec = if (reducedMotion) {
                        androidx.compose.animation.core.snap()
                    } else {
                        androidx.compose.animation.core.spring(
                            dampingRatio = androidx.compose.animation.core.Spring.DampingRatioNoBouncy,
                            stiffness = androidx.compose.animation.core.Spring.StiffnessMediumLow
                        )
                    },
                    label = "BottomNavIndicator"
                )

                // Sliding Citron indicator pill
                Box(
                    modifier = Modifier
                        .offset(x = indicatorOffset)
                        .width(itemWidth)
                        .height(52.dp)
                        .clip(RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius))
                        .background(semantic.selectedBackground)
                )

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceEvenly,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    topLevelDestinations.forEach { dest ->
                        val selected = currentRoute == dest.route
                        val interactionSource = remember { MutableInteractionSource() }
                        val contentColor by animateColorAsState(
                            targetValue = if (selected) semantic.accent else semantic.textSecondary,
                            animationSpec = NexusMotion.colorSpec(reducedMotion),
                            label = "BottomNavItemColor"
                        )

                        Column(
                            modifier = Modifier
                                .weight(1f)
                                .heightIn(min = 52.dp)
                                .nexusPressScale(interactionSource, enabled = true, pressedScale = 0.96f)
                                .clickable(
                                    interactionSource = interactionSource,
                                    indication = null,
                                    role = Role.Tab,
                                    onClick = {
                                        if (!selected) {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            onSelect(dest.route)
                                        }
                                    }
                                )
                                .padding(vertical = 6.dp, horizontal = 2.dp),
                            horizontalAlignment = Alignment.CenterHorizontally,
                            verticalArrangement = Arrangement.spacedBy(3.dp, Alignment.CenterVertically)
                        ) {
                            Icon(
                                imageVector = dest.icon,
                                contentDescription = null,
                                tint = contentColor,
                                modifier = Modifier.size(NexusTokens.NavIconSize)
                            )
                            Text(
                                text = dest.label,
                                style = MaterialTheme.typography.labelSmall,
                                color = contentColor,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    }
                }
            }
        }
    }
}
