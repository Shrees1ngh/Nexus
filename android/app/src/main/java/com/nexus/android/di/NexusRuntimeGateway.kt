package com.nexus.android.di

import com.nexus.android.clipboard.ClipboardSyncSnapshot
import com.nexus.android.controls.DeviceControlsUiState
import com.nexus.android.deviceinfo.DeviceTelemetryUiState
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.findphone.FindPhoneUiState
import com.nexus.android.media.MediaControlsUiState
import com.nexus.android.pcremote.PcRemoteController
import com.nexus.android.pcremote.PcRemoteUiState
import com.nexus.android.pcdisplay.PcDisplayController
import com.nexus.android.pcdisplay.PcDisplayUiState
import com.nexus.android.screen.ScreenMirrorUiState
import com.nexus.android.notifications.NotificationMirrorUiState
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.ThemeMode
import com.nexus.android.transfers.BatchProgressSnapshot
import com.nexus.android.transfers.FileTransferSnapshot
import com.nexus.android.transfers.TransferHistoryEntry
import com.nexus.android.transport.SessionSnapshot
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

enum class CompanionStandbyState {
    UNSUPPORTED,
    BLUETOOTH_DISABLED,
    NOT_ASSOCIATED,
    ASSOCIATED_UNREGISTERED,
    OBSERVATION_REGISTERED_UNVERIFIED,
    WAKEUP_VERIFIED
}

/**
 * Abstraction over Nexus's application-scoped networking, discovery, and storage engine.
 * Keeps ViewModels and Compose UI decoupled from Android system services and enables
 * deterministic JVM unit testing.
 */
interface NexusRuntimeGateway {
    val localDeviceId: String
    val localDeviceName: String

    val sessionSnapshot: StateFlow<SessionSnapshot>
    val discoveredHosts: StateFlow<List<DiscoveredHost>>
    val isDiscovering: StateFlow<Boolean>
    val coordinatorStatus: StateFlow<CoordinatorStatus>
    val diagnosticLogs: StateFlow<List<String>>
    val incomingMessages: StateFlow<Pair<String, String>?>
    val fileTransfers: StateFlow<List<FileTransferSnapshot>>
        get() = MutableStateFlow(emptyList())
    val batchProgress: StateFlow<BatchProgressSnapshot>
        get() = MutableStateFlow(BatchProgressSnapshot())
    val transferHistory: StateFlow<List<TransferHistoryEntry>>
        get() = MutableStateFlow(emptyList())

    var isAutoConnectEnabled: Boolean
    val isBackgroundConnectivityEnabled: Boolean
    val isStartOnBootEnabled: Boolean
    val isCompanionPresenceEnabled: Boolean
    val isCompanionSupported: Boolean
    val isCompanionAssociated: Boolean
        get() = false
    val isCompanionObserving: Boolean
        get() = false
    val isCompanionWakeupVerified: Boolean
        get() = false
    val companionStandbyState: CompanionStandbyState
        get() = CompanionStandbyState.UNSUPPORTED
    val isBluetoothEnabled: Boolean
        get() = false
    var preferredHostDeviceId: String?
    var isManualDisconnectActive: Boolean
    val manualDisconnectFlow: StateFlow<Boolean>
        get() = MutableStateFlow(isManualDisconnectActive)
    var userClearedPreferredHost: Boolean
        get() = false
        set(_) {}
    var isOnboardingDismissed: Boolean
        get() = false
        set(_) {}
    var themeMode: ThemeMode
    var isDoodlePatternEnabled: Boolean
        get() = true
        set(_) {}
    var isDoodleInteractiveEnabled: Boolean
        get() = true
        set(_) {}
    var isReducedMotionEnabled: Boolean
        get() = false
        set(_) {}

    fun listTrustedHosts(): List<PairedHostRecord>
    fun removeTrustedHost(hostDeviceId: String)
    fun clearPrefsForHost(hostDeviceId: String)

    fun setForeground(foreground: Boolean)
    fun startDiscovery()
    fun stopDiscovery()
    fun refreshDiscovery()

