package com.nexus.android

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.getValue
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.nexus.android.ui.navigation.NexusAppShell
import com.nexus.android.ui.state.NexusMainViewModel
import com.nexus.android.ui.theme.NexusTheme

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()

        val container = (application as NexusApplication).container

        setContent {
            val viewModel: NexusMainViewModel = viewModel(
                factory = NexusMainViewModel.Factory(container)
            )
            val uiState by viewModel.uiState.collectAsStateWithLifecycle()

            NexusTheme(themeMode = uiState.themeMode) {
                NexusAppShell(
                    state = uiState,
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
                    onSubmitRawPayload = viewModel::startPairingFromRawPayload,
                    onClearPairingFeedback = viewModel::clearPairingFeedback,
                    onRefreshDiscovery = viewModel::refreshDiscovery,
                    onSendPing = { viewModel.sendPing() },
                    onSendDiagnosticMessage = viewModel::sendDiagnosticMessage,
                    onClearLogs = viewModel::clearDiagnosticLogs,
                    onBuildDiagnosticsExport = viewModel::buildSanitizedDiagnosticsExport,
                    onRequestCompanionAssociation = viewModel::requestCompanionAssociation,
                    onCompanionAssociationCompleted = viewModel::onCompanionAssociationCompleted,
                    onRemoveCompanionAssociation = viewModel::removeCompanionAssociation,
                    onSetExplicitDiscovery = container::setExplicitDiscoveryRequested,
                    onOfferFile = viewModel::offerFile,
                    onAddSelectedFiles = viewModel::addSelectedFiles,
                    onRemoveSelectedFile = viewModel::removeSelectedFile,
                    onClearSelectedFiles = viewModel::clearSelectedFiles,
                    onSendSelectedFilesBatch = viewModel::sendSelectedFilesBatch,
                    onAcceptFileTransfer = viewModel::acceptFileTransfer,
                    onRejectFileTransfer = viewModel::rejectFileTransfer,
                    onCancelFileTransfer = viewModel::cancelFileTransfer,
                    onRemoveQueuedTransfer = viewModel::removeQueuedTransfer,
                    onRetryTransfer = viewModel::retryTransfer,
                    onCancelAllTransfers = viewModel::cancelAllTransfers,
                    onAcceptIncomingBatch = viewModel::acceptIncomingBatch,
                    onRejectIncomingBatch = viewModel::rejectIncomingBatch,
                    onClearTransferHistory = viewModel::clearTransferHistory,
                    onAutoAcceptForActiveHostChanged = viewModel::setAutoAcceptForActiveHost
                )
            }
        }
    }
}
