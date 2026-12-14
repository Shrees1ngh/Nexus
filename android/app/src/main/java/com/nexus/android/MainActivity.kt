package com.nexus.android

import android.graphics.Color
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.nexus.android.storage.ThemeMode
import com.nexus.android.ui.navigation.NexusAppShell
import com.nexus.android.ui.state.NexusMainViewModel
import com.nexus.android.ui.theme.NexusTheme

class MainActivity : ComponentActivity() {
    private val openFiles = kotlinx.coroutines.flow.MutableStateFlow(false)

    override fun onStart() {
        super.onStart()
        val container = (application as? NexusApplication)?.container ?: return
        container.setForeground(true)
        container.setWindowFocus(hasWindowFocus())
        container.refreshNotificationMirrorPermission()
        container.refreshMediaControlsPermission()
    }

    override fun onResume() {
        super.onResume()
        val container = (application as? NexusApplication)?.container ?: return
        container.setForeground(true)
        container.setWindowFocus(hasWindowFocus())
        container.refreshNotificationMirrorPermission()
        container.refreshMediaControlsPermission()
    }

    override fun onStop() {
        super.onStop()
        (application as? NexusApplication)?.container?.setForeground(false)
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        (application as? NexusApplication)?.container?.setWindowFocus(hasFocus)
    }

    override fun onNewIntent(intent: android.content.Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        openFiles.value = intent.getBooleanExtra("openFiles", false)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(Color.TRANSPARENT)
        )
        if (savedInstanceState == null) openFiles.value = intent.getBooleanExtra("openFiles", false)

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
                NexusAppShell(
                    state = uiState,
                    openFilesRequested = openFiles.collectAsStateWithLifecycle().value,
                    onFilesOpened = { openFiles.value = false },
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
                    onMediaHideMetadataChanged = viewModel::setMediaHideMetadata
                )
            }
        }
    }
}