    fun setBackgroundConnectivityEnabled(enabled: Boolean)
    fun setStartOnBootEnabled(enabled: Boolean)
    fun setCompanionPresenceEnabled(enabled: Boolean)
    fun requestCompanionAssociation(
        hostDeviceId: String,
        onIntentSenderReady: (android.content.IntentSender) -> Unit,
        onUnavailable: (String) -> Unit
    ) {
        onUnavailable("Companion association is unavailable.")
    }
    fun onCompanionAssociationCompleted(associationId: Int? = null, macAddress: String? = null) {}
    fun removeCompanionAssociation() {}
    fun requestAutoConnectEvaluation() {}
    fun setExplicitDiscoveryRequested(requested: Boolean) {}
    fun setAutoReconnectEnabled(enabled: Boolean)
    fun startPairing(qr: QrPairingPayload)
    fun connectToPairedHost(host: PairedHostRecord, discoveredEndpoints: List<String>, enableAutoReconnect: Boolean)
    fun disconnect(userInitiated: Boolean = true)
    fun onHostForgotten(hostDeviceId: String)
    fun sendChatMessage(text: String): Boolean
    fun sendPing(): Boolean

    fun offerFile(uriString: String): Boolean = false
    fun enqueueFiles(uriStrings: List<String>): Int = 0
    fun enqueueFolderTreeUri(treeUriString: String): Int = 0
    fun acceptFileTransfer(transferId: String): Boolean = false
    fun rejectFileTransfer(transferId: String): Boolean = false
    fun cancelFileTransfer(transferId: String) {}
    fun removeQueuedTransfer(transferId: String): Boolean = false
    fun retryTransfer(transferId: String): Boolean = false
    fun pauseTransfer(transferId: String): Boolean = false
    fun resumeTransfer(transferId: String): Boolean = false
    fun cancelAllTransfers() {}
    fun acceptIncomingBatch(batchId: String) {}
    fun rejectIncomingBatch(batchId: String) {}
    fun clearTransferHistory() {}
    fun isAutoAcceptEnabledForHost(hostId: String): Boolean = false
    fun setAutoAcceptForHost(hostId: String, enabled: Boolean) {}

    val phoneStorageState: StateFlow<com.nexus.android.phonestorage.PhoneStorageUiState>
        get() = MutableStateFlow(com.nexus.android.phonestorage.PhoneStorageUiState())
    fun refreshPhoneStorageAccess() {}

    val pcStorageState: StateFlow<com.nexus.android.pcstorage.PcStorageUiState>
        get() = MutableStateFlow(com.nexus.android.pcstorage.PcStorageUiState())
    fun ensurePcStorageLoaded() {}
    fun navigatePcStorageTo(path: String) {}
    fun navigatePcStorageBack() {}
    fun navigatePcStorageForward() {}
    fun navigatePcStorageUp() {}
    fun refreshPcStorage() {}
    fun downloadPcStoragePaths(paths: List<String>): Boolean = false
    fun peerSupportsPcStorage(): Boolean = false

    val clipboardStatus: StateFlow<ClipboardSyncSnapshot>
        get() = kotlinx.coroutines.flow.MutableStateFlow(ClipboardSyncSnapshot())
    fun isClipboardSyncEnabledForHost(hostId: String): Boolean = false
    fun setClipboardSyncForHost(hostId: String, enabled: Boolean) {}
    fun isClipboardAutoSendEnabledForHost(hostId: String): Boolean = false
    fun setClipboardAutoSendForHost(hostId: String, enabled: Boolean) {}
    fun isClipboardAutoReceiveEnabledForHost(hostId: String): Boolean = false
    fun setClipboardAutoReceiveForHost(hostId: String, enabled: Boolean) {}
    fun sendCurrentClipboard(): Pair<Boolean, String> = false to "Not supported."
    fun copyPendingReceivedClipboard(): Pair<Boolean, String> = false to "Not supported."
    fun saveActiveClipboardImageToGallery(): Pair<Boolean, String> = false to "Not supported."
    fun setClipboardPaused(paused: Boolean) {}
    fun isClipboardHistoryEnabled(): Boolean = false
    fun setClipboardHistoryEnabled(enabled: Boolean) {}
    fun getClipboardHistory(): List<com.nexus.android.clipboard.ClipboardHistoryEntry> = emptyList()
    fun copyClipboardHistoryEntry(entry: com.nexus.android.clipboard.ClipboardHistoryEntry): Pair<Boolean, String> = false to "Not supported."
    fun deleteClipboardHistoryEntry(id: String): Boolean = false
    fun clearClipboardHistory() {}

