package com.nexus.android

import android.graphics.Color
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.nexus.android.storage.ThemeMode
import com.nexus.android.ui.components.SignatureStartupOverlay
import com.nexus.android.ui.navigation.NexusAppShell
import com.nexus.android.ui.state.NexusMainViewModel
import com.nexus.android.ui.theme.NexusTheme

class MainActivity : ComponentActivity() {
    private val openFiles = kotlinx.coroutines.flow.MutableStateFlow(false)
    private val openWebcam = kotlinx.coroutines.flow.MutableStateFlow(false)
    private val isInPipMode = kotlinx.coroutines.flow.MutableStateFlow(false)
    private val systemSplashExited = kotlinx.coroutines.flow.MutableStateFlow(Build.VERSION.SDK_INT < Build.VERSION_CODES.S)

    companion object {
        @Volatile
        private var coldStartupAnimationCompleted = false
    }

    override fun onStart() {
        super.onStart()
        val container = (application as? NexusApplication)?.container ?: return
        container.setForeground(true)
        container.setWindowFocus(hasWindowFocus())
        container.refreshNotificationMirrorPermission()
        container.refreshMediaControlsPermission()
        container.refreshDeviceControlsPermission()
        container.refreshCallsPermission()
    }

    override fun onResume() {
        super.onResume()
        val container = (application as? NexusApplication)?.container ?: return
        container.setForeground(true)
        container.setWindowFocus(hasWindowFocus())
        container.refreshNotificationMirrorPermission()
        container.refreshMediaControlsPermission()
        container.refreshDeviceControlsPermission()
        container.refreshCallsPermission()
        container.refreshPhoneStorageAccess()
        updateAutoPipParams()
    }

