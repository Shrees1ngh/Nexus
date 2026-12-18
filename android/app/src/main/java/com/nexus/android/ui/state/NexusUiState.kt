package com.nexus.android.ui.state

import com.nexus.android.controls.DeviceControlsUiState
import com.nexus.android.di.CompanionStandbyState
import com.nexus.android.deviceinfo.DeviceTelemetryUiState
import com.nexus.android.media.MediaControlsUiState
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.storage.ThemeMode
import com.nexus.android.transfers.BatchProgressSnapshot
import com.nexus.android.transfers.FileTransferSnapshot
import com.nexus.android.transfers.TransferHistoryEntry

enum class StartupState {
    INITIALIZING,
    NEEDS_ONBOARDING,
    READY
}

enum class HostStatusCategory {
    AUTHENTICATED_ACTIVE,
    CONNECTING,
    RECONNECTING,
    TRUSTED_OFFLINE,
    REVOKED
}

data class TrustedHostUiItem(
    val hostDeviceId: String,
    val hostName: String,
    val tlsCertSha256: String,
    val endpoints: List<String>,
    val discoveredEndpoints: List<String>,
    val pairedAtUtc: String,
    val revokedAtUtc: String?,
    val isPreferred: Boolean,
    val isSelected: Boolean,
    val statusCategory: HostStatusCategory
)

data class DiscoveredHostUiItem(
    val key: String,
    val serviceName: String,
    val hostDeviceId: String?,
    val hostName: String,
    val endpoints: List<String>,
    val isPaired: Boolean,
    val isRevoked: Boolean
)

data class SelectedAndroidFile(
    val uriString: String,
    val fileName: String,
    val sizeBytes: Long
)

data class DiagnosticMessageItem(
    val id: String,
    val sender: String,
    val text: String,
    val isIncoming: Boolean,
    val deliveryLabel: String
)

