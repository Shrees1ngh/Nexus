package com.nexus.android.di

import android.Manifest
import android.bluetooth.BluetoothAdapter
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.Build
import android.os.Environment
import androidx.core.content.ContextCompat
import com.nexus.android.clipboard.AndroidClipboardProvider
import com.nexus.android.clipboard.ClipboardCoordinator
import com.nexus.android.clipboard.ClipboardPeer
import com.nexus.android.clipboard.ClipboardWriteResult
import com.nexus.android.clipboard.ClipboardSyncManager
import com.nexus.android.clipboard.ClipboardSyncSnapshot
import com.nexus.android.controls.AndroidDeviceControlsGateway
import com.nexus.android.controls.DeviceControlsManager
import com.nexus.android.controls.DeviceControlsPeer
import com.nexus.android.controls.DeviceControlsUiState
import com.nexus.android.deviceinfo.AndroidDeviceInfoProvider
import com.nexus.android.deviceinfo.AndroidDeviceTelemetryObservation
import com.nexus.android.deviceinfo.DeviceInfoReporter
import com.nexus.android.deviceinfo.DeviceTelemetryPeer
import com.nexus.android.deviceinfo.DeviceTelemetryUiState
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.discovery.NsdDiscoveryManager
import com.nexus.android.findphone.AndroidFindPhoneAlarmGateway
import com.nexus.android.findphone.FindPhoneManager
import com.nexus.android.findphone.FindPhoneUiState
import com.nexus.android.gallery.PhoneGalleryManager
import com.nexus.android.protocol.CallsPeer
import com.nexus.android.media.AndroidMediaSessionGateway
import com.nexus.android.media.MediaControlsManager
import com.nexus.android.media.MediaControlsUiState
import com.nexus.android.media.MediaPeer
import com.nexus.android.notifications.NexusNotificationListenerService
import com.nexus.android.notifications.NotificationMirrorManager
import com.nexus.android.notifications.NotificationMirrorUiState
import com.nexus.android.notifications.NotificationPeer
import com.nexus.android.pcremote.PcRemoteController
import com.nexus.android.pcremote.PcRemoteUiState
import com.nexus.android.pcdisplay.PcDisplayController
import com.nexus.android.pcdisplay.PcDisplayTransportBridge
import com.nexus.android.pcdisplay.PcDisplayUiState
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.screen.ScreenMirrorController
import com.nexus.android.screen.ScreenMirrorTransportBridge
import com.nexus.android.screen.ScreenMirrorUiState
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.security.AndroidDeviceIdentity
import com.nexus.android.service.NexusCompanionManager
import com.nexus.android.service.NexusConnectionService
import com.nexus.android.service.NexusNotificationHelper
import com.nexus.android.service.NexusSafetyNetJobService
import com.nexus.android.storage.AutoConnectPrefs
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.ThemeMode
import com.nexus.android.storage.TrustedHostStore
import com.nexus.android.transfers.AndroidFileTransferEnvironment
import com.nexus.android.transfers.AndroidTransferHistoryStore
import com.nexus.android.transfers.BatchProgressSnapshot
import com.nexus.android.transfers.FileTransferManager
import com.nexus.android.transfers.FileTransferSnapshot
import com.nexus.android.transfers.OutgoingEntry
import com.nexus.android.transfers.TransferCheckpointStore
import com.nexus.android.transfers.TransferHistoryEntry
import com.nexus.android.transport.DisconnectReason
import com.nexus.android.transport.NexusWebSocketClient
import com.nexus.android.transport.SessionSnapshot
import com.nexus.android.ui.state.DiagnosticLogSanitizer
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import com.nexus.android.phonestorage.PhoneStorageManager
import com.nexus.android.pcstorage.PcStorageBrowserManager

/**
 * Single application-scoped container owning Nexus's identity, encrypted host store,
 * WebSocket transport client, NSD discovery manager, and serialized lifecycle coordinator.
 */
class NexusAppContainer(appContext: Context) : NexusRuntimeGateway {
    private val context = appContext.applicationContext
    private val containerScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    private val identity = AndroidDeviceIdentity()
    private val hostStore = TrustedHostStore(context)
    private val autoConnectPrefs = AutoConnectPrefs(context)
    private val companionManager = NexusCompanionManager(context)
    @Volatile
    private var companionObservingActive = false
    @Volatile
    private var remoteDisconnectSuppressed = false
    @Volatile
    private var pendingAssociationHostId: String? = null
    @Volatile
    private var lastCompanionPresenceError: String? = null

    private val _diagnosticLogs = MutableStateFlow<List<String>>(emptyList())
    override val diagnosticLogs: StateFlow<List<String>> = _diagnosticLogs.asStateFlow()

    private val _incomingMessages = MutableStateFlow<Pair<String, String>?>(null)
    override val incomingMessages: StateFlow<Pair<String, String>?> = _incomingMessages.asStateFlow()

    private var lastPresenceEventKey: String? = null
    private var lastPresenceEventAtMs: Long = 0L

    private val phoneStorageManager: PhoneStorageManager by lazy {
        clearLegacyPhoneStorageGrant()
        PhoneStorageManager(
            storageRoot = ::phoneSharedStorageRoot,
            hasStorageAccess = ::hasPhoneStorageAccess,
            sendControlJson = { peerId, type, payload ->
                wsClient.sendControlJson(type, payload, expectedPeer = peerId)
            },
            enqueueDownloadEntries = { peerId, entries, batchId ->
                fileTransferManager.enqueueOutgoingEntries(entries, expectedPeer = peerId, requestedBatchId = batchId)
            },
            onDiagnosticLog = ::appendDiagnosticLog
        )
    }

    private val phoneGalleryManager: PhoneGalleryManager by lazy {
        PhoneGalleryManager(
            context = context,
            sendControlJson = { peerId, type, payload ->
                wsClient.sendControlJson(type, payload, expectedPeer = peerId)
            },
            enqueueMediaEntries = { peerId, entries, batchId ->
                fileTransferManager.enqueueOutgoingEntries(entries, expectedPeer = peerId, requestedBatchId = batchId)
            },
            onDiagnosticLog = ::appendDiagnosticLog
        )
    }

    override val phoneStorageState: StateFlow<com.nexus.android.phonestorage.PhoneStorageUiState>
        get() = phoneStorageManager.uiState