    val notificationMirrorStatus: StateFlow<NotificationMirrorUiState>
        get() = MutableStateFlow(NotificationMirrorUiState())
    fun isNotificationMirrorEnabledForHost(hostId: String): Boolean = false
    fun setNotificationMirrorForHost(hostId: String, enabled: Boolean) {}
    fun isNotificationMirrorPaused(): Boolean = false
    fun setNotificationMirrorPaused(paused: Boolean) {}
    fun isNotificationHideContentEnabled(): Boolean = false
    fun setNotificationHideContent(hide: Boolean) {}
    fun getNotificationAllowedPackages(hostId: String): Set<String> = emptySet()
    fun setNotificationAllowedPackages(hostId: String, packages: Set<String>) {}
    fun getNotificationBlockedPackages(hostId: String): Set<String> = emptySet()
    fun setNotificationBlockedPackages(hostId: String, packages: Set<String>) {}
    fun isNotificationAllowlistMode(hostId: String): Boolean = false
    fun setNotificationAllowlistMode(hostId: String, allowlist: Boolean) {}
    fun dismissPendingNotificationEnableRequest() {}
    fun refreshNotificationMirrorPermission() {}
    fun listInstalledMirrorableApps(): List<Pair<String, String>> = emptyList()

    val deviceTelemetryStatus: StateFlow<DeviceTelemetryUiState>
        get() = MutableStateFlow(DeviceTelemetryUiState())
    fun isDeviceTelemetryEnabledForHost(hostId: String): Boolean = true
    fun setDeviceTelemetryForHost(hostId: String, enabled: Boolean) {}

    val mediaControlsStatus: StateFlow<MediaControlsUiState>
        get() = MutableStateFlow(MediaControlsUiState())
    fun isMediaControlsEnabledForHost(hostId: String): Boolean = false
    fun setMediaControlsForHost(hostId: String, enabled: Boolean) {}
    fun isMediaSharingPaused(): Boolean = false
    fun setMediaSharingPaused(paused: Boolean) {}
    fun isMediaHideMetadata(): Boolean = false
    fun setMediaHideMetadata(hide: Boolean) {}
    fun refreshMediaControlsPermission() {}

    val deviceControlsStatus: StateFlow<DeviceControlsUiState>
        get() = MutableStateFlow(DeviceControlsUiState())
    fun isDeviceControlsEnabledForHost(hostId: String): Boolean = false
    fun setDeviceControlsForHost(hostId: String, enabled: Boolean) {}
    fun refreshDeviceControlsPermission() {}

    val findPhoneStatus: StateFlow<FindPhoneUiState>
        get() = MutableStateFlow(FindPhoneUiState())
    fun isFindPhoneEnabledForHost(hostId: String): Boolean = true
    fun setFindPhoneForHost(hostId: String, enabled: Boolean) {}
    fun stopFindPhoneAlert() {}

    val pcRemoteState: StateFlow<PcRemoteUiState>
        get() = MutableStateFlow(PcRemoteUiState())
    fun pcRemoteController(): PcRemoteController? = null

    val audioBridgeState: StateFlow<com.nexus.android.audio.AudioBridgeUiState>
        get() = MutableStateFlow(com.nexus.android.audio.AudioBridgeUiState())

    val screenMirrorState: StateFlow<ScreenMirrorUiState>
        get() = MutableStateFlow(ScreenMirrorUiState())

    val pcDisplayState: StateFlow<PcDisplayUiState>
        get() = MutableStateFlow(PcDisplayUiState())
    fun pcDisplayController(): PcDisplayController? = null

    val callsStatus: StateFlow<com.nexus.android.calls.CallsUiState>
        get() = MutableStateFlow(com.nexus.android.calls.CallsUiState())
    fun isCallsEnabledForHost(hostId: String): Boolean = false
    fun setCallsEnabledForHost(hostId: String, enabled: Boolean) {}
    fun refreshCallsPermission() {}

    fun appendDiagnosticLog(entry: String)
    fun clearDiagnosticLogs()
}
