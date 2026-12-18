package com.nexus.android.ui.state

import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.viewModelScope
import com.nexus.android.di.CoordinatorStatus
import com.nexus.android.di.NexusRuntimeGateway
import com.nexus.android.deviceinfo.DeviceTelemetryUiState
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.media.MediaControlsUiState
import com.nexus.android.notifications.NotificationMirrorUiState
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.ThemeMode
import com.nexus.android.transfers.BatchProgressSnapshot
import com.nexus.android.transfers.FileTransferSnapshot
import com.nexus.android.transfers.TransferHistoryEntry
import com.nexus.android.transport.SessionSnapshot
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

class NexusMainViewModel(
    private val gateway: NexusRuntimeGateway,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO
) : ViewModel() {

    private val _pairedHosts = MutableStateFlow<List<PairedHostRecord>>(emptyList())
    private val _storageError = MutableStateFlow<String?>(null)
    private val _autoConnectEnabled = MutableStateFlow(gateway.isAutoConnectEnabled)
    private val _startOnBootEnabled = MutableStateFlow(gateway.isStartOnBootEnabled)
    private val _companionPresenceEnabled = MutableStateFlow(gateway.isCompanionPresenceEnabled)
    private val _preferredHostId = MutableStateFlow(gateway.preferredHostDeviceId)
    private val _manualDisconnectActive = MutableStateFlow(gateway.isManualDisconnectActive)
    private val _selectedHostId = MutableStateFlow<String?>(null)
    private val _themeMode = MutableStateFlow(gateway.themeMode)
    private val _doodlePatternEnabled = MutableStateFlow(gateway.isDoodlePatternEnabled)
    private val _doodleInteractiveEnabled = MutableStateFlow(gateway.isDoodleInteractiveEnabled)
    private val _reducedMotionEnabled = MutableStateFlow(gateway.isReducedMotionEnabled)
    private val _onboardingDismissed = MutableStateFlow(gateway.isOnboardingDismissed)
    private val _initialStateRestored = MutableStateFlow(false)
    private val _pairingFeedback = MutableStateFlow<String?>(null)
    private val _diagnosticMessages = MutableStateFlow<List<DiagnosticMessageItem>>(emptyList())
    private val _selectedFilesToSend = MutableStateFlow<List<SelectedAndroidFile>>(emptyList())
    private val _autoAcceptVersion = MutableStateFlow(0)

    private var lastConsumedIncoming: Pair<String, String>? = null

    init {
        refreshTrustedHosts()
        viewModelScope.launch {
            gateway.manualDisconnectFlow.collect { active ->
                _manualDisconnectActive.value = active
            }
        }
        viewModelScope.launch {
            gateway.incomingMessages.collect { incoming ->
                if (incoming != null && incoming !== lastConsumedIncoming) {
                    lastConsumedIncoming = incoming
                    val (sender, text) = incoming
                    _diagnosticMessages.update { list ->
                        (list + DiagnosticMessageItem(
                            id = UUID.randomUUID().toString(),
                            sender = sender,
                            text = text,
                            isIncoming = true,
                            deliveryLabel = "Received"
                        )).takeLast(100)
                    }
                }
            }
        }
        viewModelScope.launch {
            gateway.sessionSnapshot.collect { snap ->
                if (snap.state == ConnectionState.PairedReady || snap.state == ConnectionState.Revoked) {
                    refreshTrustedHosts()
                }
                if (snap.state == ConnectionState.PairedReady) {
                    _pairingFeedback.value = null
                    val activeId = snap.activeHostDeviceId
                    if (_preferredHostId.value == null && !gateway.userClearedPreferredHost && activeId != null) {
                        _preferredHostId.value = activeId
                        gateway.preferredHostDeviceId = activeId
                    }
                }
            }
        }
        viewModelScope.launch {
            gateway.coordinatorStatus.collect {
                _manualDisconnectActive.value = gateway.isManualDisconnectActive
            }
        }
    }

    private data class PrefsAndSelection(
        val autoConnect: Boolean,
        val preferredHostId: String?,
        val manualDisconnect: Boolean,
        val selectedHostId: String?,
        val themeMode: ThemeMode,
        val storageError: String?,
        val pairingFeedback: String?,
        val isInitialStateRestored: Boolean,
        val onboardingDismissed: Boolean
    )

    private val prefsFlow = combine<Any?, PrefsAndSelection>(
        _autoConnectEnabled,
        _preferredHostId,
        _manualDisconnectActive,
        _selectedHostId,
        _themeMode,
        _storageError,
        _pairingFeedback,
        _initialStateRestored,
        _onboardingDismissed
    ) { arr ->
        PrefsAndSelection(
            autoConnect = arr[0] as Boolean,
            preferredHostId = arr[1] as String?,
            manualDisconnect = arr[2] as Boolean,
            selectedHostId = arr[3] as String?,
            themeMode = arr[4] as ThemeMode,
            storageError = arr[5] as String?,
            pairingFeedback = arr[6] as String?,
            isInitialStateRestored = arr[7] as Boolean,
            onboardingDismissed = arr[8] as Boolean
        )
    }

    private data class TransferUiBundle(
        val transfers: List<FileTransferSnapshot>,
        val batchProgress: BatchProgressSnapshot,
        val history: List<TransferHistoryEntry>,
        val selectedFiles: List<SelectedAndroidFile>
    )

    private val transferBundleFlow = combine(
        gateway.fileTransfers,
        gateway.batchProgress,
        gateway.transferHistory,
        _selectedFilesToSend,
        _autoAcceptVersion,
        gateway.clipboardStatus
    ) { arr ->
        @Suppress("UNCHECKED_CAST")
        val transfers = arr[0] as List<FileTransferSnapshot>
        val batch = arr[1] as BatchProgressSnapshot
        @Suppress("UNCHECKED_CAST")
        val history = arr[2] as List<TransferHistoryEntry>
        @Suppress("UNCHECKED_CAST")
        val selected = arr[3] as List<SelectedAndroidFile>
        TransferUiBundle(transfers, batch, history, selected)
    }

    private data class UtilitiesUiBundle(
        val findPhone: com.nexus.android.findphone.FindPhoneUiState,
        val calls: com.nexus.android.calls.CallsUiState,
        val pcRemote: com.nexus.android.pcremote.PcRemoteUiState,
        val audioBridge: com.nexus.android.audio.AudioBridgeUiState,
        val screenMirror: com.nexus.android.screen.ScreenMirrorUiState,
        val pcDisplay: com.nexus.android.pcdisplay.PcDisplayUiState,
        val phoneStorage: com.nexus.android.phonestorage.PhoneStorageUiState,
        val pcStorage: com.nexus.android.pcstorage.PcStorageUiState
    )

    private data class UtilitiesCoreUiBundle(
        val findPhone: com.nexus.android.findphone.FindPhoneUiState,
        val pcRemote: com.nexus.android.pcremote.PcRemoteUiState,
        val audioBridge: com.nexus.android.audio.AudioBridgeUiState,
        val screenMirror: com.nexus.android.screen.ScreenMirrorUiState,
        val pcDisplay: com.nexus.android.pcdisplay.PcDisplayUiState,
        val phoneStorage: com.nexus.android.phonestorage.PhoneStorageUiState
    )

    private val utilitiesCoreBundleFlow = combine(
        gateway.findPhoneStatus,
        gateway.pcRemoteState,
        gateway.audioBridgeState,
        gateway.screenMirrorState,
        gateway.pcDisplayState,
        gateway.phoneStorageState
    ) { arr ->
        val findPhone = arr[0] as com.nexus.android.findphone.FindPhoneUiState
        val pcRemote = arr[1] as com.nexus.android.pcremote.PcRemoteUiState
        val audioBridge = arr[2] as com.nexus.android.audio.AudioBridgeUiState
        val screenMirror = arr[3] as com.nexus.android.screen.ScreenMirrorUiState
        val pcDisplay = arr[4] as com.nexus.android.pcdisplay.PcDisplayUiState
        val phoneStorage = arr[5] as com.nexus.android.phonestorage.PhoneStorageUiState
        UtilitiesCoreUiBundle(findPhone, pcRemote, audioBridge, screenMirror, pcDisplay, phoneStorage)
    }

    private val utilitiesBundleFlow = combine(
        utilitiesCoreBundleFlow,
        gateway.pcStorageState,
        gateway.callsStatus
    ) { core, pcs, cs ->
        UtilitiesUiBundle(
            findPhone = core.findPhone,
            calls = cs,
            pcRemote = core.pcRemote,
            audioBridge = core.audioBridge,
            screenMirror = core.screenMirror,
            pcDisplay = core.pcDisplay,
            phoneStorage = core.phoneStorage,
            pcStorage = pcs
        )
    }

    val uiState: StateFlow<NexusUiState> = combine(
        gateway.sessionSnapshot,
        gateway.discoveredHosts,
        gateway.isDiscovering,
        _pairedHosts,
        prefsFlow,
        gateway.diagnosticLogs,
        _diagnosticMessages,
        gateway.coordinatorStatus,
        transferBundleFlow,
        gateway.notificationMirrorStatus,
        gateway.deviceTelemetryStatus,
        gateway.mediaControlsStatus,
        gateway.deviceControlsStatus,
        utilitiesBundleFlow
    ) { arr ->
        val snap = arr[0] as SessionSnapshot
        @Suppress("UNCHECKED_CAST")
        val discovered = arr[1] as List<DiscoveredHost>
        val isDiscovering = arr[2] as Boolean
        @Suppress("UNCHECKED_CAST")
        val paired = arr[3] as List<PairedHostRecord>
        val prefs = arr[4] as PrefsAndSelection
        @Suppress("UNCHECKED_CAST")
        val logs = arr[5] as List<String>
        @Suppress("UNCHECKED_CAST")
        val messages = arr[6] as List<DiagnosticMessageItem>
        val coordStatus = arr[7] as CoordinatorStatus
        val transferBundle = arr[8] as TransferUiBundle
        val notificationState = arr[9] as NotificationMirrorUiState
        val telemetryState = arr[10] as DeviceTelemetryUiState
        val mediaState = arr[11] as MediaControlsUiState
        val controlsState = arr[12] as com.nexus.android.controls.DeviceControlsUiState
        val utilities = arr[13] as UtilitiesUiBundle

        buildUiState(
            snap,
            discovered,
            isDiscovering,
            paired,
            prefs,
            logs,
            messages,
            coordStatus,
            transferBundle,
            notificationState,
            telemetryState,
            mediaState,
            controlsState,
            utilities
        )
    }.stateIn(
        scope = viewModelScope,
        started = SharingStarted.WhileSubscribed(5_000),
        initialValue = NexusUiState(
            localDeviceId = gateway.localDeviceId,
            localDeviceName = gateway.localDeviceName,
            themeMode = gateway.themeMode,
            isInitialStateRestored = false,
            startupState = StartupState.INITIALIZING,
            isOnboardingDismissed = gateway.isOnboardingDismissed
        )
    )

    private fun buildUiState(
        snap: SessionSnapshot,
        discovered: List<DiscoveredHost>,
        isDiscovering: Boolean,
        paired: List<PairedHostRecord>,
        prefs: PrefsAndSelection,
        logs: List<String>,
        messages: List<DiagnosticMessageItem>,
        coordStatus: CoordinatorStatus,
        transferBundle: TransferUiBundle,
        notificationState: NotificationMirrorUiState,
        telemetryState: DeviceTelemetryUiState,
        mediaState: MediaControlsUiState,
        controlsState: com.nexus.android.controls.DeviceControlsUiState,
        utilities: UtilitiesUiBundle
    ): NexusUiState {
        val discoveredByHostId = discovered
            .filter { !it.hostDeviceId.isNullOrBlank() }
            .associateBy { it.hostDeviceId!! }

        val trustedItems = paired.map { host ->
            val isTarget = snap.activeHostDeviceId == host.hostDeviceId
            val statusCategory = when {
                host.revokedAtUtc != null -> HostStatusCategory.REVOKED
                isTarget && snap.state == ConnectionState.PairedReady -> HostStatusCategory.AUTHENTICATED_ACTIVE
                isTarget && snap.state == ConnectionState.Reconnecting -> HostStatusCategory.RECONNECTING
                isTarget && (snap.state == ConnectionState.Connecting ||
                    snap.state == ConnectionState.PinningVerified ||
                    snap.state == ConnectionState.Authenticating ||
                    snap.state == ConnectionState.Discovering) -> HostStatusCategory.CONNECTING
                else -> HostStatusCategory.TRUSTED_OFFLINE
            }
            TrustedHostUiItem(
                hostDeviceId = host.hostDeviceId,
                hostName = host.hostName,
                tlsCertSha256 = host.tlsCertSha256,
                endpoints = host.endpoints,
                discoveredEndpoints = discoveredByHostId[host.hostDeviceId]?.endpoints ?: emptyList(),
                pairedAtUtc = host.pairedAtUtc,
                revokedAtUtc = host.revokedAtUtc,
                isPreferred = prefs.preferredHostId == host.hostDeviceId,
                isSelected = prefs.selectedHostId == host.hostDeviceId,
                statusCategory = statusCategory
            )
        }

        val pairedById = paired.associateBy { it.hostDeviceId }
        val discoveredItems = discovered.map { d ->
            val matched = d.hostDeviceId?.let { pairedById[it] }
            DiscoveredHostUiItem(
                key = d.key,
                serviceName = d.serviceName,
                hostDeviceId = d.hostDeviceId,
                hostName = d.hostName,
                endpoints = d.endpoints,
                isPaired = matched != null,
                isRevoked = matched?.revokedAtUtc != null
            )
        }

        val (title, subtitle) = friendlyStatus(snap, prefs.manualDisconnect)
        val preferredHostName = paired.firstOrNull { it.hostDeviceId == prefs.preferredHostId }?.hostName
        val hasActivePairedHost = paired.any { it.revokedAtUtc == null }
        val startupState = when {
            !prefs.isInitialStateRestored -> StartupState.INITIALIZING
            hasActivePairedHost || prefs.onboardingDismissed || prefs.storageError != null -> StartupState.READY
            else -> StartupState.NEEDS_ONBOARDING
        }

        return NexusUiState(
            localDeviceId = gateway.localDeviceId,
            localDeviceName = gateway.localDeviceName,
            connectionState = snap.state,
            friendlyStatusTitle = title,
            friendlyStatusSubtitle = subtitle,
            activeHostDeviceId = snap.activeHostDeviceId,
            activeHostName = snap.activeHostName,
            activeEndpoint = snap.activeEndpoint,
            lastRttMs = snap.lastRttMs,
            isPairing = snap.isPairing,
            isDiscovering = isDiscovering,
            autoConnectEnabled = prefs.autoConnect,
            backgroundConnectivityEnabled = coordStatus.isBackgroundEnabled,
            isBackgroundServiceRunning = coordStatus.isServiceRunning,
            backgroundServiceError = coordStatus.lastServiceStartError,
            startOnBootEnabled = _startOnBootEnabled.value,
            companionPresenceEnabled = _companionPresenceEnabled.value,
            isCompanionSupported = gateway.isCompanionSupported,
            isCompanionAssociated = gateway.isCompanionAssociated,
            isCompanionObserving = gateway.isCompanionObserving,
            isCompanionWakeupVerified = gateway.isCompanionWakeupVerified,
            companionStandbyState = gateway.companionStandbyState,
            isBluetoothEnabled = gateway.isBluetoothEnabled,
            preferredHostDeviceId = prefs.preferredHostId,
            preferredHostName = preferredHostName,
            manualDisconnectActive = prefs.manualDisconnect,
            selectedHostDeviceId = prefs.selectedHostId,
            themeMode = prefs.themeMode,
            doodlePatternEnabled = _doodlePatternEnabled.value,
            doodleInteractiveEnabled = _doodleInteractiveEnabled.value,
            reducedMotionEnabled = _reducedMotionEnabled.value,
            isInitialStateRestored = prefs.isInitialStateRestored,
            startupState = startupState,
            isOnboardingDismissed = prefs.onboardingDismissed,
            peerSupportsClipboard = gateway.clipboardStatus.value.peerSupportsClipboard,
            peerSupportsPcStorage = gateway.peerSupportsPcStorage(),
            trustedHosts = trustedItems,
            discoveredHosts = discoveredItems,
            diagnosticMessages = messages,
            diagnosticLogs = logs,
            selectedFilesToSend = transferBundle.selectedFiles,
            fileTransfers = transferBundle.transfers,
            batchProgress = transferBundle.batchProgress,
            transferHistory = transferBundle.history,
            autoAcceptForActiveHost = (snap.activeHostDeviceId ?: prefs.selectedHostId)
                ?.let { gateway.isAutoAcceptEnabledForHost(it) } ?: false,
            clipboardSyncForActiveHost = (snap.activeHostDeviceId ?: prefs.selectedHostId)
                ?.let { gateway.isClipboardSyncEnabledForHost(it) } ?: false,
            clipboardAutoSendForActiveHost = (snap.activeHostDeviceId ?: prefs.selectedHostId)
                ?.let { gateway.isClipboardAutoSendEnabledForHost(it) } ?: false,
            clipboardAutoReceiveForActiveHost = (snap.activeHostDeviceId ?: prefs.selectedHostId)
                ?.let { gateway.isClipboardAutoReceiveEnabledForHost(it) } ?: false,
            hasPendingReceivedClipboard = gateway.clipboardStatus.value.hasPendingManualCopy,
            hasActiveClipboardImage = gateway.clipboardStatus.value.hasActiveClipboardImage,
            isClipboardPaused = gateway.clipboardStatus.value.isPaused,
            clipboardHistoryEnabled = gateway.isClipboardHistoryEnabled(),
            clipboardHistoryEntries = if (gateway.isClipboardHistoryEnabled()) gateway.getClipboardHistory() else emptyList(),
            clipboardAvailabilityText = when {
                snap.state != ConnectionState.PairedReady -> "Offline: connect to PC to sync."
                !gateway.clipboardStatus.value.peerSupportsClipboard -> "PC does not support clipboard.sync.v1."
                else -> "Android 10+: auto-send requires Nexus in focus; use Send clip anytime."
            },
            clipboardStatusText = gateway.clipboardStatus.value.lastStatus,
            notificationMirrorState = notificationState,
            notificationMirrorForActiveHost = (snap.activeHostDeviceId ?: prefs.selectedHostId ?: prefs.preferredHostId)
                ?.let { gateway.isNotificationMirrorEnabledForHost(it) } ?: false,
            notificationMirrorPaused = gateway.isNotificationMirrorPaused(),
            notificationHideContent = gateway.isNotificationHideContentEnabled(),
            notificationAllowedPackages = (snap.activeHostDeviceId ?: prefs.selectedHostId ?: prefs.preferredHostId)
                ?.let { gateway.getNotificationAllowedPackages(it) } ?: emptySet(),
            notificationBlockedPackages = (snap.activeHostDeviceId ?: prefs.selectedHostId ?: prefs.preferredHostId)
                ?.let { gateway.getNotificationBlockedPackages(it) } ?: emptySet(),
            notificationAllowlistMode = (snap.activeHostDeviceId ?: prefs.selectedHostId ?: prefs.preferredHostId)
                ?.let { gateway.isNotificationAllowlistMode(it) } ?: false,
            deviceTelemetryState = telemetryState,
            deviceTelemetryEnabledForActiveHost = (snap.activeHostDeviceId
                ?: prefs.selectedHostId
                ?: prefs.preferredHostId
                ?: paired.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId)
                ?.let { gateway.isDeviceTelemetryEnabledForHost(it) } ?: true,
            deviceTelemetryEnabledByHostId = paired.associate { host ->
                host.hostDeviceId to gateway.isDeviceTelemetryEnabledForHost(host.hostDeviceId)
            },
            mediaControlsState = mediaState,
            mediaControlsEnabledForActiveHost = (snap.activeHostDeviceId
                ?: prefs.selectedHostId
                ?: prefs.preferredHostId
                ?: paired.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId)
                ?.let { gateway.isMediaControlsEnabledForHost(it) } ?: false,
            mediaControlsEnabledByHostId = paired.associate { host ->
                host.hostDeviceId to gateway.isMediaControlsEnabledForHost(host.hostDeviceId)
            },
            mediaSharingPaused = gateway.isMediaSharingPaused(),
            mediaHideMetadata = gateway.isMediaHideMetadata(),
            deviceControlsState = controlsState,
            deviceControlsEnabledForActiveHost = (snap.activeHostDeviceId
                ?: prefs.selectedHostId
                ?: prefs.preferredHostId
                ?: paired.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId)
                ?.let { gateway.isDeviceControlsEnabledForHost(it) } ?: false,
            deviceControlsEnabledByHostId = paired.associate { host ->
                host.hostDeviceId to gateway.isDeviceControlsEnabledForHost(host.hostDeviceId)
            },
            findPhoneState = utilities.findPhone,
            findPhoneEnabledForActiveHost = (snap.activeHostDeviceId
                ?: prefs.selectedHostId
                ?: prefs.preferredHostId
                ?: paired.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId)
                ?.let { gateway.isFindPhoneEnabledForHost(it) } ?: true,
            findPhoneEnabledByHostId = paired.associate { host ->
                host.hostDeviceId to gateway.isFindPhoneEnabledForHost(host.hostDeviceId)
            },
            pcRemoteState = utilities.pcRemote,
            audioBridgeState = utilities.audioBridge,
            screenMirrorState = utilities.screenMirror,
            pcDisplayState = utilities.pcDisplay,
            callsState = utilities.calls,
            callsEnabledForActiveHost = (snap.activeHostDeviceId
                ?: prefs.selectedHostId
                ?: prefs.preferredHostId
                ?: paired.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId)
                ?.let { gateway.isCallsEnabledForHost(it) } ?: false,
            callsEnabledByHostId = paired.associate { host ->
                host.hostDeviceId to gateway.isCallsEnabledForHost(host.hostDeviceId)
            },
            phoneStorageState = utilities.phoneStorage,
            pcStorageState = utilities.pcStorage,
            storageError = prefs.storageError,
            pairingFeedback = prefs.pairingFeedback
        )
    }

    private fun friendlyStatus(snap: SessionSnapshot, manualDisconnect: Boolean): Pair<String, String> {
        val targetName = snap.activeHostName ?: "Windows host"
        return when (snap.state) {
            ConnectionState.Disconnected -> if (manualDisconnect) {
                "Disconnected" to "Auto-connect paused after manual disconnect."
            } else {
                "Disconnected" to "Ready to connect to a paired Windows PC."
            }
            ConnectionState.Discovering -> "Searching" to "Looking for nearby Nexus hosts on Wi-Fi..."
            ConnectionState.Connecting -> "Connecting" to "Opening encrypted TLS session to $targetName..."
            ConnectionState.PinningVerified -> "TLS Verified" to "Certificate pin matched $targetName. Negotiating..."
            ConnectionState.Authenticating -> "Authenticating" to "Verifying device identity with $targetName..."
            ConnectionState.PairedReady -> "Connected" to "Encrypted session active with $targetName."
            ConnectionState.Reconnecting -> "Reconnecting" to "Waiting to restore connection to $targetName..."
            ConnectionState.Revoked -> "Access Revoked" to "$targetName revoked this device. Re-pair via QR to restore trust."
            ConnectionState.Failed -> "Connection Failed" to "Could not complete secure connection. Check Diagnostics."
        }
    }

    fun onForegroundChanged(isForeground: Boolean) {
        if (isForeground) {
            _manualDisconnectActive.value = gateway.isManualDisconnectActive
            gateway.setForeground(true)
            refreshTrustedHosts()
        } else {
            gateway.setForeground(false)
        }
    }

    fun refreshTrustedHosts() {
        _manualDisconnectActive.value = gateway.isManualDisconnectActive
        viewModelScope.launch {
            val result = withContext(ioDispatcher) {
                runCatching { gateway.listTrustedHosts() }
            }
            result.onSuccess { hosts ->
                _pairedHosts.value = hosts
                _storageError.value = null
            }.onFailure { err ->
                _storageError.value = "Encrypted device store could not be read: ${err.message ?: "Unknown error"}"
            }
            _initialStateRestored.value = true
        }
    }

    fun connectToHost(hostDeviceId: String) {
        val host = _pairedHosts.value.firstOrNull { it.hostDeviceId == hostDeviceId } ?: return
        _selectedHostId.value = hostDeviceId
        _manualDisconnectActive.value = false
        gateway.isManualDisconnectActive = false
        val discoveredForHost = gateway.discoveredHosts.value
            .firstOrNull { it.hostDeviceId == hostDeviceId }?.endpoints ?: emptyList()
        gateway.connectToPairedHost(host, discoveredForHost, enableAutoReconnect = _autoConnectEnabled.value)
    }

    fun disconnect() {
        _manualDisconnectActive.value = true
        gateway.isManualDisconnectActive = true
        gateway.disconnect(userInitiated = true)
    }

    fun setPreferredHost(hostDeviceId: String?) {
        gateway.userClearedPreferredHost = (hostDeviceId == null)
        _preferredHostId.value = hostDeviceId
        gateway.preferredHostDeviceId = hostDeviceId
        if (hostDeviceId == null) {
            gateway.setAutoReconnectEnabled(false)
        }
    }

    fun setAutoConnectEnabled(enabled: Boolean) {
        _autoConnectEnabled.value = enabled
        gateway.isAutoConnectEnabled = enabled
        gateway.setAutoReconnectEnabled(enabled)
        if (enabled) {
            _manualDisconnectActive.value = false
            gateway.isManualDisconnectActive = false
            gateway.requestAutoConnectEvaluation()
        }
    }

    fun setBackgroundConnectivityEnabled(enabled: Boolean) {
        if (enabled) {
            _manualDisconnectActive.value = false
            gateway.isManualDisconnectActive = false
        }
        gateway.setBackgroundConnectivityEnabled(enabled)
    }

    fun setStartOnBootEnabled(enabled: Boolean) {
        _startOnBootEnabled.value = enabled
        gateway.setStartOnBootEnabled(enabled)
    }

    fun setCompanionPresenceEnabled(enabled: Boolean) {
        _companionPresenceEnabled.value = enabled
        gateway.setCompanionPresenceEnabled(enabled)
    }

    fun requestCompanionAssociation(
        hostDeviceId: String,
        onIntentSenderReady: (android.content.IntentSender) -> Unit,
        onUnavailable: (String) -> Unit
    ) = gateway.requestCompanionAssociation(hostDeviceId, onIntentSenderReady, onUnavailable)

    fun onCompanionAssociationCompleted(associationId: Int? = null, macAddress: String? = null) {
        gateway.onCompanionAssociationCompleted(associationId, macAddress)
        _companionPresenceEnabled.value = gateway.isCompanionPresenceEnabled
    }

    fun removeCompanionAssociation() {
        gateway.removeCompanionAssociation()
        _companionPresenceEnabled.value = false
    }

    fun forgetHost(hostDeviceId: String) {
        gateway.onHostForgotten(hostDeviceId)
        if (_preferredHostId.value == hostDeviceId) {
            _preferredHostId.value = null
        }
        if (_selectedHostId.value == hostDeviceId) {
            _selectedHostId.value = null
        }
        viewModelScope.launch {
            val result = withContext(ioDispatcher) {
                runCatching {
                    gateway.removeTrustedHost(hostDeviceId)
                    gateway.clearPrefsForHost(hostDeviceId)
                    gateway.listTrustedHosts()
                }
            }
            result.onSuccess { updated ->
                _pairedHosts.value = updated
                _manualDisconnectActive.value = gateway.isManualDisconnectActive
                _storageError.value = null
            }.onFailure { err ->
                _storageError.value = "Failed to remove device from encrypted store: ${err.message ?: "Unknown error"}"
            }
        }
    }

    fun startPairingFromRawPayload(rawPayload: String): Boolean {
        val parsed = runCatching {
            ProtocolJson.json.decodeFromString<QrPairingPayload>(rawPayload.trim())
        }.getOrNull()
        if (parsed == null) {
            _pairingFeedback.value = "Invalid Nexus pairing payload. Scan the QR code shown in Nexus Desktop."
            gateway.appendDiagnosticLog("Rejected invalid pairing payload format.")
            return false
        }
        _pairingFeedback.value = "Connecting to ${parsed.hostName} for pairing approval..."
        _manualDisconnectActive.value = false
        gateway.isManualDisconnectActive = false
        gateway.startPairing(parsed)
        return true
    }

    fun clearPairingFeedback() {
        _pairingFeedback.value = null
    }

    fun refreshDiscovery() {
        gateway.refreshDiscovery()
    }

    fun selectHost(hostDeviceId: String?) {
        _selectedHostId.value = hostDeviceId
    }

    fun sendDiagnosticMessage(text: String): Boolean {
        val trimmed = text.trim()
        if (trimmed.isEmpty()) return false
        val queued = gateway.sendChatMessage(trimmed)
        if (queued) {
            _diagnosticMessages.update { list ->
                (list + DiagnosticMessageItem(
                    id = UUID.randomUUID().toString(),
                    sender = gateway.localDeviceName,
                    text = trimmed,
                    isIncoming = false,
                    deliveryLabel = "Queued"
                )).takeLast(100)
            }
        }
        return queued
    }

    fun sendPing(): Boolean = gateway.sendPing()

    fun offerFile(uriString: String): Boolean = gateway.offerFile(uriString)
    fun addSelectedFiles(files: List<SelectedAndroidFile>) {
        _selectedFilesToSend.update { current ->
            val existing = current.mapTo(HashSet()) { it.uriString }
            current + files.filter { existing.add(it.uriString) }
        }
    }
    fun removeSelectedFile(uriString: String) {
        _selectedFilesToSend.update { current -> current.filterNot { it.uriString == uriString } }
    }
    fun clearSelectedFiles() {
        _selectedFilesToSend.value = emptyList()
    }
    fun sendSelectedFilesBatch(): Int {
        val uris = _selectedFilesToSend.value.map { it.uriString }
        if (uris.isEmpty()) return 0
        val count = gateway.enqueueFiles(uris)
        if (count > 0) {
            _selectedFilesToSend.value = emptyList()
        }
        return count
    }
    fun enqueueFiles(uriStrings: List<String>): Int = gateway.enqueueFiles(uriStrings)
    fun enqueueFolderTreeUri(treeUriString: String): Int = gateway.enqueueFolderTreeUri(treeUriString)
    fun acceptFileTransfer(transferId: String): Boolean = gateway.acceptFileTransfer(transferId)
    fun rejectFileTransfer(transferId: String): Boolean = gateway.rejectFileTransfer(transferId)
    fun cancelFileTransfer(transferId: String) = gateway.cancelFileTransfer(transferId)
    fun removeQueuedTransfer(transferId: String): Boolean = gateway.removeQueuedTransfer(transferId)
    fun retryTransfer(transferId: String): Boolean = gateway.retryTransfer(transferId)
    fun pauseTransfer(transferId: String): Boolean = gateway.pauseTransfer(transferId)
    fun resumeTransfer(transferId: String): Boolean = gateway.resumeTransfer(transferId)
    fun cancelAllTransfers() = gateway.cancelAllTransfers()
    fun acceptIncomingBatch(batchId: String) = gateway.acceptIncomingBatch(batchId)
    fun rejectIncomingBatch(batchId: String) = gateway.rejectIncomingBatch(batchId)
    fun clearTransferHistory() = gateway.clearTransferHistory()
    fun refreshPhoneStorageAccess() = gateway.refreshPhoneStorageAccess()
    fun ensurePcStorageLoaded() = gateway.ensurePcStorageLoaded()
    fun navigatePcStorageTo(path: String) = gateway.navigatePcStorageTo(path)
    fun navigatePcStorageBack() = gateway.navigatePcStorageBack()
    fun navigatePcStorageForward() = gateway.navigatePcStorageForward()
    fun navigatePcStorageUp() = gateway.navigatePcStorageUp()
    fun refreshPcStorage() = gateway.refreshPcStorage()
    fun downloadPcStoragePaths(paths: List<String>): Boolean = gateway.downloadPcStoragePaths(paths)
    fun setAutoAcceptForActiveHost(enabled: Boolean) {
        val hostId = gateway.sessionSnapshot.value.activeHostDeviceId ?: _selectedHostId.value ?: return
        gateway.setAutoAcceptForHost(hostId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setClipboardSyncForActiveHost(enabled: Boolean) {
        val hostId = gateway.sessionSnapshot.value.activeHostDeviceId ?: _selectedHostId.value ?: return
        gateway.setClipboardSyncForHost(hostId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setClipboardAutoSendForActiveHost(enabled: Boolean) {
        val hostId = gateway.sessionSnapshot.value.activeHostDeviceId ?: _selectedHostId.value ?: return
        gateway.setClipboardAutoSendForHost(hostId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setClipboardAutoReceiveForActiveHost(enabled: Boolean) {
        val hostId = gateway.sessionSnapshot.value.activeHostDeviceId ?: _selectedHostId.value ?: return
        gateway.setClipboardAutoReceiveForHost(hostId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun sendCurrentClipboard() {
        gateway.sendCurrentClipboard()
        _autoAcceptVersion.update { it + 1 }
    }

    fun copyPendingReceivedClipboard() {
        gateway.copyPendingReceivedClipboard()
        _autoAcceptVersion.update { it + 1 }
    }

    fun saveActiveClipboardImageToGallery() {
        gateway.saveActiveClipboardImageToGallery()
        _autoAcceptVersion.update { it + 1 }
    }

    fun setClipboardPaused(paused: Boolean) {
        gateway.setClipboardPaused(paused)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setClipboardHistoryEnabled(enabled: Boolean) {
        gateway.setClipboardHistoryEnabled(enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun copyClipboardHistoryEntry(entry: com.nexus.android.clipboard.ClipboardHistoryEntry) {
        gateway.copyClipboardHistoryEntry(entry)
        _autoAcceptVersion.update { it + 1 }
    }

    fun deleteClipboardHistoryEntry(id: String) {
        gateway.deleteClipboardHistoryEntry(id)
        _autoAcceptVersion.update { it + 1 }
    }

    fun clearClipboardHistory() {
        gateway.clearClipboardHistory()
        _autoAcceptVersion.update { it + 1 }
    }

    private fun resolveTargetHostIdForSettings(): String? =
        gateway.sessionSnapshot.value.activeHostDeviceId ?: _selectedHostId.value ?: _preferredHostId.value

    fun setNotificationMirrorForActiveHost(enabled: Boolean) {
        val hostId = resolveTargetHostIdForSettings() ?: return
        gateway.setNotificationMirrorForHost(hostId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setNotificationMirrorPaused(paused: Boolean) {
        gateway.setNotificationMirrorPaused(paused)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setNotificationHideContent(hide: Boolean) {
        gateway.setNotificationHideContent(hide)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setNotificationAllowedPackagesForActiveHost(packages: Set<String>) {
        val hostId = resolveTargetHostIdForSettings() ?: return
        gateway.setNotificationAllowedPackages(hostId, packages)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setNotificationBlockedPackagesForActiveHost(packages: Set<String>) {
        val hostId = resolveTargetHostIdForSettings() ?: return
        gateway.setNotificationBlockedPackages(hostId, packages)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setNotificationAllowlistModeForActiveHost(allowlist: Boolean) {
        val hostId = resolveTargetHostIdForSettings() ?: return
        gateway.setNotificationAllowlistMode(hostId, allowlist)
        _autoAcceptVersion.update { it + 1 }
    }

    fun dismissPendingNotificationEnableRequest() {
        gateway.dismissPendingNotificationEnableRequest()
    }

    fun refreshNotificationMirrorPermission() {
        gateway.refreshNotificationMirrorPermission()
        _autoAcceptVersion.update { it + 1 }
    }

    fun listInstalledMirrorableApps(): List<Pair<String, String>> =
        gateway.listInstalledMirrorableApps()

    fun setDeviceTelemetryForHost(hostDeviceId: String, enabled: Boolean) {
        gateway.setDeviceTelemetryForHost(hostDeviceId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setDeviceTelemetryForActiveHost(enabled: Boolean) {
        val hostId = resolveTargetHostIdForSettings()
            ?: _pairedHosts.value.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId
            ?: return
        setDeviceTelemetryForHost(hostId, enabled)
    }

    fun setMediaControlsForHost(hostDeviceId: String, enabled: Boolean) {
        gateway.setMediaControlsForHost(hostDeviceId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setMediaControlsForActiveHost(enabled: Boolean) {
        val hostId = resolveTargetHostIdForSettings()
            ?: _pairedHosts.value.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId
            ?: return
        setMediaControlsForHost(hostId, enabled)
    }

    fun setMediaSharingPaused(paused: Boolean) {
        gateway.setMediaSharingPaused(paused)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setMediaHideMetadata(hide: Boolean) {
        gateway.setMediaHideMetadata(hide)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setDeviceControlsForHost(hostDeviceId: String, enabled: Boolean) {
        gateway.setDeviceControlsForHost(hostDeviceId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setDeviceControlsForActiveHost(enabled: Boolean) {
        val hostId = resolveTargetHostIdForSettings()
            ?: _pairedHosts.value.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId
            ?: return
        setDeviceControlsForHost(hostId, enabled)
    }

    fun refreshDeviceControlsPermission() {
        gateway.refreshDeviceControlsPermission()
        _autoAcceptVersion.update { it + 1 }
    }

    fun setFindPhoneForHost(hostDeviceId: String, enabled: Boolean) {
        gateway.setFindPhoneForHost(hostDeviceId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun stopFindPhoneAlert() {
        gateway.stopFindPhoneAlert()
    }

    fun setCallsForHost(hostDeviceId: String, enabled: Boolean) {
        gateway.setCallsEnabledForHost(hostDeviceId, enabled)
        _autoAcceptVersion.update { it + 1 }
    }

    fun setCallsForActiveHost(enabled: Boolean) {
        val hostId = resolveTargetHostIdForSettings()
            ?: _pairedHosts.value.firstOrNull { it.revokedAtUtc == null }?.hostDeviceId
            ?: return
        setCallsForHost(hostId, enabled)
    }

    fun refreshCallsPermission() {
        gateway.refreshCallsPermission()
        _autoAcceptVersion.update { it + 1 }
    }

    fun pcRemoteController() = gateway.pcRemoteController()
    fun pcDisplayController() = gateway.pcDisplayController()

    fun setThemeMode(mode: ThemeMode) {
        _themeMode.value = mode
        gateway.themeMode = mode
    }

    fun setDoodlePatternEnabled(enabled: Boolean) {
        _doodlePatternEnabled.value = enabled
        gateway.isDoodlePatternEnabled = enabled
        _autoAcceptVersion.update { it + 1 }
    }

    fun setDoodleInteractiveEnabled(enabled: Boolean) {
        _doodleInteractiveEnabled.value = enabled
        gateway.isDoodleInteractiveEnabled = enabled
        _autoAcceptVersion.update { it + 1 }
    }

    fun setReducedMotionEnabled(enabled: Boolean) {
        _reducedMotionEnabled.value = enabled
        gateway.isReducedMotionEnabled = enabled
        _autoAcceptVersion.update { it + 1 }
    }

    fun dismissOnboarding() {
        _onboardingDismissed.value = true
        gateway.isOnboardingDismissed = true
        _autoAcceptVersion.update { it + 1 }
    }

    fun clearDiagnosticLogs() {
        gateway.clearDiagnosticLogs()
    }

    fun buildSanitizedDiagnosticsExport(): String {
        val snap = gateway.sessionSnapshot.value
        val header = buildString {
            appendLine("Nexus Diagnostics Export")
            appendLine("State: ${snap.state}")
            appendLine("Active Host: ${snap.activeHostName ?: "None"}")
            appendLine("Endpoint: ${snap.activeEndpoint ?: "None"}")
            appendLine("Last RTT: ${snap.lastRttMs?.let { "${it}ms" } ?: "N/A"}")
            appendLine("--- Events ---")
        }
        val body = gateway.diagnosticLogs.value.joinToString("\n") { DiagnosticLogSanitizer.sanitize(it) }
        return header + body
    }

    class Factory(private val gateway: NexusRuntimeGateway) : ViewModelProvider.Factory {
        @Suppress("UNCHECKED_CAST")
        override fun <T : ViewModel> create(modelClass: Class<T>): T {
            require(modelClass.isAssignableFrom(NexusMainViewModel::class.java)) {
                "Unknown ViewModel class: ${modelClass.name}"
            }
            return NexusMainViewModel(gateway) as T
        }
    }
}