    override fun refreshPhoneStorageAccess() {
        phoneStorageManager.refreshAccessStatus()
        wsClient.sessionSnapshot.value.activeHostDeviceId?.let { hostId ->
            if (wsClient.sessionSnapshot.value.state == ConnectionState.PairedReady) {
                phoneStorageManager.pushAccessStatus(hostId)
                phoneGalleryManager.refreshAccessStatus(hostId)
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun phoneSharedStorageRoot() = Environment.getExternalStorageDirectory()

    private fun hasPhoneStorageAccess(): Boolean =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            Environment.isExternalStorageManager()
        } else {
            context.checkSelfPermission(Manifest.permission.READ_EXTERNAL_STORAGE) ==
                PackageManager.PERMISSION_GRANTED
        }

    private fun clearLegacyPhoneStorageGrant() {
        val preferences = context.getSharedPreferences("nexus_phone_storage", Context.MODE_PRIVATE)
        val legacyUri = preferences.getString("root_uri", null)
            ?.let { runCatching { android.net.Uri.parse(it) }.getOrNull() }
        if (legacyUri != null) {
            try {
                context.contentResolver.releasePersistableUriPermission(
                    legacyUri,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION
                )
            } catch (error: SecurityException) {
                appendDiagnosticLog("[PhoneStorage] Could not release the previous folder grant: ${error.message}")
            } catch (error: IllegalArgumentException) {
                appendDiagnosticLog("[PhoneStorage] Previous folder grant was already released: ${error.message}")
            }
        }
        preferences.edit().remove("root_uri").remove("root_name").apply()
    }

    private val pcStorageBrowserManager: PcStorageBrowserManager by lazy {
        PcStorageBrowserManager(
            sendControlJson = { peerId, type, payload ->
                wsClient.sendControlJson(type, payload, expectedPeer = peerId)
            },
            markBatchForAutoAccept = fileTransferManager::preapproveBatch,
            clearBatchAutoAccept = fileTransferManager::clearBatchPreapproval,
            onDiagnosticLog = ::appendDiagnosticLog
        )
    }

    override val pcStorageState: StateFlow<com.nexus.android.pcstorage.PcStorageUiState>
        get() = pcStorageBrowserManager.uiState

    override fun ensurePcStorageLoaded() {
        val snapshot = wsClient.sessionSnapshot.value
        if (snapshot.state == ConnectionState.PairedReady) {
            snapshot.activeHostDeviceId?.let(pcStorageBrowserManager::ensureLoaded)
        }
    }

    override fun navigatePcStorageTo(path: String) = pcStorageBrowserManager.navigateTo(path)
    override fun navigatePcStorageBack() = pcStorageBrowserManager.navigateBack()
    override fun navigatePcStorageForward() = pcStorageBrowserManager.navigateForward()
    override fun navigatePcStorageUp() = pcStorageBrowserManager.navigateUp()
    override fun refreshPcStorage() = pcStorageBrowserManager.refresh()
    override fun downloadPcStoragePaths(paths: List<String>) = pcStorageBrowserManager.download(paths)
    override fun peerSupportsPcStorage(): Boolean =
        com.nexus.android.protocol.Capabilities.PC_STORAGE_V1 in wsClient.activePeerCapabilities()

    private val wsClient: NexusWebSocketClient = NexusWebSocketClient(
        identity = identity,
        hostStore = hostStore,
        onStatusLog = { msg -> appendDiagnosticLog(msg) },
        onChatMessage = { sender, text -> _incomingMessages.value = sender to text },
        onRemoteExplicitDisconnect = { hostName -> onRemoteExplicitDisconnect(hostName) },
        onDiscoveryRefreshRequested = { nsdDiscovery.start() },
        onFileTransferMessage = { type, payload -> fileTransferManager.handleControlMessage(type, payload) },
        onClipboardMessage = { peer, type, payload -> clipboardSyncManager.handleControlMessage(peer, type, payload) },
        onNotificationMessage = { peer, type, envelopeId, replyTo, payload ->
            notificationMirrorManager.handleIncomingControlMessage(peer, type, envelopeId, replyTo, payload)
        },
        onDeviceInfoMessage = { peer, type, envelopeId, payload ->
            deviceInfoReporter.handleIncomingControlMessage(peer, type, envelopeId, payload)
        },
        onMediaMessage = { peer, type, envelopeId, payload ->
            mediaControlsManager.handleIncomingControlMessage(peer, type, envelopeId, payload)
        },
        onDeviceControlsMessage = { peer, type, envelopeId, payload ->
            deviceControlsManager.handleIncomingControlMessage(peer, type, envelopeId, payload)
        },
        onFindPhoneMessage = { peer, type, envelopeId, payload ->
            findPhoneManager.handleIncomingControlMessage(peer, type, envelopeId, payload)
        },
        onCallsMessage = { peer, type, envelopeId, payload ->
            callsManager.handleIncomingControlMessage(peer, type, envelopeId, payload)
        },
        onCrossControlMessage = { peer, type, payload ->
            when (type) {
                com.nexus.android.crosscontrol.CrossControlProtocol.SESSION_REQUEST ->
                    com.nexus.android.crosscontrol.CrossControlAccessibilityService.handleSessionRequest(peer, payload)
                com.nexus.android.crosscontrol.CrossControlProtocol.SESSION_STOP ->
                    com.nexus.android.crosscontrol.CrossControlAccessibilityService.stop("remote_session_stop")
                com.nexus.android.crosscontrol.CrossControlProtocol.INPUT ->
                    com.nexus.android.crosscontrol.CrossControlAccessibilityService.deliver(peer, payload)
                com.nexus.android.crosscontrol.CrossControlProtocol.KEY ->
                    com.nexus.android.crosscontrol.CrossControlAccessibilityService.deliverKey(peer, payload)
            }
        },
        onPcRemoteMessage = { peer, type, _, payload ->
            pcRemoteController.handleIncomingControlMessage(peer, type, payload)
        },
        onScreenMirrorMessage = { type, payload ->
            ScreenMirrorController.handleControlMessage(context, type, payload)
        },
        onPcDisplayMessage = { type, payload ->
            pcDisplayController.handleControlMessage(type, payload)
        },
        onWebcamMessage = { type, payload ->
            webcamController.handleControlMessage(type, payload)
        },
        onAudioMessage = { type, payload ->
            com.nexus.android.audio.AudioBridgeController.handleControlMessage(context, wsClient, type, payload)
        },
        onPhoneStorageMessage = { peerId, type, payload ->
            if (type.startsWith("phone.gallery.")) {
                phoneGalleryManager.handleMessage(peerId, type, payload)
            } else {
                phoneStorageManager.handleMessage(peerId, type, payload)
            }
        },
        onPcStorageMessage = { peerId, type, payload ->
            pcStorageBrowserManager.handleIncomingMessage(peerId, type, payload)
        }
    ).also { client ->
        com.nexus.android.audio.AudioBridgeController.attachTransport(context, client)
        client.keepAliveForActiveSession = {
            com.nexus.android.webcam.WebcamSessionController.getInstance(context).isSessionActive() ||
                ScreenMirrorController.isSessionActive() ||
                com.nexus.android.audio.AudioBridgeController.uiState.value.isActive ||
                com.nexus.android.audio.AudioBridgeController.uiState.value.isConnecting ||
                hasActiveFileTransfer()
        }
    }

    private val webcamController: com.nexus.android.webcam.WebcamSessionController by lazy {
        com.nexus.android.webcam.WebcamSessionController.getInstance(context).also { ctrl ->
            ctrl.attachTransportBridge(object : com.nexus.android.webcam.WebcamTransportBridge {
                override fun activeHostName(): String? = wsClient.activeHostName()
                override fun activeEndpointUrl(): String? = wsClient.activeEndpointUrl()
                override fun activePinnedClient(): okhttp3.OkHttpClient? = wsClient.activePinnedOkHttpClient()
                override fun createDedicatedVideoClient(): okhttp3.OkHttpClient? =
                    wsClient.createDedicatedPinnedOkHttpClient()
                override fun sendControlMessage(type: String, payload: kotlinx.serialization.json.JsonElement): Boolean =
                    wsClient.sendWebcamControlMessage(type, payload)
            })
        }
    }

    private fun activeTrustedNotificationPeer(): NotificationPeer? = wsClient.activeNotificationPeer()?.takeIf { peer ->
        hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
    }

    private val notificationMirrorManager: NotificationMirrorManager = NotificationMirrorManager(
        ownPackageName = context.packageName,
        gateway = NexusNotificationListenerService.createAndroidGateway(context),
        activePeer = ::activeTrustedNotificationPeer,
        sendSerializedEnvelope = { peer, rawJson ->
            wsClient.withNotificationPeer(peer) {
                wsClient.sendSerializedEnvelope(peer.id, peer.session, rawJson)
            } == true
        },
        isMirroringEnabledForHost = { hostId -> autoConnectPrefs.isNotificationMirrorEnabledForHost(hostId) },
        isPausedProvider = { autoConnectPrefs.isNotificationMirrorPaused },
        isHideContentProvider = { autoConnectPrefs.isNotificationHideContent },
        allowedPackagesProvider = { hostId -> autoConnectPrefs.getNotificationAllowedPackages(hostId) },
        blockedPackagesProvider = { hostId -> autoConnectPrefs.getNotificationBlockedPackages(hostId) },
        allowlistModeProvider = { hostId -> autoConnectPrefs.isNotificationAllowlistMode(hostId) },
        onEnableRequestedFromPeer = { hostId ->
            val hostName = hostStore.listHosts().firstOrNull { it.hostDeviceId == hostId }?.hostName ?: "Windows PC"
            appendDiagnosticLog("[Notifications] Setup requested by $hostName.")
        },
        onDiagnosticLog = ::appendDiagnosticLog
    ).also { mgr ->
        NexusNotificationListenerService.attachManager(mgr)
    }

    override val notificationMirrorStatus: StateFlow<NotificationMirrorUiState>
        get() = notificationMirrorManager.uiState

    private fun activeTrustedTelemetryPeer(): DeviceTelemetryPeer? = wsClient.activeTelemetryPeer()?.takeIf { peer ->
        hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
    }

    private val deviceInfoReporter: DeviceInfoReporter = DeviceInfoReporter(
        provider = AndroidDeviceInfoProvider(context) { localDeviceName },
        observation = AndroidDeviceTelemetryObservation(context),
        activePeer = ::activeTrustedTelemetryPeer,
        sendSerializedEnvelope = { peer, rawJson ->
            wsClient.withTelemetryPeer(peer) {
                wsClient.sendSerializedEnvelope(peer.id, peer.session, rawJson)
            } == true
        },
        isTelemetryEnabledForHost = { hostId -> autoConnectPrefs.isDeviceTelemetryEnabledForHost(hostId) },
        onDiagnosticLog = ::appendDiagnosticLog
    )

    override val deviceTelemetryStatus: StateFlow<DeviceTelemetryUiState>
        get() = deviceInfoReporter.uiState

    private fun activeTrustedMediaPeer(): MediaPeer? = wsClient.activeMediaPeer()?.takeIf { peer ->
        hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
    }

    private val mediaControlsManager: MediaControlsManager = MediaControlsManager(
        gateway = AndroidMediaSessionGateway(context),
        activePeer = ::activeTrustedMediaPeer,
        sendSerializedEnvelope = { peer, rawJson ->
            wsClient.withMediaPeer(peer) {
                wsClient.sendSerializedEnvelope(peer.id, peer.session, rawJson)
            } == true
        },
        isSharingEnabledForHost = { hostId -> autoConnectPrefs.isMediaControlsEnabledForHost(hostId) },
        isSharingPausedProvider = { autoConnectPrefs.isMediaSharingPaused },
        isHideMetadataProvider = { autoConnectPrefs.isMediaHideMetadata },
        onDiagnosticLog = ::appendDiagnosticLog
    ).also { mgr ->
        NexusNotificationListenerService.attachMediaObserver(mgr)
    }

    override val mediaControlsStatus: StateFlow<MediaControlsUiState>
        get() = mediaControlsManager.uiState

    private fun activeTrustedDeviceControlsPeer(): DeviceControlsPeer? = wsClient.activeDeviceControlsPeer()?.takeIf { peer ->
        hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
    }

    private val deviceControlsManager: DeviceControlsManager = DeviceControlsManager(
        gateway = AndroidDeviceControlsGateway(context),
        activePeer = ::activeTrustedDeviceControlsPeer,
        sendSerializedEnvelope = { peer, rawJson ->
            wsClient.withDeviceControlsPeer(peer) {
                wsClient.sendSerializedEnvelope(peer.id, peer.session, rawJson)
            } == true
        },
        isSharingEnabledForHost = { hostId -> autoConnectPrefs.isDeviceControlsEnabledForHost(hostId) },
        onDiagnosticLog = ::appendDiagnosticLog
    )

    override val deviceControlsStatus: StateFlow<DeviceControlsUiState>
        get() = deviceControlsManager.uiState

    private fun activeTrustedFindPhonePeer(): com.nexus.android.protocol.FindPhonePeer? =
        wsClient.activeFindPhonePeer()?.takeIf { peer ->
            hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
        }

    private val findPhoneManager: FindPhoneManager = FindPhoneManager(
        gateway = AndroidFindPhoneAlarmGateway(context),
        activePeer = ::activeTrustedFindPhonePeer,
        sendSerializedEnvelope = { peer, rawJson ->
            wsClient.withFindPhonePeer(peer) {
                wsClient.sendSerializedEnvelope(peer.id, peer.session, rawJson)
            } == true
        },
        isEnabledForHost = { hostId -> autoConnectPrefs.isFindPhoneEnabledForHost(hostId) },
        hostDisplayName = { hostId ->
            hostStore.listHosts().firstOrNull { it.hostDeviceId == hostId }?.hostName ?: "Windows PC"
        },
        onDiagnosticLog = ::appendDiagnosticLog
    )

    override val findPhoneStatus: StateFlow<FindPhoneUiState>
        get() = findPhoneManager.uiState

    private fun activeTrustedCallsPeer(): com.nexus.android.protocol.CallsPeer? =
        wsClient.activeCallsPeer()?.takeIf { peer ->
            hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
        }

    private val callsManager: com.nexus.android.calls.CallsManager = com.nexus.android.calls.CallsManager(
        gateway = com.nexus.android.calls.AndroidCallsPlatformGateway(context),
        activePeer = ::activeTrustedCallsPeer,
        sendSerializedEnvelope = { peer, rawJson ->
            wsClient.withCallsPeer(peer) {
                wsClient.sendSerializedEnvelope(peer.id, peer.session, rawJson)
            } == true
        },
        isEnabledForHost = { hostId -> autoConnectPrefs.isCallsEnabledForHost(hostId) },
        onDiagnosticLog = ::appendDiagnosticLog
    )

    override val callsStatus: StateFlow<com.nexus.android.calls.CallsUiState>
        get() = callsManager.uiState

    private val crossControlAuthStore = com.nexus.android.crosscontrol.CrossControlAuthorizationStore(appContext)

    fun activeCrossControlPeer(): com.nexus.android.crosscontrol.CrossControlPeer? =
        wsClient.activeCrossControlPeer()?.takeIf { peer ->
            hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
        }

    fun crossControlHostName(): String? = activeCrossControlPeer()?.let { peer ->
        hostStore.listHosts().firstOrNull { it.hostDeviceId == peer.id }?.hostName
    }

    fun isCrossControlAuthorized(hostDeviceId: String): Boolean =
        crossControlAuthStore.isAuthorized(hostDeviceId)

    fun setCrossControlAuthorized(hostDeviceId: String, authorized: Boolean) {
        crossControlAuthStore.setAuthorized(hostDeviceId, authorized)
        com.nexus.android.crosscontrol.CrossControlAccessibilityService.updateAuthorizedState(authorized)
        if (!authorized) {
            com.nexus.android.crosscontrol.CrossControlAccessibilityService.stop("authorization_revoked")
        }
    }

    fun sendCrossControlMessage(
        peer: com.nexus.android.crosscontrol.CrossControlPeer,
        type: String,
        payload: kotlinx.serialization.json.JsonObject
    ): Boolean {
        if (activeCrossControlPeer() != peer) return false
        val env = com.nexus.android.protocol.ProtocolEnvelope(
            v = 1,
            type = type,
            id = java.util.UUID.randomUUID().toString(),
            timestampUtc = java.time.Instant.now().toString(),
            payload = payload
        )
        val raw = com.nexus.android.protocol.ProtocolJson.json.encodeToString(env)
        return wsClient.sendSerializedEnvelope(peer.id, peer.generation, raw)
    }

    private fun activeTrustedPcRemotePeer(): com.nexus.android.protocol.PcRemotePeer? =
        wsClient.activePcRemotePeer()?.takeIf { peer ->
            hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
        }

    private val pcRemoteController: PcRemoteController = PcRemoteController(
        activePeer = ::activeTrustedPcRemotePeer,
        sendSerializedEnvelope = { peer, rawJson ->
            wsClient.withPcRemotePeer(peer) {
                wsClient.sendSerializedEnvelope(peer.id, peer.session, rawJson)
            } == true
        },
        hostDisplayName = { hostId ->
            hostStore.listHosts().firstOrNull { it.hostDeviceId == hostId }?.hostName ?: "Windows PC"
        },
        onDiagnosticLog = ::appendDiagnosticLog
    )

    override val pcRemoteState: StateFlow<PcRemoteUiState>
        get() = pcRemoteController.uiState

    override fun pcRemoteController(): PcRemoteController = pcRemoteController

    override val audioBridgeState: StateFlow<com.nexus.android.audio.AudioBridgeUiState>
        get() = com.nexus.android.audio.AudioBridgeController.uiState

    override val screenMirrorState: StateFlow<ScreenMirrorUiState>
        get() = ScreenMirrorController.uiState

    private val pcDisplayController: PcDisplayController = PcDisplayController(object : PcDisplayTransportBridge {
        override fun activeHostName(): String? = wsClient.activeHostName()
        override fun activeEndpointUrl(): String? = wsClient.activeEndpointUrl()
        override fun activePinnedClient(): okhttp3.OkHttpClient? = wsClient.activePinnedOkHttpClient()
        override fun sendControlMessage(type: String, payload: kotlinx.serialization.json.JsonElement): Boolean =
            wsClient.sendControlJson(type, payload)
    })

    override val pcDisplayState: StateFlow<PcDisplayUiState>
        get() = pcDisplayController.uiState

    override fun pcDisplayController(): PcDisplayController = pcDisplayController

    private fun activeTrustedClipboardPeer(): ClipboardPeer? = wsClient.activeClipboardPeer()?.takeIf { peer ->
        hostStore.listHosts().any { it.hostDeviceId == peer.id && it.revokedAtUtc == null }
    }

    private val clipboardSyncManager: ClipboardSyncManager = ClipboardSyncManager(
        localDeviceId = { identity.deviceId },
        activePeer = ::activeTrustedClipboardPeer,
        sendControlJson = { peer, type, payload ->
            wsClient.withClipboardPeer(peer) { wsClient.sendControlJson(type, payload, peer.id) } == true
        },
        isClipboardSyncEnabledForHost = { hostId -> autoConnectPrefs.isClipboardSyncEnabledForHost(hostId) },
        isAutoSendEnabledForHost = { hostId -> autoConnectPrefs.isClipboardAutoSendEnabledForHost(hostId) },
        isAutoReceiveEnabledForHost = { hostId -> autoConnectPrefs.isClipboardAutoReceiveEnabledForHost(hostId) },
        applyLocalClipboard = ::writeClipboard,
        scope = containerScope,
        onDiagnosticLog = ::appendDiagnosticLog
    )

    private val clipboardCoordinator: ClipboardCoordinator = ClipboardCoordinator(
        provider = AndroidClipboardProvider(context, ::onLocalClipboardChanged),
        manager = clipboardSyncManager,
        activePeer = ::activeTrustedClipboardPeer,
        syncEnabled = autoConnectPrefs::isClipboardSyncEnabledForHost,
        autoSend = autoConnectPrefs::isClipboardAutoSendEnabledForHost,
        autoReceive = autoConnectPrefs::isClipboardAutoReceiveEnabledForHost,
        onDiagnosticLog = ::appendDiagnosticLog
    )

    private fun onLocalClipboardChanged() {
        clipboardCoordinator.onLocalClipboardChanged()
    }

    private fun writeClipboard(peer: ClipboardPeer, text: String, htmlText: String?): ClipboardWriteResult {
        val result = wsClient.withClipboardPeer(peer) { clipboardCoordinator.write(text, htmlText) } ?: ClipboardWriteResult.CANCELED
        if (result == ClipboardWriteResult.APPLIED) {
            clipboardHistoryStore.addIfEnabled(text, "Received", peer.id, isSensitive = false, htmlText = htmlText)
        }
        return result
    }

    override val clipboardStatus: StateFlow<ClipboardSyncSnapshot>
        get() = clipboardSyncManager.statusFlow

    private val clipboardMediaCache = com.nexus.android.clipboard.ClipboardMediaCache(context).also {
        it.prune()
    }
    private val clipboardHistoryStore = com.nexus.android.clipboard.EncryptedClipboardHistoryStore(context).also {
        it.setEnabled(autoConnectPrefs.isClipboardHistoryEnabled)
    }

    @Volatile
    private var fileTransferManagerReady = false

    private fun hasActiveFileTransfer(): Boolean {
        if (!fileTransferManagerReady) return false
        return fileTransferManager.transfersFlow.value.any { item ->
            item.state == com.nexus.android.protocol.FileTransferState.Queued ||
                item.state == com.nexus.android.protocol.FileTransferState.Offered ||
                item.state == com.nexus.android.protocol.FileTransferState.Accepted ||
                item.state == com.nexus.android.protocol.FileTransferState.Transferring ||
                item.state == com.nexus.android.protocol.FileTransferState.Verifying ||
                item.state == com.nexus.android.protocol.FileTransferState.Recovering
        }
    }

    private val fileTransferManager: FileTransferManager = FileTransferManager(
        localDeviceId = { identity.deviceId },
        activeConnectionInfo = { wsClient.activeTransferConnection() },
        sendControlJson = { type, payload -> wsClient.sendControlJson(type, payload) },
        environment = AndroidFileTransferEnvironment(context, clipboardMediaCache),
        sendOfferToPeer = { peer, payload -> wsClient.sendControlJson(com.nexus.android.protocol.MessageTypes.FILE_OFFER, payload, peer) },
        onStatusLog = { msg -> appendDiagnosticLog(msg) },
        autoAcceptTrustedFiles = {
            val hostId = wsClient.activeTransferConnection()?.third
            hostId != null && autoConnectPrefs.isAutoAcceptEnabledForHost(hostId)
        },
        historyStore = AndroidTransferHistoryStore(context),
        peerDisplayName = { hostId ->
            hostStore.listHosts().firstOrNull { it.hostDeviceId == hostId }?.hostName ?: "Windows"
        },
        checkpointStore = TransferCheckpointStore(java.io.File(context.filesDir, "transfer-checkpoints.json")),
        isClipboardAutoReceiveEnabled = { hostId ->
            autoConnectPrefs.isClipboardSyncEnabledForHost(hostId) &&
                autoConnectPrefs.isClipboardAutoReceiveEnabledForHost(hostId)
        },
        onClipboardImageReceived = { snap ->
            handleReceivedClipboardImage(snap)
        }
    ).also { fileTransferManagerReady = true }

    private fun handleReceivedClipboardImage(snap: FileTransferSnapshot) {
        val path = snap.savedLocation ?: return
        val file = java.io.File(path)
        if (!file.exists() || !file.isFile || file.length() <= 0L) return
        clipboardMediaCache.markActive(file, snap.mimeType)
        val res = clipboardCoordinator.writeImageFile(file)
        appendDiagnosticLog("[Clipboard] Applied cached image transferId=${snap.transferId} result=$res.")
        clipboardSyncManager.reportImageApplied(res == com.nexus.android.clipboard.ClipboardWriteResult.APPLIED)
    }

    override fun saveActiveClipboardImageToGallery(): Pair<Boolean, String> {
        val result = clipboardMediaCache.saveActiveToGallery()
        clipboardSyncManager.reportStatus(result.second)
        return result
    }

    override val fileTransfers: StateFlow<List<FileTransferSnapshot>>
        get() = fileTransferManager.transfersFlow

    override val batchProgress: StateFlow<BatchProgressSnapshot>
        get() = fileTransferManager.batchProgressFlow

    override val transferHistory: StateFlow<List<TransferHistoryEntry>>
        get() = fileTransferManager.historyFlow

    private val nsdDiscovery: NsdDiscoveryManager = NsdDiscoveryManager(
        context = context,
        onStatusLog = { msg -> appendDiagnosticLog(msg) },
        onNetworkAvailable = {
            val prefId = autoConnectPrefs.preferredHostDeviceId
            val discovered = if (prefId != null) {
                nsdDiscoveryHostsFor(prefId)
            } else emptyList()
            wsClient.onNetworkAvailable(discovered)
        },
        onNetworkLost = { wsClient.onNetworkLost() },
        onTerminalDiscoveryFailure = { err ->
            appendDiagnosticLog("Discovery listener failed: $err")
        }
    )

    private val connectivityTarget = object : ConnectivityTarget {
        override val currentConnectionState: ConnectionState
            get() = wsClient.sessionSnapshot.value.state

        override val isTerminalSecurityFailure: Boolean
            get() = wsClient.isTerminalSecurityFailure

        override val isHostIntentionallyStopped: Boolean
            get() = wsClient.isHostIntentionallyStopped

        override val isCompanionWakeupVerified: Boolean
            get() = companionObservingActive &&
                autoConnectPrefs.isCompanionWakeupValid(System.currentTimeMillis()) &&
                companionManager.hasAssociation(
                    autoConnectPrefs.companionAssociationId,
                    autoConnectPrefs.companionAssociatedMac
                ) &&
                companionManager.isBluetoothEnabled()

        override val companionAssociatedHostId: String?
            get() = autoConnectPrefs.companionAssociatedHostId

        override val isAutoConnectEnabled: Boolean
            get() = autoConnectPrefs.isAutoConnectEnabled

        override val preferredHostDeviceId: String?
            get() = autoConnectPrefs.preferredHostDeviceId

        override val isManualDisconnectActive: Boolean
            get() = autoConnectPrefs.isManualDisconnectActive

        override fun setManualDisconnectActive(active: Boolean) {
            autoConnectPrefs.isManualDisconnectActive = active
        }

        override val isRemoteDisconnectActive: Boolean
            get() = remoteDisconnectSuppressed

        override fun setRemoteDisconnectActive(active: Boolean) {
            remoteDisconnectSuppressed = active
        }

        override fun setTransportConnectivityActive(active: Boolean) {
            wsClient.setConnectivityActive(active)
        }

        override fun disconnectTransport(userInitiated: Boolean) {
            wsClient.disconnect(userInitiated = userInitiated)
        }

        override fun disconnectTransport(reason: DisconnectReason) {
            wsClient.disconnect(reason)
        }

        override fun attemptPreferredAutoConnect() {
            val prefId = autoConnectPrefs.preferredHostDeviceId ?: return
            attemptAutoConnectToHost(prefId)
        }

        override fun attemptAutoConnectToHost(hostDeviceId: String) {
            val host = runCatching { hostStore.listHosts() }.getOrNull()
                ?.firstOrNull { it.hostDeviceId == hostDeviceId && it.revokedAtUtc == null } ?: return
            val discovered = nsdDiscoveryHostsFor(hostDeviceId)
            wsClient.connectToPairedHost(host, discovered, enableAutoReconnect = true)
        }

        override fun startDiscovery() = nsdDiscovery.start()

        override fun startPassiveDiscovery() = nsdDiscovery.startPassive()

        override fun stopDiscovery() = nsdDiscovery.stop()

        override fun startBackgroundService(): Boolean {
            val intent = Intent(context, NexusConnectionService::class.java).apply {
                action = NexusConnectionService.ACTION_START
            }
            return runCatching {
                ContextCompat.startForegroundService(context, intent)
                true
            }.onFailure { err ->
                appendDiagnosticLog("Could not start background service: ${err.message ?: "Restricted"}")
            }.getOrDefault(false)
        }

        override fun stopBackgroundService() {
            runCatching {
                context.stopService(Intent(context, NexusConnectionService::class.java))
            }
        }
    }

    private val coordinator = ConnectionLifecycleCoordinator(
        target = connectivityTarget,
        initialBackgroundEnabled = autoConnectPrefs.isBackgroundConnectivityEnabled
    )

    init {
        ScreenMirrorController.attachTransportBridge(object : ScreenMirrorTransportBridge {
            override fun activeHostName(): String? = wsClient.activeHostName()
            override fun activeEndpointUrl(): String? = wsClient.activeEndpointUrl()
            override fun activePinnedClient(): okhttp3.OkHttpClient? = wsClient.activePinnedOkHttpClient()
            override fun sendControlMessage(type: String, payload: kotlinx.serialization.json.JsonElement): Boolean =
                wsClient.sendControlJson(type, payload)
        })
        containerScope.launch {
            val notices = com.nexus.android.service.TransferNotifications(context)
            fileTransferManager.transfersFlow.collect { items ->
                notices.update(items)
                kotlinx.coroutines.delay(750)
            }
        }
        containerScope.launch {
            wsClient.sessionSnapshot.collect { snap ->
                if (snap.state == ConnectionState.PairedReady &&
                    AutoConnectPrefs.shouldInvalidateVerificationOnLanConnect(
                        isVerified = autoConnectPrefs.isCompanionWakeupVerified,
                        lastDisappearedAtMs = autoConnectPrefs.companionLastDisappearedAtMs,
                        lastAppearedAtMs = autoConnectPrefs.companionLastPresenceAtMs
                    )
                ) {
                    autoConnectPrefs.invalidateCompanionWakeupVerification()
                    appendDiagnosticLog("LAN reconnected after BLE disappeared without BLE appeared event; re-arming LAN fallback.")
                    coordinator.onCompanionUnavailable()
                }
                fileTransferManager.onAuthenticatedPeerChanged(wsClient.activeTransferConnection()?.third)
                notificationMirrorManager.onSessionChanged(activeTrustedNotificationPeer())
                deviceInfoReporter.onSessionChanged(activeTrustedTelemetryPeer())
                mediaControlsManager.onSessionChanged(activeTrustedMediaPeer())
                deviceControlsManager.onSessionChanged(activeTrustedDeviceControlsPeer())
                findPhoneManager.onSessionChanged(activeTrustedFindPhonePeer())
                callsManager.onSessionChanged(activeTrustedCallsPeer())
                pcRemoteController.onSessionChanged(activeTrustedPcRemotePeer())
                val connected = snap.state == ConnectionState.PairedReady
                if (!connected) {
                    phoneGalleryManager.disconnect()
                    pcStorageBrowserManager.disconnect()
                    ScreenMirrorController.onHostDisconnected(context)
                }
                pcDisplayController.onConnectionChanged(connected)
                webcamController.onHostConnectionChanged(
                    if (snap.state == ConnectionState.PairedReady) wsClient.activeHostName() else null
                )
                clipboardCoordinator.refresh()
                coordinator.onConnectionStateChanged(snap.state)
            }
        }
        containerScope.launch {
            nsdDiscovery.hosts.collect { hosts ->
                hosts.forEach { h ->
                    val id = h.hostDeviceId
                    if (!id.isNullOrBlank() && h.endpoints.isNotEmpty()) {
                        wsClient.refreshDiscoveredEndpoints(id, h.endpoints)
                    }
                }
                val snapshots = hosts.mapNotNull { h ->
                    h.hostDeviceId?.let { DiscoveredHostSnapshot(it, h.instanceId) }
                }
                coordinator.onDiscoveredHostsUpdated(snapshots)
            }
        }
        refreshSafetyNetJobSchedule()
        refreshCompanionPresenceObservation()
        registerBluetoothStateReceiver()
    }

    private fun refreshSafetyNetJobSchedule() {
        if (autoConnectPrefs.isBackgroundConnectivityEnabled && autoConnectPrefs.isAutoConnectEnabled) {
            NexusSafetyNetJobService.schedule(context)
        } else {
            NexusSafetyNetJobService.cancel(context)
        }
    }

    fun onSafetyNetJobTriggered() {
        if (!autoConnectPrefs.isBackgroundConnectivityEnabled ||
            !autoConnectPrefs.isAutoConnectEnabled ||
            autoConnectPrefs.isManualDisconnectActive ||
            remoteDisconnectSuppressed
        ) {
            return
        }
        val now = System.currentTimeMillis()
        if (autoConnectPrefs.isCompanionWakeupVerified &&
            (!autoConnectPrefs.isCompanionWakeupValid(now) ||
                !companionManager.hasAssociation(
                    autoConnectPrefs.companionAssociationId,
                    autoConnectPrefs.companionAssociatedMac
                ) ||
                !companionManager.isBluetoothEnabled())
        ) {
            autoConnectPrefs.invalidateCompanionWakeupVerification()
            companionObservingActive = false
            appendDiagnosticLog("Safety-net job: companion verification expired or unavailable; re-arming LAN fallback.")
            coordinator.onCompanionUnavailable()
        }
    }

    private fun registerBluetoothStateReceiver() {
        val receiver = object : BroadcastReceiver() {
            override fun onReceive(ctx: Context?, intent: Intent?) {
                if (intent?.action != BluetoothAdapter.ACTION_STATE_CHANGED) return
                val btState = intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, BluetoothAdapter.ERROR)
                if (btState == BluetoothAdapter.STATE_OFF || btState == BluetoothAdapter.STATE_TURNING_OFF) {
                    autoConnectPrefs.invalidateCompanionWakeupVerification()
                    val wasObserving = companionObservingActive
                    refreshCompanionPresenceObservation()
                    if (wasObserving) {
                        appendDiagnosticLog("Bluetooth disabled; restoring LAN fallback.")
                        coordinator.onCompanionUnavailable()
                    }
                } else if (btState == BluetoothAdapter.STATE_ON) {
                    refreshCompanionPresenceObservation()
                    if (companionObservingActive) {
                        appendDiagnosticLog("Bluetooth enabled; companion presence observation active.")
                    }
                }
            }
        }
        runCatching {
            ContextCompat.registerReceiver(
                context,
                receiver,
                IntentFilter(BluetoothAdapter.ACTION_STATE_CHANGED),
                ContextCompat.RECEIVER_NOT_EXPORTED
            )
        }
    }

    private fun refreshCompanionPresenceObservation() {
        val shouldObserve = Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            autoConnectPrefs.isBackgroundConnectivityEnabled &&
            autoConnectPrefs.isAutoConnectEnabled &&
            autoConnectPrefs.isCompanionPresenceEnabled &&
            !autoConnectPrefs.isManualDisconnectActive &&
            companionManager.hasAssociation(
                autoConnectPrefs.companionAssociationId,
                autoConnectPrefs.companionAssociatedMac
            ) &&
            companionManager.isBluetoothEnabled()

        if (shouldObserve) {
            val res = companionManager.startObservingPresence(
                autoConnectPrefs.companionAssociationId,
                autoConnectPrefs.companionAssociatedMac
            )
            companionObservingActive = res.success
            lastCompanionPresenceError = if (res.success) null else res.diagnostic
            if (!res.success) {
                appendDiagnosticLog("Companion observation fallback: ${res.diagnostic}")
            }
        } else {
            if (companionObservingActive) {
                val stopRes = companionManager.stopObservingPresence(
                    autoConnectPrefs.companionAssociationId,
                    autoConnectPrefs.companionAssociatedMac
                )
                appendDiagnosticLog(stopRes.diagnostic)
            }
            companionObservingActive = false
        }
    }

    private fun nsdDiscoveryHostsFor(hostDeviceId: String): List<String> =
        nsdDiscovery.hosts.value.firstOrNull { it.hostDeviceId == hostDeviceId }?.endpoints ?: emptyList()

    override val localDeviceId: String
        get() = identity.deviceId

    override val localDeviceName: String
        get() = Build.MODEL ?: "Android"

    override val sessionSnapshot: StateFlow<SessionSnapshot>
        get() = wsClient.sessionSnapshot

    override val discoveredHosts: StateFlow<List<DiscoveredHost>>
        get() = nsdDiscovery.hosts

    override val isDiscovering: StateFlow<Boolean>
        get() = nsdDiscovery.isDiscovering

    override val coordinatorStatus: StateFlow<CoordinatorStatus>
        get() = coordinator.status

    override var isAutoConnectEnabled: Boolean
        get() = autoConnectPrefs.isAutoConnectEnabled
        set(value) { autoConnectPrefs.isAutoConnectEnabled = value }

    override val isBackgroundConnectivityEnabled: Boolean
        get() = autoConnectPrefs.isBackgroundConnectivityEnabled

    val isTerminalSecurityFailure: Boolean
        get() = wsClient.isTerminalSecurityFailure

    override val isStartOnBootEnabled: Boolean
        get() = autoConnectPrefs.isStartOnBootEnabled

    override val isCompanionPresenceEnabled: Boolean
        get() = autoConnectPrefs.isCompanionPresenceEnabled

    override val isCompanionSupported: Boolean
        get() = companionManager.isSupported()

    override val isCompanionAssociated: Boolean
        get() = companionManager.hasAssociation(
            autoConnectPrefs.companionAssociationId,
            autoConnectPrefs.companionAssociatedMac
        )

    override val isCompanionObserving: Boolean
        get() = companionObservingActive && isCompanionAssociated && companionManager.isBluetoothEnabled()

    override val isCompanionWakeupVerified: Boolean
        get() = isCompanionObserving &&
            autoConnectPrefs.isCompanionWakeupValid(System.currentTimeMillis()) &&
            autoConnectPrefs.companionAssociatedHostId == autoConnectPrefs.preferredHostDeviceId

    override val companionStandbyState: CompanionStandbyState
        get() = when {
            !isCompanionSupported -> CompanionStandbyState.UNSUPPORTED
            !isBluetoothEnabled -> CompanionStandbyState.BLUETOOTH_DISABLED
            !isCompanionAssociated -> CompanionStandbyState.NOT_ASSOCIATED
            !isCompanionObserving -> CompanionStandbyState.ASSOCIATED_UNREGISTERED
            !isCompanionWakeupVerified -> CompanionStandbyState.OBSERVATION_REGISTERED_UNVERIFIED
            else -> CompanionStandbyState.WAKEUP_VERIFIED
        }

    override val isBluetoothEnabled: Boolean
        get() = companionManager.isBluetoothEnabled()

    override var preferredHostDeviceId: String?
        get() = autoConnectPrefs.preferredHostDeviceId
        set(value) {
            autoConnectPrefs.preferredHostDeviceId = value
            refreshCompanionPresenceObservation()
            coordinator.onAutoConnectPreferencesChanged()
        }

    override var isManualDisconnectActive: Boolean
        get() = autoConnectPrefs.isManualDisconnectActive
        set(value) { autoConnectPrefs.isManualDisconnectActive = value }

    override val manualDisconnectFlow: StateFlow<Boolean>
        get() = autoConnectPrefs.manualDisconnectFlow

    override var userClearedPreferredHost: Boolean
        get() = autoConnectPrefs.userClearedPreferredHost
        set(value) { autoConnectPrefs.userClearedPreferredHost = value }

    override var isOnboardingDismissed: Boolean
        get() = autoConnectPrefs.isOnboardingDismissed
        set(value) { autoConnectPrefs.isOnboardingDismissed = value }

    override var themeMode: ThemeMode
        get() = autoConnectPrefs.themeMode
        set(value) { autoConnectPrefs.themeMode = value }

    override var isDoodlePatternEnabled: Boolean
        get() = autoConnectPrefs.isDoodlePatternEnabled
        set(value) { autoConnectPrefs.isDoodlePatternEnabled = value }

    override var isDoodleInteractiveEnabled: Boolean
        get() = autoConnectPrefs.isDoodleInteractiveEnabled
        set(value) { autoConnectPrefs.isDoodleInteractiveEnabled = value }

    override var isReducedMotionEnabled: Boolean
        get() = autoConnectPrefs.isReducedMotionEnabled
        set(value) { autoConnectPrefs.isReducedMotionEnabled = value }

    override fun listTrustedHosts(): List<PairedHostRecord> = hostStore.listHosts()

    override fun removeTrustedHost(hostDeviceId: String) {
        if (autoConnectPrefs.companionAssociatedHostId == hostDeviceId) {
            removeCompanionAssociation()
        }
        clipboardCoordinator.refresh { hostStore.removeHost(hostDeviceId) }
        notificationMirrorManager.onSessionChanged(activeTrustedNotificationPeer())
        notificationMirrorManager.refreshEnvironmentAndSettings()
        deviceInfoReporter.onSessionChanged(activeTrustedTelemetryPeer())
        mediaControlsManager.onSessionChanged(activeTrustedMediaPeer())
        deviceControlsManager.onSessionChanged(activeTrustedDeviceControlsPeer())
    }

    override fun clearPrefsForHost(hostDeviceId: String) {
        autoConnectPrefs.clearForHost(hostDeviceId)
        notificationMirrorManager.refreshEnvironmentAndSettings()
        deviceInfoReporter.refreshSharingPreference()
        mediaControlsManager.refreshEnvironmentAndSettings()
        deviceControlsManager.refreshEnvironmentAndSettings()
    }

    override fun setForeground(foreground: Boolean) {
        clipboardCoordinator.setForeground(foreground)
        if (foreground) {
            clipboardMediaCache.prune()
            notificationMirrorManager.refreshEnvironmentAndSettings()
            mediaControlsManager.refreshEnvironmentAndSettings(forceSessionResync = true)
            deviceControlsManager.refreshEnvironmentAndSettings(forceStateResync = true)
        }
        coordinator.onUiVisibilityChanged(foreground)
    }

    override fun startDiscovery() = nsdDiscovery.start()

    override fun stopDiscovery() = nsdDiscovery.stop()

    override fun setExplicitDiscoveryRequested(requested: Boolean) =
        coordinator.setExplicitDiscoveryRequested(requested)

    override fun refreshDiscovery() {
        coordinator.setExplicitDiscoveryRequested(true)
        nsdDiscovery.refresh()
    }

    override fun setBackgroundConnectivityEnabled(enabled: Boolean) {
        autoConnectPrefs.isBackgroundConnectivityEnabled = enabled
        refreshSafetyNetJobSchedule()
        refreshCompanionPresenceObservation()
        coordinator.setBackgroundEnabled(enabled)
    }

    override fun setStartOnBootEnabled(enabled: Boolean) {
        autoConnectPrefs.isStartOnBootEnabled = enabled
    }

    override fun setCompanionPresenceEnabled(enabled: Boolean) {
        autoConnectPrefs.isCompanionPresenceEnabled = enabled
        refreshCompanionPresenceObservation()
    }

    override fun requestAutoConnectEvaluation() {
        refreshCompanionPresenceObservation()
        coordinator.onAutoConnectPreferencesChanged()
    }

    override fun requestCompanionAssociation(
        hostDeviceId: String,
        onIntentSenderReady: (android.content.IntentSender) -> Unit,
        onUnavailable: (String) -> Unit
    ) {
        if (!companionManager.isBluetoothEnabled()) {
            onUnavailable("Bluetooth is disabled. Enable Bluetooth to associate a companion PC.")
            return
        }
        if (!companionManager.hasBluetoothScanPermission()) {
            onUnavailable("Bluetooth scan permission is required for companion association.")
            return
        }
        pendingAssociationHostId = hostDeviceId
        companionManager.requestAssociation(
            hostDeviceId = hostDeviceId,
            onIntentSenderReady = onIntentSenderReady,
            onUnavailable = { err ->
                pendingAssociationHostId = null
                appendDiagnosticLog("Companion association unavailable: $err")
                onUnavailable(err)
            }
        )
    }

    override fun onCompanionAssociationCompleted(associationId: Int?, macAddress: String?) {
        val hostId = pendingAssociationHostId
        pendingAssociationHostId = null
        if (hostId == null) {
            appendDiagnosticLog("Companion association completed without an active pending host.")
            return
        }
        if (associationId == null && macAddress == null) {
            appendDiagnosticLog("Companion association returned no association metadata; keeping LAN foreground fallback active.")
            return
        }

        autoConnectPrefs.companionAssociatedHostId = hostId
        autoConnectPrefs.companionAssociationId = associationId ?: -1
        autoConnectPrefs.companionAssociatedMac = macAddress
        autoConnectPrefs.isCompanionWakeupVerified = false
        autoConnectPrefs.isCompanionPresenceEnabled = true

        val res = companionManager.startObservingPresence(associationId ?: -1, macAddress)
        companionObservingActive = res.success
        lastCompanionPresenceError = if (res.success) null else res.diagnostic
        appendDiagnosticLog("Companion association bound to $hostId: ${res.diagnostic}")
        coordinator.onAutoConnectPreferencesChanged()
    }

    override fun removeCompanionAssociation() {
        companionObservingActive = false
        val disassociateResult = runCatching {
            companionManager.disassociate(
                autoConnectPrefs.companionAssociationId,
                autoConnectPrefs.companionAssociatedMac
            )
        }
        if (disassociateResult.isFailure) {
            val err = disassociateResult.exceptionOrNull()?.message ?: "unknown error"
            lastCompanionPresenceError = "Companion disassociate failed: $err"
            appendDiagnosticLog("Companion disassociate warning: $err")
        }
        autoConnectPrefs.clearCompanionAssociation()
        autoConnectPrefs.isCompanionPresenceEnabled = false
        appendDiagnosticLog("Companion association removed; using LAN fallback.")
        coordinator.onCompanionUnavailable()
    }

    override fun setAutoReconnectEnabled(enabled: Boolean) = wsClient.setAutoReconnectEnabled(enabled)

    override fun startPairing(qr: QrPairingPayload) {
        coordinator.onExplicitConnectRequested()
        wsClient.startPairing(qr)
    }

    override fun connectToPairedHost(
        host: PairedHostRecord,
        discoveredEndpoints: List<String>,
        enableAutoReconnect: Boolean
    ) {
        coordinator.onExplicitConnectRequested()
        wsClient.connectToPairedHost(host, discoveredEndpoints, enableAutoReconnect, isExplicitUser = true)
    }

    override fun disconnect(userInitiated: Boolean) {
        if (userInitiated) {
            autoConnectPrefs.isManualDisconnectActive = true
            coordinator.onExplicitDisconnectRequested()
        } else {
            wsClient.disconnect(userInitiated = false)
        }
    }

    override fun onHostForgotten(hostDeviceId: String) = wsClient.onHostForgotten(hostDeviceId)

    override fun sendChatMessage(text: String): Boolean = wsClient.sendChatMessage(text)

    override fun sendPing(): Boolean = wsClient.sendPing()

    override fun offerFile(uriString: String): Boolean = fileTransferManager.offerFile(uriString)

    fun enqueueExternalShare(peer: String, sources: List<String>): Int {
        if (hostStore.listHosts().none { it.hostDeviceId == peer && it.revokedAtUtc == null }) return 0
        return fileTransferManager.enqueueOutgoingFiles(sources, expectedPeer = peer)
    }

    override fun enqueueFiles(uriStrings: List<String>): Int = fileTransferManager.enqueueOutgoingFiles(uriStrings)

    override fun enqueueFolderTreeUri(treeUriString: String): Int {
        val treeUri = runCatching { android.net.Uri.parse(treeUriString) }.getOrNull() ?: return 0
        runCatching {
            context.contentResolver.takePersistableUriPermission(
                treeUri,
                android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION
            )
        }
        val entries = collectSafFolderEntries(treeUri)
        if (entries.isEmpty()) return 0
        return fileTransferManager.enqueueOutgoingEntries(entries)
    }

    private fun collectSafFolderEntries(treeUri: android.net.Uri): List<OutgoingEntry> {
        val rootDocId = android.provider.DocumentsContract.getTreeDocumentId(treeUri) ?: return emptyList()
        val rootDocUri = android.provider.DocumentsContract.buildDocumentUriUsingTree(treeUri, rootDocId)
        var rootName = "folder"
        context.contentResolver.query(
            rootDocUri,
            arrayOf(android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME),
            null, null, null
        )?.use { c ->
            if (c.moveToFirst()) {
                val idx = c.getColumnIndex(android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME)
                if (idx >= 0) rootName = com.nexus.android.protocol.FileNameSanitizer.sanitize(c.getString(idx))
            }
        }

        val out = mutableListOf<OutgoingEntry>()
        val stack = ArrayDeque<Pair<String, String>>()
        stack.addLast(rootDocId to rootName)

        val projection = arrayOf(
            android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID,
            android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME,
            android.provider.DocumentsContract.Document.COLUMN_MIME_TYPE
        )
        while (stack.isNotEmpty()) {
            val (docId, relPrefix) = stack.removeLast()
            val childrenUri = android.provider.DocumentsContract.buildChildDocumentsUriUsingTree(treeUri, docId)
            var childCount = 0
            context.contentResolver.query(childrenUri, projection, null, null, null)?.use { cursor ->
                val idIdx = cursor.getColumnIndex(android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID)
                val nameIdx = cursor.getColumnIndex(android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME)
                val mimeIdx = cursor.getColumnIndex(android.provider.DocumentsContract.Document.COLUMN_MIME_TYPE)
                while (cursor.moveToNext()) {
                    childCount++
                    val cId = if (idIdx >= 0) cursor.getString(idIdx) else continue
                    val cName = com.nexus.android.protocol.FileNameSanitizer.sanitize(if (nameIdx >= 0) cursor.getString(nameIdx) else "item")
                    val cMime = if (mimeIdx >= 0) cursor.getString(mimeIdx) else null
                    val cRel = "$relPrefix/$cName"
                    if (com.nexus.android.protocol.FileNameSanitizer.sanitizeRelativePath(cRel) == null) continue
                    if (cMime == android.provider.DocumentsContract.Document.MIME_TYPE_DIR) {
                        stack.addLast(cId to cRel)
                    } else {
                        val fileUri = android.provider.DocumentsContract.buildDocumentUriUsingTree(treeUri, cId)
                        out.add(OutgoingEntry(fileUri.toString(), cRel, isDirectory = false))
                    }
                }
            }
            if (childCount == 0 && com.nexus.android.protocol.FileNameSanitizer.sanitizeRelativePath(relPrefix) != null) {
                out.add(OutgoingEntry(null, relPrefix, isDirectory = true))
            }
        }
        return out
    }

    override fun acceptFileTransfer(transferId: String): Boolean = fileTransferManager.acceptIncoming(transferId)

    override fun rejectFileTransfer(transferId: String): Boolean = fileTransferManager.rejectIncoming(transferId)

    override fun cancelFileTransfer(transferId: String) = fileTransferManager.cancelTransfer(transferId)

    override fun removeQueuedTransfer(transferId: String): Boolean = fileTransferManager.removeQueuedTransfer(transferId)

    override fun retryTransfer(transferId: String): Boolean = fileTransferManager.retryTransfer(transferId)

    override fun pauseTransfer(transferId: String): Boolean = fileTransferManager.pauseTransfer(transferId)

    override fun resumeTransfer(transferId: String): Boolean = fileTransferManager.resumeTransfer(transferId)

    override fun cancelAllTransfers() = fileTransferManager.cancelAllTransfers()

    override fun acceptIncomingBatch(batchId: String) = fileTransferManager.acceptBatch(batchId)

    override fun rejectIncomingBatch(batchId: String) = fileTransferManager.rejectBatch(batchId)

    override fun clearTransferHistory() = fileTransferManager.clearHistory()

    override fun isAutoAcceptEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isAutoAcceptEnabledForHost(hostId)

    override fun setAutoAcceptForHost(hostId: String, enabled: Boolean) =
        autoConnectPrefs.setAutoAcceptForHost(hostId, enabled)

    fun setWindowFocus(hasFocus: Boolean) {
        clipboardCoordinator.setWindowFocus(hasFocus)
    }

    override fun isClipboardSyncEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isClipboardSyncEnabledForHost(hostId)

    override fun setClipboardSyncForHost(hostId: String, enabled: Boolean) {
        clipboardCoordinator.refresh {
            autoConnectPrefs.setClipboardSyncForHost(hostId, enabled)
            autoConnectPrefs.setClipboardAutoSendForHost(hostId, enabled)
            autoConnectPrefs.setClipboardAutoReceiveForHost(hostId, enabled)
        }
    }

    override fun isClipboardAutoSendEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isClipboardAutoSendEnabledForHost(hostId)

    override fun setClipboardAutoSendForHost(hostId: String, enabled: Boolean) =
        clipboardCoordinator.refresh { autoConnectPrefs.setClipboardAutoSendForHost(hostId, enabled) }

    override fun isClipboardAutoReceiveEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isClipboardAutoReceiveEnabledForHost(hostId)

    override fun setClipboardAutoReceiveForHost(hostId: String, enabled: Boolean) {
        clipboardCoordinator.refresh { autoConnectPrefs.setClipboardAutoReceiveForHost(hostId, enabled) }
    }

    override fun sendCurrentClipboard(): Pair<Boolean, String> {
        val res = clipboardCoordinator.sendCurrentClipboard()
        if (res.first) {
            val clip = clipboardCoordinator.readCurrentForHistoryIfSafe()
            val peerId = activeTrustedClipboardPeer()?.id ?: "windows"
            if (clip != null && !clip.sensitive && !clip.text.isNullOrEmpty()) {
                clipboardHistoryStore.addIfEnabled(clip.text, "Sent", peerId, isSensitive = false, htmlText = clip.htmlText)
            }
        }
        return res
    }

    fun sendExplicitClipboardText(text: String, htmlText: String? = null): Pair<Boolean, String> {
        val res = clipboardCoordinator.sendExplicitText(text, htmlText)
        if (res.first) {
            val peerId = activeTrustedClipboardPeer()?.id ?: "windows"
            clipboardHistoryStore.addIfEnabled(text, "Sent", peerId, isSensitive = false, htmlText = htmlText)
        }
        return res
    }

    override fun copyPendingReceivedClipboard(): Pair<Boolean, String> =
        clipboardSyncManager.copyPendingReceivedText()

    override fun setClipboardPaused(paused: Boolean) = clipboardSyncManager.setPaused(paused)
    override fun isClipboardHistoryEnabled(): Boolean = autoConnectPrefs.isClipboardHistoryEnabled
    override fun setClipboardHistoryEnabled(enabled: Boolean) {
        autoConnectPrefs.isClipboardHistoryEnabled = enabled
        clipboardHistoryStore.setEnabled(enabled)
    }
    override fun getClipboardHistory(): List<com.nexus.android.clipboard.ClipboardHistoryEntry> =
        clipboardHistoryStore.getEntries()
    override fun copyClipboardHistoryEntry(entry: com.nexus.android.clipboard.ClipboardHistoryEntry): Pair<Boolean, String> {
        val res = clipboardCoordinator.write(entry.text, entry.htmlText)
        val ok = res == com.nexus.android.clipboard.ClipboardWriteResult.APPLIED
        val msg = if (ok) "Copied ${entry.text.length} chars from history." else "Could not copy from history."
        clipboardSyncManager.reportStatus(msg)
        return ok to msg
    }
    override fun deleteClipboardHistoryEntry(id: String): Boolean = clipboardHistoryStore.delete(id)
    override fun clearClipboardHistory() {
        clipboardHistoryStore.clear()
        clipboardSyncManager.reportStatus("Encrypted clipboard history cleared.")
    }

    override fun isNotificationMirrorEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isNotificationMirrorEnabledForHost(hostId)

    override fun setNotificationMirrorForHost(hostId: String, enabled: Boolean) {
        autoConnectPrefs.setNotificationMirrorForHost(hostId, enabled)
        notificationMirrorManager.refreshEnvironmentAndSettings()
    }

    override fun isNotificationMirrorPaused(): Boolean = autoConnectPrefs.isNotificationMirrorPaused

    override fun setNotificationMirrorPaused(paused: Boolean) {
        autoConnectPrefs.isNotificationMirrorPaused = paused
        notificationMirrorManager.refreshEnvironmentAndSettings()
    }

    override fun isNotificationHideContentEnabled(): Boolean = autoConnectPrefs.isNotificationHideContent

    override fun setNotificationHideContent(hide: Boolean) {
        autoConnectPrefs.isNotificationHideContent = hide
        notificationMirrorManager.refreshEnvironmentAndSettings()
    }

    override fun getNotificationAllowedPackages(hostId: String): Set<String> =
        autoConnectPrefs.getNotificationAllowedPackages(hostId)

    override fun setNotificationAllowedPackages(hostId: String, packages: Set<String>) {
        autoConnectPrefs.setNotificationAllowedPackages(hostId, packages)
        notificationMirrorManager.refreshEnvironmentAndSettings()
    }

    override fun getNotificationBlockedPackages(hostId: String): Set<String> =
        autoConnectPrefs.getNotificationBlockedPackages(hostId)

    override fun setNotificationBlockedPackages(hostId: String, packages: Set<String>) {
        autoConnectPrefs.setNotificationBlockedPackages(hostId, packages)
        notificationMirrorManager.refreshEnvironmentAndSettings()
    }

    override fun isNotificationAllowlistMode(hostId: String): Boolean =
        autoConnectPrefs.isNotificationAllowlistMode(hostId)

    override fun setNotificationAllowlistMode(hostId: String, allowlist: Boolean) {
        autoConnectPrefs.setNotificationAllowlistMode(hostId, allowlist)
        notificationMirrorManager.refreshEnvironmentAndSettings()
    }

    override fun dismissPendingNotificationEnableRequest() {
        notificationMirrorManager.dismissPendingEnableRequest()
    }

    override fun refreshNotificationMirrorPermission() {
        notificationMirrorManager.refreshEnvironmentAndSettings()
    }

    override fun listInstalledMirrorableApps(): List<Pair<String, String>> =
        NexusNotificationListenerService.resolveMirrorableInstalledApps(context)

    override fun isDeviceTelemetryEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isDeviceTelemetryEnabledForHost(hostId)

    override fun setDeviceTelemetryForHost(hostId: String, enabled: Boolean) {
        autoConnectPrefs.setDeviceTelemetryEnabledForHost(hostId, enabled)
        deviceInfoReporter.refreshSharingPreference()
    }

    override fun isMediaControlsEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isMediaControlsEnabledForHost(hostId)

    override fun setMediaControlsForHost(hostId: String, enabled: Boolean) {
        autoConnectPrefs.setMediaControlsEnabledForHost(hostId, enabled)
        mediaControlsManager.refreshEnvironmentAndSettings()
    }

    override fun isMediaSharingPaused(): Boolean = autoConnectPrefs.isMediaSharingPaused

    override fun setMediaSharingPaused(paused: Boolean) {
        autoConnectPrefs.isMediaSharingPaused = paused
        mediaControlsManager.refreshEnvironmentAndSettings()
    }

    override fun isMediaHideMetadata(): Boolean = autoConnectPrefs.isMediaHideMetadata

    override fun setMediaHideMetadata(hide: Boolean) {
        autoConnectPrefs.isMediaHideMetadata = hide
        mediaControlsManager.refreshEnvironmentAndSettings()
    }

    override fun refreshMediaControlsPermission() {
        mediaControlsManager.refreshEnvironmentAndSettings(forceSessionResync = true)
    }

    override fun isDeviceControlsEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isDeviceControlsEnabledForHost(hostId)

    override fun setDeviceControlsForHost(hostId: String, enabled: Boolean) {
        autoConnectPrefs.setDeviceControlsEnabledForHost(hostId, enabled)
        deviceControlsManager.refreshEnvironmentAndSettings()
    }

    override fun refreshDeviceControlsPermission() {
        deviceControlsManager.refreshEnvironmentAndSettings(forceStateResync = true)
    }

    override fun isFindPhoneEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isFindPhoneEnabledForHost(hostId)

    override fun setFindPhoneForHost(hostId: String, enabled: Boolean) {
        autoConnectPrefs.setFindPhoneEnabledForHost(hostId, enabled)
        findPhoneManager.onHostSettingChanged(hostId)
    }

    override fun stopFindPhoneAlert() {
        findPhoneManager.stopFromLocalUser()
    }

    override fun isCallsEnabledForHost(hostId: String): Boolean =
        autoConnectPrefs.isCallsEnabledForHost(hostId)

    override fun setCallsEnabledForHost(hostId: String, enabled: Boolean) {
        autoConnectPrefs.setCallsEnabledForHost(hostId, enabled)
        callsManager.refreshEnvironmentAndSettings(forceSync = true)
    }

    override fun refreshCallsPermission() {
        callsManager.refreshEnvironmentAndSettings(forceSync = true)
    }

    override fun appendDiagnosticLog(entry: String) {
        val clean = DiagnosticLogSanitizer.sanitize(entry)
        if (com.nexus.android.BuildConfig.DEBUG) {
            android.util.Log.i("Nexus", clean)
        }
        _diagnosticLogs.update { current -> DiagnosticLogSanitizer.appendBounded(current, clean) }
    }

    override fun clearDiagnosticLogs() {
        _diagnosticLogs.value = emptyList()
    }

    fun preferredHostName(): String? {
        val prefId = autoConnectPrefs.preferredHostDeviceId ?: return null
        return runCatching { hostStore.listHosts() }.getOrNull()
            ?.firstOrNull { it.hostDeviceId == prefId }?.hostName
    }

    fun setShareTransferActive(active: Boolean) = coordinator.setShareTransferActive(active)

    fun onAppForegroundChanged(isForeground: Boolean) {
        ScreenMirrorController.setAppForeground(isForeground)
        coordinator.onUiVisibilityChanged(isForeground)
    }

    fun onServiceStarted(): Long = coordinator.onServiceStarted()

    fun onServiceDestroyedFromSystem(generation: Long?) {
        coordinator.onServiceDestroyed(generation)
    }

    fun onDisconnectRequestedFromNotification() {
        autoConnectPrefs.isManualDisconnectActive = true
        coordinator.onExplicitDisconnectRequested()
    }

    private fun onRemoteExplicitDisconnect(hostName: String?) {
        appendDiagnosticLog("${hostName ?: "Windows host"} disconnected; pausing until host restarts or manual Connect.")
        coordinator.onRemoteExplicitDisconnectRequested()
    }

    fun onCompanionPresenceChanged(appeared: Boolean, associationId: Int? = null, macAddress: String? = null) {
        val now = System.currentTimeMillis()
        val dedupeKey = "${associationId ?: macAddress ?: "unknown"}:$appeared"
        synchronized(this) {
            if (dedupeKey == lastPresenceEventKey && (now - lastPresenceEventAtMs) in 0..500L) {
                return
            }
            lastPresenceEventKey = dedupeKey
            lastPresenceEventAtMs = now
        }

        val storedId = autoConnectPrefs.companionAssociationId
        val storedMac = autoConnectPrefs.companionAssociatedMac
        val storedHostId = autoConnectPrefs.companionAssociatedHostId ?: return

        if (associationId != null && storedId >= 0 && associationId != storedId) {
            appendDiagnosticLog("Ignored presence event for unrelated association id=$associationId.")
            return
        }
        if (associationId == null && macAddress != null && storedMac != null &&
            !macAddress.equals(storedMac, ignoreCase = true)
        ) {
            appendDiagnosticLog("Ignored presence event for unrelated MAC address.")
            return
        }

        val trustedHost = runCatching { hostStore.listHosts() }.getOrNull()
            ?.firstOrNull { it.hostDeviceId == storedHostId && it.revokedAtUtc == null }
        if (trustedHost == null) {
            appendDiagnosticLog("Ignored presence event: associated host is missing or revoked.")
            return
        }

        if (!autoConnectPrefs.isAutoConnectEnabled || autoConnectPrefs.isManualDisconnectActive) {
            return
        }
        if (appeared) {
            autoConnectPrefs.markCompanionWakeupVerified(now)
            appendDiagnosticLog("Companion BLE presence detected for ${trustedHost.hostName}; triggering authenticated LAN connect.")
            coordinator.onCompanionPresenceDetected(trustedHost.hostDeviceId)
        } else {
            autoConnectPrefs.companionLastDisappearedAtMs = now
            appendDiagnosticLog("Companion BLE presence disappeared for ${trustedHost.hostName}.")
            coordinator.onCompanionDisappeared()
        }
    }

    fun onBootOrUpgradeEvent() {
        if (!autoConnectPrefs.isStartOnBootEnabled ||
            !autoConnectPrefs.isBackgroundConnectivityEnabled ||
            autoConnectPrefs.isManualDisconnectActive
        ) {
            return
        }
        appendDiagnosticLog("Boot/update event received; delegating startup to lifecycle coordinator.")
        coordinator.onBootRequested()
    }
}