    override fun onStop() {
        super.onStop()
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.N && isInPictureInPictureMode) {
            // Stop webcam only when user actually dismissed PiP (not when screen turned off while
            // locked-screen streaming is explicitly enabled).
            val pm = getSystemService(android.os.PowerManager::class.java)
            val screenOn = pm?.isInteractive ?: true
            if (screenOn) {
                com.nexus.android.webcam.WebcamSessionController.getInstance(applicationContext)
                    .stopFromSystem("Picture-in-Picture closed.")
            }
        }
        (application as? NexusApplication)?.container?.setForeground(false)
    }

    @Volatile
    private var isOnWebcamScreen: Boolean = false
    @Volatile
    private var previewSourceRect: android.graphics.Rect? = null

    fun setOnWebcamScreen(active: Boolean) {
        isOnWebcamScreen = active
        if (!active) previewSourceRect = null
        updateAutoPipParams()
    }

    fun updatePreviewSourceRect(rect: android.graphics.Rect?) {
        if (previewSourceRect == rect) return
        previewSourceRect = rect
        updateAutoPipParams()
    }

    fun updateAutoPipParams() {
        if (android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.O) return
        if (!packageManager.hasSystemFeature(android.content.pm.PackageManager.FEATURE_PICTURE_IN_PICTURE)) return

        val controller = com.nexus.android.webcam.WebcamSessionController.getInstance(applicationContext)
        val snap = controller.uiState.value
        val eligible = isOnWebcamScreen && controller.isSessionActive() && !snap.isPaused

        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.S) {
            val builder = android.app.PictureInPictureParams.Builder()
                .setAspectRatio(android.util.Rational(16, 9))
                .setAutoEnterEnabled(eligible)
                .setSeamlessResizeEnabled(true)
            previewSourceRect?.let { rect ->
                if (rect.width() > 0 && rect.height() > 0) {
                    builder.setSourceRectHint(rect)
                }
            }
            if (eligible) {
                builder.setActions(buildPipActions(snap.isPaused))
            }
            runCatching { setPictureInPictureParams(builder.build()) }
        }
    }

    private fun buildPipActions(isPaused: Boolean): List<android.app.RemoteAction> {
        val pauseIntent = android.app.PendingIntent.getService(
            this,
            20,
            android.content.Intent(this, com.nexus.android.webcam.WebcamForegroundService::class.java).apply {
                action = com.nexus.android.webcam.WebcamForegroundService.ACTION_PAUSE_TOGGLE
            },
            android.app.PendingIntent.FLAG_IMMUTABLE or android.app.PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = android.app.PendingIntent.getService(
            this,
            21,
            android.content.Intent(this, com.nexus.android.webcam.WebcamForegroundService::class.java).apply {
                action = com.nexus.android.webcam.WebcamForegroundService.ACTION_STOP
            },
            android.app.PendingIntent.FLAG_IMMUTABLE or android.app.PendingIntent.FLAG_UPDATE_CURRENT
        )
        val pauseIcon = android.graphics.drawable.Icon.createWithResource(
            this,
            if (isPaused) android.R.drawable.ic_media_play else android.R.drawable.ic_media_pause
        )
        val stopIcon = android.graphics.drawable.Icon.createWithResource(
            this,
            android.R.drawable.ic_menu_close_clear_cancel
        )
        val pauseLabel = if (isPaused) "Resume" else "Pause"
        return listOf(
            android.app.RemoteAction(pauseIcon, pauseLabel, pauseLabel, pauseIntent),
            android.app.RemoteAction(stopIcon, "Stop", "Stop webcam", stopIntent)
        )
    }

    override fun onPictureInPictureRequested(): Boolean {
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.O) {
            val controller = com.nexus.android.webcam.WebcamSessionController.getInstance(applicationContext)
            if (isOnWebcamScreen && controller.isSessionActive() && !controller.uiState.value.isPaused && !isInPictureInPictureMode) {
                enterWebcamPip()
                return true
            }
        }
        return super.onPictureInPictureRequested()
    }

    override fun onUserLeaveHint() {
        super.onUserLeaveHint()
        // Enter PiP on Home button, swipe-up Home, OR horizontal gesture-pill app switch
        // across ALL Android 8+ versions (some OEM launchers including Motorola skip
        // autoEnterEnabled during horizontal quick-switch unless triggered here).
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.O) {
            val controller = com.nexus.android.webcam.WebcamSessionController.getInstance(applicationContext)
            if (isOnWebcamScreen && controller.isSessionActive() && !controller.uiState.value.isPaused && !isInPictureInPictureMode) {
                enterWebcamPip()
            }
        }
    }

    override fun onPictureInPictureModeChanged(
        isInPictureInPictureMode: Boolean,
        newConfig: android.content.res.Configuration
    ) {
        super.onPictureInPictureModeChanged(isInPictureInPictureMode, newConfig)
        isInPipMode.value = isInPictureInPictureMode
    }

    fun enterWebcamPip() {
        if (android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.O) return
        val controller = com.nexus.android.webcam.WebcamSessionController.getInstance(applicationContext)
        if (!controller.isSessionActive()) return
        if (!packageManager.hasSystemFeature(android.content.pm.PackageManager.FEATURE_PICTURE_IN_PICTURE)) return

        val snap = controller.uiState.value
        val builder = android.app.PictureInPictureParams.Builder()
            .setAspectRatio(android.util.Rational(16, 9))
            .setActions(buildPipActions(snap.isPaused))
        previewSourceRect?.let { rect ->
            if (rect.width() > 0 && rect.height() > 0) {
                builder.setSourceRectHint(rect)
            }
        }
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.S) {
            builder.setAutoEnterEnabled(true)
            builder.setSeamlessResizeEnabled(true)
        }
        runCatching { enterPictureInPictureMode(builder.build()) }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        (application as? NexusApplication)?.container?.setWindowFocus(hasFocus)
    }

    override fun onNewIntent(intent: android.content.Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        openFiles.value = intent.getBooleanExtra("openFiles", false)
        if (intent.getBooleanExtra("openWebcamApproval", false)) {
            openWebcam.value = true
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            // Hand off seamlessly from the system splash to the custom startup overlay.
            splashScreen.setOnExitAnimationListener { splashView ->
                splashView.remove()
                systemSplashExited.value = true
            }
            // Snappy fallback when the system suppresses the exit animation callback.
            window.decorView.postOnAnimation {
                window.decorView.postDelayed({
                    systemSplashExited.value = true
                }, 160L)
            }
        }
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(Color.TRANSPARENT)
        )
        if (savedInstanceState == null) {
            openFiles.value = intent.getBooleanExtra("openFiles", false)
            openWebcam.value = intent.getBooleanExtra("openWebcamApproval", false)
        }

        val container = (application as NexusApplication).container

        setContent {
            val viewModel: NexusMainViewModel = viewModel(
                factory = NexusMainViewModel.Factory(container)
            )
            val uiState by viewModel.uiState.collectAsStateWithLifecycle()
            val darkTheme = when (uiState.themeMode) {
                ThemeMode.DARK -> true
                ThemeMode.LIGHT -> false
                ThemeMode.SYSTEM -> isSystemInDarkTheme()
            }

            DisposableEffect(darkTheme) {
                enableEdgeToEdge(
                    statusBarStyle = if (darkTheme) {
                        SystemBarStyle.dark(Color.TRANSPARENT)
                    } else {
                        SystemBarStyle.light(Color.TRANSPARENT, Color.TRANSPARENT)
                    },
                    navigationBarStyle = if (darkTheme) {
                        SystemBarStyle.dark(Color.TRANSPARENT)
                    } else {
                        SystemBarStyle.light(Color.TRANSPARENT, Color.TRANSPARENT)
                    }
                )
                onDispose {}
            }

            NexusTheme(
                themeMode = uiState.themeMode,
                reducedMotion = uiState.reducedMotionEnabled
            ) {
                val inPip by isInPipMode.collectAsStateWithLifecycle()
                val openFilesRequested by openFiles.collectAsStateWithLifecycle()
                val openWebcamRequested by openWebcam.collectAsStateWithLifecycle()
                val splashExited by systemSplashExited.collectAsStateWithLifecycle()
                var showStartupIntro by rememberSaveable {
                    mutableStateOf(
                        !coldStartupAnimationCompleted &&
                            !openFilesRequested &&
                            !openWebcamRequested
                    )
                }
                // Defer mounting the heavy Home shell until the intro reaches its final hold
                // (or immediately for share/webcam/PiP launches). Once mounted, it stays permanently
                // mounted so the single Webcam TextureView Surface is never destroyed on PiP enter/exit.
                var shellMounted by rememberSaveable {
                    mutableStateOf(!showStartupIntro || inPip || openFilesRequested || openWebcamRequested)
                }
                if ((inPip || openFilesRequested || openWebcamRequested) && !shellMounted) {
                    shellMounted = true
                }
                Box(modifier = Modifier.fillMaxSize()) {
                    if (shellMounted) {
                        // Keep NexusAppShell + WebcamScreen permanently mounted so the single TextureView
                        // preview Surface is NEVER destroyed or recreated on PiP enter/exit (zero flash, zero stutter).
                        NexusAppShell(
                        state = uiState,
                        openFilesRequested = openFilesRequested,
                        onFilesOpened = { openFiles.value = false },
                        openWebcamRequested = openWebcamRequested,
                        onWebcamOpened = { openWebcam.value = false },
                        onEnterWebcamPip = { enterWebcamPip() },
                        isInPip = inPip,
                    onConnectHost = viewModel::connectToHost,
                    onDisconnect = viewModel::disconnect,
                    onTogglePreferred = { hostId, makePreferred ->
                        viewModel.setPreferredHost(if (makePreferred) hostId else null)
                    },
                    onForgetHost = viewModel::forgetHost,
                    onAutoConnectChanged = viewModel::setAutoConnectEnabled,
                    onBackgroundConnectivityChanged = viewModel::setBackgroundConnectivityEnabled,
                    onStartOnBootChanged = viewModel::setStartOnBootEnabled,
                    onCompanionPresenceChanged = viewModel::setCompanionPresenceEnabled,
                    onThemeModeChanged = viewModel::setThemeMode,
                    onDoodlePatternChanged = viewModel::setDoodlePatternEnabled,
                    onDoodleInteractiveChanged = viewModel::setDoodleInteractiveEnabled,
                    onReducedMotionChanged = viewModel::setReducedMotionEnabled,
                    onDismissOnboarding = viewModel::dismissOnboarding,
                    onSubmitRawPayload = viewModel::startPairingFromRawPayload,
                    onClearPairingFeedback = viewModel::clearPairingFeedback,
                    onRefreshDiscovery = viewModel::refreshDiscovery,
                    onSendPing = { viewModel.sendPing() },
                    onClearLogs = viewModel::clearDiagnosticLogs,
                    onBuildDiagnosticsExport = viewModel::buildSanitizedDiagnosticsExport,
                    onRequestCompanionAssociation = viewModel::requestCompanionAssociation,
                    onCompanionAssociationCompleted = viewModel::onCompanionAssociationCompleted,
                    onRemoveCompanionAssociation = viewModel::removeCompanionAssociation,
                    onSetExplicitDiscovery = container::setExplicitDiscoveryRequested,
                    onAddSelectedFiles = viewModel::addSelectedFiles,
                    onRemoveSelectedFile = viewModel::removeSelectedFile,
                    onClearSelectedFiles = viewModel::clearSelectedFiles,
                    onSendSelectedFilesBatch = viewModel::sendSelectedFilesBatch,
                    onAcceptFileTransfer = viewModel::acceptFileTransfer,
                    onRejectFileTransfer = viewModel::rejectFileTransfer,
                    onCancelFileTransfer = viewModel::cancelFileTransfer,
                    onRemoveQueuedTransfer = viewModel::removeQueuedTransfer,
                    onRetryTransfer = viewModel::retryTransfer,
                    onPauseTransfer = viewModel::pauseTransfer,
                    onResumeTransfer = viewModel::resumeTransfer,
                    onEnqueueFolder = viewModel::enqueueFolderTreeUri,
                    onCancelAllTransfers = viewModel::cancelAllTransfers,
                    onAcceptIncomingBatch = viewModel::acceptIncomingBatch,
                    onRejectIncomingBatch = viewModel::rejectIncomingBatch,
                    onClearTransferHistory = viewModel::clearTransferHistory,
                    onRefreshPhoneStorageAccess = viewModel::refreshPhoneStorageAccess,
                    onEnsurePcStorageLoaded = viewModel::ensurePcStorageLoaded,
                    onNavigatePcStorageTo = viewModel::navigatePcStorageTo,
                    onNavigatePcStorageBack = viewModel::navigatePcStorageBack,
                    onNavigatePcStorageForward = viewModel::navigatePcStorageForward,
                    onNavigatePcStorageUp = viewModel::navigatePcStorageUp,
                    onRefreshPcStorage = viewModel::refreshPcStorage,
                    onDownloadPcStoragePaths = viewModel::downloadPcStoragePaths,
                    onAutoAcceptForActiveHostChanged = viewModel::setAutoAcceptForActiveHost,
                    onClipboardSyncForActiveHostChanged = viewModel::setClipboardSyncForActiveHost,
                    onClipboardAutoSendChanged = viewModel::setClipboardAutoSendForActiveHost,
                    onClipboardAutoReceiveChanged = viewModel::setClipboardAutoReceiveForActiveHost,
                    onSendClipboard = viewModel::sendCurrentClipboard,
                    onCopyReceivedClipboard = viewModel::copyPendingReceivedClipboard,
                    onSaveClipboardImageToGallery = viewModel::saveActiveClipboardImageToGallery,
                    onClipboardPausedChanged = viewModel::setClipboardPaused,
                    onClipboardHistoryEnabledChanged = viewModel::setClipboardHistoryEnabled,
                    onCopyClipboardHistoryEntry = viewModel::copyClipboardHistoryEntry,
                    onDeleteClipboardHistoryEntry = viewModel::deleteClipboardHistoryEntry,
                    onClearClipboardHistory = viewModel::clearClipboardHistory,
                    onNotificationMirrorForActiveHostChanged = viewModel::setNotificationMirrorForActiveHost,
                    onNotificationMirrorPausedChanged = viewModel::setNotificationMirrorPaused,
                    onNotificationHideContentChanged = viewModel::setNotificationHideContent,
                    onNotificationAllowedPackagesChanged = viewModel::setNotificationAllowedPackagesForActiveHost,
                    onNotificationBlockedPackagesChanged = viewModel::setNotificationBlockedPackagesForActiveHost,
                    onNotificationAllowlistModeChanged = viewModel::setNotificationAllowlistModeForActiveHost,
                    onDismissPendingNotificationEnableRequest = viewModel::dismissPendingNotificationEnableRequest,
                    onRefreshNotificationMirrorPermission = viewModel::refreshNotificationMirrorPermission,
                    onListInstalledMirrorableApps = viewModel::listInstalledMirrorableApps,
                    onDeviceTelemetryForHostChanged = viewModel::setDeviceTelemetryForHost,
                    onDeviceTelemetryForActiveHostChanged = viewModel::setDeviceTelemetryForActiveHost,
                    onMediaControlsForHostChanged = viewModel::setMediaControlsForHost,
                    onMediaControlsForActiveHostChanged = viewModel::setMediaControlsForActiveHost,
                    onMediaSharingPausedChanged = viewModel::setMediaSharingPaused,
                    onMediaHideMetadataChanged = viewModel::setMediaHideMetadata,
                    onDeviceControlsForHostChanged = viewModel::setDeviceControlsForHost,
                    onDeviceControlsForActiveHostChanged = viewModel::setDeviceControlsForActiveHost,
                    onRefreshDeviceControlsPermission = viewModel::refreshDeviceControlsPermission,
                    onFindPhoneForHostChanged = viewModel::setFindPhoneForHost,
                    onStopFindPhoneAlert = viewModel::stopFindPhoneAlert,
                    onCallsForActiveHostChanged = viewModel::setCallsForActiveHost,
                    onRefreshCallsPermission = viewModel::refreshCallsPermission,
                        pcRemoteController = viewModel.pcRemoteController(),
                        pcDisplayController = viewModel.pcDisplayController()
                        )
                    }

                    if (showStartupIntro && !inPip) {
                        SignatureStartupOverlay(
                            splashExited = splashExited,
                            onPrepareHome = {
                                if (!shellMounted) {
                                    shellMounted = true
                                }
                            },
                            onFinished = {
                                coldStartupAnimationCompleted = true
                                shellMounted = true
                                showStartupIntro = false
                            }
                        )
                    }
                }
            }
        }
    }
}