data class NexusUiState(
    val localDeviceId: String = "",
    val localDeviceName: String = "",
    val connectionState: ConnectionState = ConnectionState.Disconnected,
    val friendlyStatusTitle: String = "Disconnected",
    val friendlyStatusSubtitle: String = "Not connected to a Windows host.",
    val activeHostDeviceId: String? = null,
    val activeHostName: String? = null,
    val activeEndpoint: String? = null,
    val lastRttMs: Long? = null,
    val isPairing: Boolean = false,
    val isDiscovering: Boolean = false,
    val autoConnectEnabled: Boolean = false,
    val backgroundConnectivityEnabled: Boolean = false,
    val isBackgroundServiceRunning: Boolean = false,
    val backgroundServiceError: String? = null,
    val startOnBootEnabled: Boolean = false,
    val companionPresenceEnabled: Boolean = false,
    val isCompanionSupported: Boolean = false,
    val isCompanionAssociated: Boolean = false,
    val isCompanionObserving: Boolean = false,
    val isCompanionWakeupVerified: Boolean = false,
    val companionStandbyState: CompanionStandbyState = CompanionStandbyState.UNSUPPORTED,
    val isBluetoothEnabled: Boolean = false,
    val preferredHostDeviceId: String? = null,
    val preferredHostName: String? = null,
    val manualDisconnectActive: Boolean = false,
    val selectedHostDeviceId: String? = null,
    val themeMode: ThemeMode = ThemeMode.SYSTEM,
    val doodlePatternEnabled: Boolean = true,
    val doodleInteractiveEnabled: Boolean = true,
    val reducedMotionEnabled: Boolean = false,
    val isInitialStateRestored: Boolean = true,
    val startupState: StartupState = StartupState.READY,
    val isOnboardingDismissed: Boolean = false,
    val peerSupportsClipboard: Boolean = false,
    val peerSupportsPcStorage: Boolean = false,
    val trustedHosts: List<TrustedHostUiItem> = emptyList(),
    val discoveredHosts: List<DiscoveredHostUiItem> = emptyList(),
    val diagnosticMessages: List<DiagnosticMessageItem> = emptyList(),
    val diagnosticLogs: List<String> = emptyList(),
    val selectedFilesToSend: List<SelectedAndroidFile> = emptyList(),
    val fileTransfers: List<FileTransferSnapshot> = emptyList(),
    val batchProgress: BatchProgressSnapshot = BatchProgressSnapshot(),
    val transferHistory: List<TransferHistoryEntry> = emptyList(),
    val autoAcceptForActiveHost: Boolean = false,
    val clipboardSyncForActiveHost: Boolean = false,
    val clipboardAutoSendForActiveHost: Boolean = false,
    val clipboardAutoReceiveForActiveHost: Boolean = false,
    val hasPendingReceivedClipboard: Boolean = false,
    val hasActiveClipboardImage: Boolean = false,
    val isClipboardPaused: Boolean = false,
    val clipboardHistoryEnabled: Boolean = false,
    val clipboardHistoryEntries: List<com.nexus.android.clipboard.ClipboardHistoryEntry> = emptyList(),
    val clipboardAvailabilityText: String? = null,
    val clipboardStatusText: String? = null,
    val notificationMirrorState: com.nexus.android.notifications.NotificationMirrorUiState = com.nexus.android.notifications.NotificationMirrorUiState(),
    val notificationMirrorForActiveHost: Boolean = false,
    val notificationMirrorPaused: Boolean = false,
    val notificationHideContent: Boolean = false,
    val notificationAllowedPackages: Set<String> = emptySet(),
    val notificationBlockedPackages: Set<String> = emptySet(),
    val notificationAllowlistMode: Boolean = false,
    val deviceTelemetryState: DeviceTelemetryUiState = DeviceTelemetryUiState(),
    val deviceTelemetryEnabledForActiveHost: Boolean = true,
    val deviceTelemetryEnabledByHostId: Map<String, Boolean> = emptyMap(),
    val mediaControlsState: MediaControlsUiState = MediaControlsUiState(),
    val mediaControlsEnabledForActiveHost: Boolean = false,
    val mediaControlsEnabledByHostId: Map<String, Boolean> = emptyMap(),
    val mediaSharingPaused: Boolean = false,
    val mediaHideMetadata: Boolean = false,
    val deviceControlsState: DeviceControlsUiState = DeviceControlsUiState(),
    val deviceControlsEnabledForActiveHost: Boolean = false,
    val deviceControlsEnabledByHostId: Map<String, Boolean> = emptyMap(),
    val findPhoneState: com.nexus.android.findphone.FindPhoneUiState = com.nexus.android.findphone.FindPhoneUiState(),
    val findPhoneEnabledForActiveHost: Boolean = true,
    val findPhoneEnabledByHostId: Map<String, Boolean> = emptyMap(),
    val pcRemoteState: com.nexus.android.pcremote.PcRemoteUiState = com.nexus.android.pcremote.PcRemoteUiState(),
    val audioBridgeState: com.nexus.android.audio.AudioBridgeUiState = com.nexus.android.audio.AudioBridgeUiState(),
    val screenMirrorState: com.nexus.android.screen.ScreenMirrorUiState = com.nexus.android.screen.ScreenMirrorUiState(),
    val pcDisplayState: com.nexus.android.pcdisplay.PcDisplayUiState = com.nexus.android.pcdisplay.PcDisplayUiState(),
    val callsState: com.nexus.android.calls.CallsUiState = com.nexus.android.calls.CallsUiState(),
    val callsEnabledForActiveHost: Boolean = false,
    val callsEnabledByHostId: Map<String, Boolean> = emptyMap(),
    val phoneStorageState: com.nexus.android.phonestorage.PhoneStorageUiState = com.nexus.android.phonestorage.PhoneStorageUiState(),
    val pcStorageState: com.nexus.android.pcstorage.PcStorageUiState = com.nexus.android.pcstorage.PcStorageUiState(),
    val storageError: String? = null,
    val pairingFeedback: String? = null
)
