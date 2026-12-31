package com.nexus.android.transport

import android.os.Build
import com.nexus.android.clipboard.ClipboardPeer
import com.nexus.android.clipboard.ClipboardProtocol
import com.nexus.android.controls.DeviceControlsPeer
import com.nexus.android.protocol.CallsPeer
import com.nexus.android.protocol.FindPhonePeer
import com.nexus.android.protocol.PcRemotePeer
import com.nexus.android.deviceinfo.DeviceTelemetryPeer
import com.nexus.android.discovery.DiscoveredHostRegistry
import com.nexus.android.media.MediaPeer
import com.nexus.android.notifications.NotificationPeer
import com.nexus.android.protocol.AuthChallengePayload
import com.nexus.android.protocol.AuthOkPayload
import com.nexus.android.protocol.AuthResponsePayload
import com.nexus.android.protocol.Capabilities
import com.nexus.android.protocol.ChatMessagePayload
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.ErrorPayload
import com.nexus.android.protocol.HelloPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.NotificationProtocolBounds
import com.nexus.android.protocol.PairAckPayload
import com.nexus.android.protocol.PairChallengePayload
import com.nexus.android.protocol.PairCommitPayload
import com.nexus.android.protocol.PairRequestPayload
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolNegotiator
import com.nexus.android.protocol.ProtocolValidator
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.protocol.SessionDisconnectPayload
import com.nexus.android.protocol.VersionRange
import com.nexus.android.protocol.WelcomePayload
import com.nexus.android.security.DeviceIdentityProvider
import com.nexus.android.security.PinnedTlsFactory
import com.nexus.android.security.Transcripts
import com.nexus.android.storage.HostTrustStore
import com.nexus.android.storage.PairedHostRecord
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.net.URI
import java.time.Instant
import java.util.Base64
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

data class EndpointCandidate(val url: String, val isFromDiscovery: Boolean)

enum class ConnectIntent {
    PAIRING,
    EXPLICIT_USER,
    AUTO_RECONNECT
}

enum class DisconnectReason {
    USER,
    REMOTE,
    SYSTEM
}

data class SessionSnapshot(
    val state: ConnectionState = ConnectionState.Disconnected,
    val activeHostDeviceId: String? = null,
    val activeHostName: String? = null,
    val activeEndpoint: String? = null,
    val lastRttMs: Long? = null,
    val isPairing: Boolean = false,
    val hostIntentionallyStopped: Boolean = false
)

class NexusWebSocketClient(
    private val identity: DeviceIdentityProvider,
    private val hostStore: HostTrustStore,
    private val localDeviceName: String = Build.MODEL ?: "Android",
    private val reconnectPolicy: ReconnectPolicy = ReconnectPolicy(maxAttempts = 20),
    private val onStatusLog: (String) -> Unit = {},
    private val onChatMessage: (sender: String, text: String) -> Unit = { _, _ -> },
    private val onRemoteExplicitDisconnect: (hostName: String?) -> Unit = {},
    private val onDiscoveryRefreshRequested: () -> Unit = {},
    private val onFileTransferMessage: (type: String, payload: kotlinx.serialization.json.JsonElement?) -> Unit = { _, _ -> },
    private val onClipboardMessage: (ClipboardPeer, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _ -> },
    private val onNotificationMessage: (NotificationPeer, String, String, String?, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _, _, _ -> },
    private val onDeviceInfoMessage: (DeviceTelemetryPeer, String, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _, _ -> },
    private val onMediaMessage: (MediaPeer, String, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _, _ -> },
    private val onDeviceControlsMessage: (DeviceControlsPeer, String, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _, _ -> },
    private val onFindPhoneMessage: (FindPhonePeer, String, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _, _ -> },
    private val onCallsMessage: (CallsPeer, String, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _, _ -> },
    private val onCrossControlMessage: (com.nexus.android.crosscontrol.CrossControlPeer, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _ -> },
    private val onPcRemoteMessage: (PcRemotePeer, String, String, kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _, _ -> },
    private val onScreenMirrorMessage: (type: String, payload: kotlinx.serialization.json.JsonElement?) -> Unit = { _, _ -> },
    private val onPcDisplayMessage: (type: String, payload: kotlinx.serialization.json.JsonElement?) -> Unit = { _, _ -> },
    private val onWebcamMessage: (type: String, payload: kotlinx.serialization.json.JsonElement?) -> Unit = { _, _ -> },
    private val onAudioMessage: (type: String, payload: kotlinx.serialization.json.JsonElement?) -> Unit = { _, _ -> },
    private val onPhoneStorageMessage: (peerId: String, type: String, payload: kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _ -> },
    private val onPcStorageMessage: (peerId: String, type: String, payload: kotlinx.serialization.json.JsonElement?) -> Unit = { _, _, _ -> }
) {
    companion object {
        const val HEARTBEAT_INTERVAL_MS = 15_000L
        const val HEARTBEAT_TIMEOUT_MS = 30_000L
        const val HANDSHAKE_TIMEOUT_MS = 15_000L
        const val MAX_PENDING_PINGS = 32
        const val MAX_CANDIDATE_ENDPOINTS = 4
        // A single stored-IP pin mismatch can happen when hotspot/LAN DHCP reassigns an IP;
        // 3 consecutive mismatches across backoff attempts indicate a persistent mismatch.
        const val MAX_CONSECUTIVE_STORED_PIN_MISMATCHES = 3

        /**
         * Returns `/24` IPv4 prefixes (e.g. `"10.118.207."`) of currently active local interfaces
         * so endpoints on the same subnet as Android are tried before stale or virtual IPs.
         */
        fun localIpv4Prefixes(): Set<String> = runCatching {
            val prefixes = HashSet<String>()
            val ifaces = java.net.NetworkInterface.getNetworkInterfaces() ?: return@runCatching prefixes
            while (ifaces.hasMoreElements()) {
                val iface = ifaces.nextElement()
                if (!iface.isUp || iface.isLoopback) continue
                val addrs = iface.inetAddresses
                while (addrs.hasMoreElements()) {
                    val addr = addrs.nextElement()
                    if (addr is java.net.Inet4Address && !addr.isLoopbackAddress) {
                        val ip = addr.hostAddress ?: continue
                        val lastDot = ip.lastIndexOf('.')
                        if (lastDot > 0) prefixes.add(ip.substring(0, lastDot + 1))
                    }
                }
            }
            prefixes
        }.getOrDefault(emptySet())

        private fun isSameSubnetEndpoint(url: String, prefixes: Set<String>): Boolean {
            if (prefixes.isEmpty()) return false
            val host = runCatching { URI(url).host }.getOrNull() ?: return false
            val lastDot = host.lastIndexOf('.')
            return lastDot > 0 && prefixes.contains(host.substring(0, lastDot + 1))
        }

        /**
         * Builds a bounded candidate list reserving space for at least one previously trusted
         * stored endpoint so spoofed discovery advertisements cannot crowd out every saved endpoint.
         */
        fun buildBoundedCandidates(
            discoveredEndpoints: List<String>,
            storedEndpoints: List<String>
        ): List<EndpointCandidate> {
            val prefixes = localIpv4Prefixes()
            val validStored = storedEndpoints
                .filter { it.startsWith("wss://", ignoreCase = true) }
                .distinct()
                .sortedByDescending { isSameSubnetEndpoint(it, prefixes) }
                .map { EndpointCandidate(it, isFromDiscovery = false) }
            val reservedStored = validStored.take(1)
            val maxDiscovered = if (reservedStored.isNotEmpty()) MAX_CANDIDATE_ENDPOINTS - 1 else MAX_CANDIDATE_ENDPOINTS

            val validDiscovered = discoveredEndpoints
                .filter { DiscoveredHostRegistry.isValidLanWssEndpoint(it) }
                .distinct()
                .sortedByDescending { isSameSubnetEndpoint(it, prefixes) }
                .take(maxDiscovered)
                .map { EndpointCandidate(it, isFromDiscovery = true) }

            val seen = HashSet<String>()
            val combined = ArrayList<EndpointCandidate>(MAX_CANDIDATE_ENDPOINTS)
            val hasSameSubnet = prefixes.isNotEmpty() &&
                (validDiscovered.any { isSameSubnetEndpoint(it.url, prefixes) } ||
                    reservedStored.any { isSameSubnetEndpoint(it.url, prefixes) })
            val fallbackStored = if (hasSameSubnet) {
                validStored.drop(1).filter { isSameSubnetEndpoint(it.url, prefixes) }
            } else {
                validStored.drop(1)
            }
            for (c in validDiscovered + reservedStored + fallbackStored) {
                if (seen.add(c.url)) {
                    combined.add(c)
                    if (combined.size >= MAX_CANDIDATE_ENDPOINTS) break
                }
            }
            return combined
        }
    }

    private val _state = MutableStateFlow(ConnectionState.Disconnected)
    val state: StateFlow<ConnectionState> = _state.asStateFlow()

    private val _lastRttMs = MutableStateFlow<Long?>(null)
    val lastRttMs: StateFlow<Long?> = _lastRttMs.asStateFlow()

    private val _sessionSnapshot = MutableStateFlow(SessionSnapshot())
    val sessionSnapshot: StateFlow<SessionSnapshot> = _sessionSnapshot.asStateFlow()

    @Volatile
    private var activePeerCapabilities: Set<String> = emptySet()

    fun activeClipboardPeer(): ClipboardPeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val protocol = when {
            Capabilities.CLIPBOARD_SYNC_V1 in activePeerCapabilities -> ClipboardProtocol.SEQUENCED
            Capabilities.CLIPBOARD_V1 in activePeerCapabilities -> ClipboardProtocol.LEGACY
            else -> ClipboardProtocol.NONE
        }
        ClipboardPeer(host.hostDeviceId, sessionGeneration.get(), protocol)
    }

    fun <T> withClipboardPeer(peer: ClipboardPeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activeClipboardPeer() != peer) return null
        operation()
    }

    fun activeNotificationPeer(): NotificationPeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val supported = Capabilities.NOTIFICATIONS_V1 in activePeerCapabilities
        NotificationPeer(host.hostDeviceId, sessionGeneration.get(), supported)
    }

    fun <T> withNotificationPeer(peer: NotificationPeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activeNotificationPeer() != peer) return null
        operation()
    }

    fun activeTelemetryPeer(): DeviceTelemetryPeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val supported = Capabilities.DEVICE_INFO_V1 in activePeerCapabilities
        DeviceTelemetryPeer(host.hostDeviceId, sessionGeneration.get(), supported)
    }

    fun <T> withTelemetryPeer(peer: DeviceTelemetryPeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activeTelemetryPeer() != peer) return null
        operation()
    }

    fun activeMediaPeer(): MediaPeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val supported = Capabilities.MEDIA_CONTROLS_V1 in activePeerCapabilities
        MediaPeer(host.hostDeviceId, sessionGeneration.get(), supported)
    }

    fun <T> withMediaPeer(peer: MediaPeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activeMediaPeer() != peer) return null
        operation()
    }

    fun activeDeviceControlsPeer(): DeviceControlsPeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val supported = Capabilities.DEVICE_CONTROLS_V1 in activePeerCapabilities
        DeviceControlsPeer(host.hostDeviceId, sessionGeneration.get(), supported)
    }

    fun <T> withDeviceControlsPeer(peer: DeviceControlsPeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activeDeviceControlsPeer() != peer) return null
        operation()
    }

    fun activeFindPhonePeer(): FindPhonePeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val supported = Capabilities.DEVICE_FIND_V1 in activePeerCapabilities
        FindPhonePeer(host.hostDeviceId, sessionGeneration.get(), supported)
    }

    fun <T> withFindPhonePeer(peer: FindPhonePeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activeFindPhonePeer() != peer) return null
        operation()
    }

    fun activeCallsPeer(): CallsPeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val supported = Capabilities.CALLS_V1 in activePeerCapabilities
        CallsPeer(host.hostDeviceId, sessionGeneration.get(), supported)
    }

    fun <T> withCallsPeer(peer: CallsPeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activeCallsPeer() != peer) return null
        operation()
    }

    fun activeCrossControlPeer(): com.nexus.android.crosscontrol.CrossControlPeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null ||
            com.nexus.android.crosscontrol.CrossControlProtocol.CAPABILITY !in activePeerCapabilities) return null
        val host = targetPairedHost ?: return null
        com.nexus.android.crosscontrol.CrossControlPeer(host.hostDeviceId, sessionGeneration.get())
    }

    fun activePcRemotePeer(): PcRemotePeer? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady || activeWebSocket == null) return null
        val host = targetPairedHost ?: return null
        val supported = Capabilities.PC_REMOTE_V1 in activePeerCapabilities
        PcRemotePeer(host.hostDeviceId, sessionGeneration.get(), supported)
    }

    fun <T> withPcRemotePeer(peer: PcRemotePeer, operation: () -> T): T? = synchronized(stateLock) {
        if (activePcRemotePeer() != peer) return null
        operation()
    }

    fun activePinnedOkHttpClient(): OkHttpClient? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady) null else activeClient
    }

    /**
     * Creates an independent pinned [OkHttpClient] with its own [okhttp3.Dispatcher] and
     * [okhttp3.ConnectionPool] so high-bandwidth streams (e.g. webcam) cannot be torn down
     * when the control socket rotates or reconnects.
     */
    fun createDedicatedPinnedOkHttpClient(): OkHttpClient? {
        val pin = synchronized(stateLock) {
            if (terminalSecurityFailure || manualDisconnectSuppressed) null
            else activeTlsPin ?: targetPairedHost?.tlsCertSha256
        } ?: return null
        return PinnedTlsFactory.createPinnedOkHttpClient(pin)
    }

    fun activeEndpointUrl(): String? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady) null else activeEndpoint
    }

    fun activeHostName(): String? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady) null else targetPairedHost?.hostName
    }

    fun activePeerCapabilities(): Set<String> = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady) emptySet() else activePeerCapabilities.toSet()
    }

    fun sendWebcamControlMessage(type: String, payload: kotlinx.serialization.json.JsonElement): Boolean {
        val ws = synchronized(stateLock) {
            if (_state.value != ConnectionState.PairedReady) null else activeWebSocket
        } ?: return false
        val env = ProtocolEnvelope(
            v = 1,
            type = type,
            id = UUID.randomUUID().toString(),
            timestampUtc = Instant.now().toString(),
            payload = payload
        )
        return ws.send(ProtocolJson.json.encodeToString(env))
    }

    fun sendSerializedEnvelope(expectedPeer: String? = null, expectedSession: Long? = null, rawJson: String): Boolean {
        val utf8Bytes = rawJson.toByteArray(Charsets.UTF_8).size
        if (utf8Bytes > NotificationProtocolBounds.MAX_ENVELOPE_BYTES) {
            return false
        }
        val ws = synchronized(stateLock) {
            if (_state.value != ConnectionState.PairedReady) return@synchronized null
            if (expectedPeer != null && targetPairedHost?.hostDeviceId != expectedPeer) return@synchronized null
            if (expectedSession != null && sessionGeneration.get() != expectedSession) return@synchronized null
            activeWebSocket
        } ?: return false
        return ws.send(rawJson)
    }

    private val stateLock = Any()
    private val sessionGeneration = AtomicLong(0L)
    private val pendingPings = ConcurrentHashMap<String, Pair<Long, Boolean>>()
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "nexus-ws-scheduler").apply { isDaemon = true }
    }
    private val closeExecutor = Executors.newCachedThreadPool { r ->
        Thread(r, "nexus-ws-close").apply { isDaemon = true }
    }

    private var activeWebSocket: WebSocket? = null
    private var activeClient: OkHttpClient? = null
    private var activeTlsPin: String? = null
    private var pendingPairing: QrPairingPayload? = null
    private var targetPairedHost: PairedHostRecord? = null
    private var candidateEndpoints: List<EndpointCandidate> = emptyList()
    private var candidateIndex: Int = 0
    private var activeEndpoint: String? = null
    private var authChallengeOutstanding = false

    private var reconnectEnabledForSession = false
    private var manualDisconnectSuppressed = false
    private var terminalSecurityFailure = false
    val isTerminalSecurityFailure: Boolean
        get() = synchronized(stateLock) { terminalSecurityFailure }
    private var hostIntentionallyStopped = false
    val isHostIntentionallyStopped: Boolean
        get() = synchronized(stateLock) { hostIntentionallyStopped }
    private var autoConnectRetryExhausted = false
    private var reconnectAttempt = 0
    private var consecutiveStoredPinMismatches = 0
    internal fun currentGenerationForTest(): Long = sessionGeneration.get()
    internal fun consecutiveStoredPinMismatchesForTest(): Int = synchronized(stateLock) { consecutiveStoredPinMismatches }
    private var reconnectFuture: ScheduledFuture<*>? = null
    private var heartbeatFuture: ScheduledFuture<*>? = null
    private var heartbeatDeadlineFuture: ScheduledFuture<*>? = null
    private var handshakeTimeoutFuture: ScheduledFuture<*>? = null
    private var activeHeartbeatPingId: String? = null
    private var isForeground = true

    private fun transitionStateLocked(newState: ConnectionState) {
        _state.value = newState
        publishSnapshotLocked()
    }

    fun setConnectivityActive(active: Boolean) = setForeground(active)

    @Volatile
    var keepAliveForActiveSession: () -> Boolean = { false }

    fun setForeground(foreground: Boolean) {
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        synchronized(stateLock) {
            isForeground = foreground
            if (!foreground) {
                if (keepAliveForActiveSession()) {
                    return
                }
                sessionGeneration.incrementAndGet()
                cancelTimersLocked()
                socketToClose = activeWebSocket
                clientToShutdown = activeClient
                activeWebSocket = null
                activeClient = null
                authChallengeOutstanding = false
                pendingPings.clear()
                if (!terminalSecurityFailure && _state.value != ConnectionState.Revoked && _state.value != ConnectionState.Failed) {
                    transitionStateLocked(ConnectionState.Disconnected)
                } else {
                    publishSnapshotLocked()
                }
            }
        }
        closeSocketAsync(socketToClose, clientToShutdown, "App backgrounded")
    }

    fun setAutoReconnectEnabled(enabled: Boolean) {
        synchronized(stateLock) {
            reconnectEnabledForSession = enabled
            if (!enabled) {
                reconnectFuture?.cancel(false)
                reconnectFuture = null
                if (_state.value == ConnectionState.Reconnecting) {
                    transitionStateLocked(ConnectionState.Disconnected)
                }
            }
        }
    }

    fun startPairing(qr: QrPairingPayload) {
        val expires = runCatching { Instant.parse(qr.expiresAtUtc) }.getOrNull()
        if (expires == null || Instant.now().isAfter(expires)) {
            synchronized(stateLock) { transitionStateLocked(ConnectionState.Failed) }
            onStatusLog("Pairing payload has expired.")
            return
        }

        val endpoints = qr.endpoints.filter { it.startsWith("wss://", ignoreCase = true) }
            .distinct().take(MAX_CANDIDATE_ENDPOINTS).map { EndpointCandidate(it, isFromDiscovery = false) }
        if (endpoints.isEmpty()) {
            synchronized(stateLock) { transitionStateLocked(ConnectionState.Failed) }
            onStatusLog("No valid wss:// endpoint in pairing payload.")
            return
        }

        val expectedGen: Long
        synchronized(stateLock) {
            cancelTimersLocked()
            expectedGen = sessionGeneration.incrementAndGet()
            pendingPairing = qr
            targetPairedHost = null
            authChallengeOutstanding = false
            reconnectEnabledForSession = false
            manualDisconnectSuppressed = false
            terminalSecurityFailure = false
            hostIntentionallyStopped = false
            autoConnectRetryExhausted = false
            reconnectAttempt = 0
            consecutiveStoredPinMismatches = 0
            candidateEndpoints = endpoints
            candidateIndex = 0
        }
        beginConnectAttempt(endpoints[0].url, qr.tlsCertSha256, expectedGen, ConnectIntent.PAIRING)
    }

    fun connectToPairedHost(
        host: PairedHostRecord,
        discoveredEndpoints: List<String> = emptyList(),
        enableAutoReconnect: Boolean = true,
        isExplicitUser: Boolean = false
    ) {
        if (host.revokedAtUtc != null) {
            synchronized(stateLock) {
                terminalSecurityFailure = true
                reconnectEnabledForSession = false
                transitionStateLocked(ConnectionState.Revoked)
            }
            onStatusLog("${host.hostName} is revoked. Re-pair via QR to restore trust.")
            return
        }

        val candidates = buildBoundedCandidates(discoveredEndpoints, host.endpoints)
        if (candidates.isEmpty()) {
            synchronized(stateLock) { transitionStateLocked(ConnectionState.Failed) }
            onStatusLog("No valid wss:// endpoint for ${host.hostName}.")
            return
        }

        val expectedGen: Long
        val intent = if (isExplicitUser) ConnectIntent.EXPLICIT_USER else ConnectIntent.AUTO_RECONNECT
        synchronized(stateLock) {
            if (!isExplicitUser && manualDisconnectSuppressed) {
                return
            }
            cancelTimersLocked()
            expectedGen = sessionGeneration.incrementAndGet()
            pendingPairing = null
            targetPairedHost = host
            authChallengeOutstanding = false
            reconnectEnabledForSession = enableAutoReconnect
            if (isExplicitUser) {
                manualDisconnectSuppressed = false
            }
            terminalSecurityFailure = false
            hostIntentionallyStopped = false
            autoConnectRetryExhausted = false
            reconnectAttempt = 0
            consecutiveStoredPinMismatches = 0
            candidateEndpoints = candidates
            candidateIndex = 0
        }
        beginConnectAttempt(candidates[0].url, host.tlsCertSha256, expectedGen, intent)
    }

    fun onHostForgotten(hostDeviceId: String) {
        val shouldDisconnect = synchronized(stateLock) {
            targetPairedHost?.hostDeviceId == hostDeviceId || pendingPairing?.hostDeviceId == hostDeviceId
        }
        if (shouldDisconnect) {
            disconnect(userInitiated = true)
        }
    }

    fun onNetworkAvailable(discoveredEndpoints: List<String> = emptyList()) {
        val url: String
        val pin: String
        val expectedGen: Long
        synchronized(stateLock) {
            if (!isForeground || terminalSecurityFailure || manualDisconnectSuppressed || !reconnectEnabledForSession || hostIntentionallyStopped) return
            val canRecover = _state.value == ConnectionState.Reconnecting ||
                _state.value == ConnectionState.Disconnected ||
                (autoConnectRetryExhausted && _state.value == ConnectionState.Failed)
            if (!canRecover) return
            val host = targetPairedHost ?: return
            if (host.revokedAtUtc != null) return
            pin = host.tlsCertSha256

            val updatedCandidates = buildBoundedCandidates(discoveredEndpoints, host.endpoints)
            if (updatedCandidates.isNotEmpty()) {
                candidateEndpoints = updatedCandidates
            }
            if (candidateEndpoints.isEmpty()) return

            cancelTimersLocked()
            expectedGen = sessionGeneration.incrementAndGet()
            autoConnectRetryExhausted = false
            reconnectAttempt = 0
            candidateIndex = 0
            url = candidateEndpoints[0].url
        }
        onStatusLog("Network available; reconnecting...")
        beginConnectAttempt(url, pin, expectedGen, ConnectIntent.AUTO_RECONNECT)
    }

    fun refreshDiscoveredEndpoints(hostDeviceId: String, discoveredEndpoints: List<String>) {
        synchronized(stateLock) {
            val host = targetPairedHost ?: return
            if (host.hostDeviceId != hostDeviceId) return
            val updated = buildBoundedCandidates(discoveredEndpoints, host.endpoints)
            if (updated.isNotEmpty()) {
                val previousFirst = candidateEndpoints.firstOrNull()?.url
                candidateEndpoints = updated
                val currentUrl = activeEndpoint
                val isCurrentStale = currentUrl != null && updated.none { it.url == currentUrl }
                if (updated.first().url != previousFirst || isCurrentStale) {
                    candidateIndex = 0
                    if ((_state.value == ConnectionState.Reconnecting || (_state.value == ConnectionState.Connecting && isCurrentStale)) &&
                        !manualDisconnectSuppressed &&
                        reconnectEnabledForSession &&
                        !hostIntentionallyStopped
                    ) {
                        val gen = sessionGeneration.get()
                        scheduleReconnectLocked(50L, gen)
                    }
                }
            }
        }
    }

    fun onNetworkLost() {
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        synchronized(stateLock) {
            if (_state.value == ConnectionState.Disconnected || _state.value == ConnectionState.Revoked || terminalSecurityFailure) {
                return
            }
            sessionGeneration.incrementAndGet()
            cancelTimersLocked()
            socketToClose = activeWebSocket
            clientToShutdown = activeClient
            activeWebSocket = null
            activeClient = null
            authChallengeOutstanding = false
            pendingPings.clear()
            if (reconnectEnabledForSession && isForeground) {
                transitionStateLocked(ConnectionState.Reconnecting)
                onStatusLog("Network lost; waiting for Wi-Fi to reconnect.")
            } else {
                transitionStateLocked(ConnectionState.Disconnected)
            }
        }
        closeSocketAsync(socketToClose, clientToShutdown, "Network lost")
        com.nexus.android.audio.AudioBridgeController.onTransportDisconnected()
    }

    fun disconnect(userInitiated: Boolean = true) {
        disconnect(if (userInitiated) DisconnectReason.USER else DisconnectReason.SYSTEM)
    }

    fun disconnect(reason: DisconnectReason) {
        val isUser = reason == DisconnectReason.USER
        val clearSession = reason == DisconnectReason.USER || reason == DisconnectReason.REMOTE
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        var sendDisconnectNotice = false
        synchronized(stateLock) {
            sessionGeneration.incrementAndGet()
            cancelTimersLocked()
            socketToClose = activeWebSocket
            clientToShutdown = activeClient
            sendDisconnectNotice = isUser && _state.value == ConnectionState.PairedReady && socketToClose != null
            activeWebSocket = null
            activeClient = null
            authChallengeOutstanding = false
            pendingPings.clear()
            if (clearSession) {
                reconnectEnabledForSession = false
                if (isUser) {
                    manualDisconnectSuppressed = true
                }
                hostIntentionallyStopped = false
                pendingPairing = null
                targetPairedHost = null
                activeTlsPin = null
                activeEndpoint = null
                autoConnectRetryExhausted = false
            }
            if (_state.value != ConnectionState.Revoked && !terminalSecurityFailure) {
                _state.value = ConnectionState.Disconnected
            }
            _lastRttMs.value = null
            publishSnapshotLocked()
        }
        if (sendDisconnectNotice && socketToClose != null) {
            runCatching {
                sendEnvelopeOnSocket(
                    socketToClose!!,
                    ProtocolEnvelope(
                        v = 1,
                        type = MessageTypes.SESSION_DISCONNECT,
                        id = UUID.randomUUID().toString(),
                        timestampUtc = Instant.now().toString(),
                        payload = ProtocolJson.json.encodeToJsonElement(
                            SessionDisconnectPayload(reason = "user_requested", suppressAutoReconnect = false)
                        )
                    )
                )
            }
        }
        closeSocketAsync(socketToClose, clientToShutdown, "Client disconnecting")
    }

    private fun publishSnapshotLocked() {
        val currentState = _state.value
        val activeHost = targetPairedHost
        val pairing = pendingPairing
        val isActiveOrConnecting = currentState != ConnectionState.Disconnected &&
            currentState != ConnectionState.Failed &&
            currentState != ConnectionState.Revoked
        if (!isActiveOrConnecting) {
            _lastRttMs.value = null
        }
        _sessionSnapshot.value = SessionSnapshot(
            state = currentState,
            activeHostDeviceId = activeHost?.hostDeviceId ?: pairing?.hostDeviceId,
            activeHostName = activeHost?.hostName ?: pairing?.hostName,
            activeEndpoint = if (isActiveOrConnecting) activeEndpoint else null,
            lastRttMs = if (currentState == ConnectionState.PairedReady) _lastRttMs.value else null,
            isPairing = pairing != null,
            hostIntentionallyStopped = hostIntentionallyStopped
        )
    }

    fun shutdown() {
        disconnect(userInitiated = true)
        scheduler.shutdown()
    }

    private fun beginConnectAttempt(
        wssUrl: String,
        expectedTlsCertSha256: String,
        expectedGeneration: Long? = null,
        intent: ConnectIntent = ConnectIntent.AUTO_RECONNECT
    ) {
        val uri = runCatching { URI(wssUrl) }.getOrNull()
        require(uri != null && uri.scheme.equals("wss", ignoreCase = true)) {
            "Only wss:// URLs are permitted (plaintext ws:// is forbidden)."
        }

        var oldSocket: WebSocket?
        var oldClient: OkHttpClient?
        val gen: Long
        synchronized(stateLock) {
            if (expectedGeneration != null && expectedGeneration != sessionGeneration.get()) return
            if (intent == ConnectIntent.AUTO_RECONNECT &&
                (manualDisconnectSuppressed || !reconnectEnabledForSession || hostIntentionallyStopped)
            ) {
                return
            }
            if ((!isForeground && pendingPairing == null) || terminalSecurityFailure) return
            gen = sessionGeneration.incrementAndGet()
            cancelHeartbeatLocked()
            oldSocket = activeWebSocket
            oldClient = activeClient
            activeWebSocket = null
            activeClient = null
            authChallengeOutstanding = false
            pendingPings.clear()
            activeTlsPin = expectedTlsCertSha256.trim().uppercase()
            activeEndpoint = wssUrl
            _state.value = ConnectionState.Connecting
            publishSnapshotLocked()
        }
        closeSocketAsync(oldSocket, oldClient, "Replacing connection")
        onStatusLog("Connecting to $wssUrl (pinned)...")

        val okClient = PinnedTlsFactory.createPinnedOkHttpClient(expectedTlsCertSha256)
        val request = Request.Builder().url(wssUrl).build()
        val listener = object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                synchronized(stateLock) {
                    if (gen != sessionGeneration.get()) return
                    activeWebSocket = webSocket
                    _state.value = ConnectionState.PinningVerified
                    publishSnapshotLocked()
                }
                onStatusLog("TLS pin verified. Sending hello...")
                sendHello(webSocket)
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                synchronized(stateLock) {
                    if (gen != sessionGeneration.get()) return
                    if (activeWebSocket != null && activeWebSocket !== webSocket) return
                }
                handleIncomingText(gen, webSocket, text)
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
                // Remote normal closure (1000) is NOT treated as intentional local disconnect if auto-reconnect is enabled.
                handleTransportDrop(
                    gen = gen,
                    originatingSocket = webSocket,
                    isLocalIntentional = false,
                    failureKind = FailureKind.TransientNetwork,
                    message = "Connection closed by host ($code: $reason)"
                )
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                val kind = FailureClassifier.classifyThrowable(t)
                handleTransportDrop(
                    gen = gen,
                    originatingSocket = webSocket,
                    isLocalIntentional = false,
                    failureKind = kind,
                    message = t.message ?: "TLS/Network error"
                )
            }
        }

        val newWs = okClient.newWebSocket(request, listener)
        var obsoleteCreated = false
        synchronized(stateLock) {
            if (gen != sessionGeneration.get()) {
                obsoleteCreated = true
            } else {
                activeClient = okClient
                activeWebSocket = newWs
            }
        }
        if (obsoleteCreated) {
            closeSocketAsync(newWs, okClient, "Superseded connection")
        } else if (intent != ConnectIntent.PAIRING) {
            synchronized(stateLock) {
                handshakeTimeoutFuture?.cancel(false)
                handshakeTimeoutFuture = null
                if (gen == sessionGeneration.get() && activeWebSocket === newWs && !scheduler.isShutdown) {
                    handshakeTimeoutFuture = try {
                        scheduler.schedule({
                            val timedOut = synchronized(stateLock) {
                                gen == sessionGeneration.get() &&
                                    activeWebSocket === newWs &&
                                    (_state.value == ConnectionState.Connecting ||
                                        _state.value == ConnectionState.PinningVerified ||
                                        _state.value == ConnectionState.Authenticating)
                            }
                            if (timedOut) {
                                onStatusLog("Connection handshake timeout (${HANDSHAKE_TIMEOUT_MS}ms); cancelling stalled attempt.")
                                newWs.cancel()
                            }
                        }, HANDSHAKE_TIMEOUT_MS, TimeUnit.MILLISECONDS)
                    } catch (_: java.util.concurrent.RejectedExecutionException) {
                        null
                    }
                }
            }
        }
    }

    internal fun handleTransportDrop(
        gen: Long,
        originatingSocket: WebSocket?,
        isLocalIntentional: Boolean,
        failureKind: FailureKind,
        message: String
    ) {
        var nextCandidateUrl: String? = null
        var nextPin: String? = null
        var fallbackGen: Long? = null
        var scheduledDelay: Long? = null
        var refreshDiscovery = false

        synchronized(stateLock) {
            if (gen != sessionGeneration.get()) return
            if (originatingSocket != null && activeWebSocket != null && activeWebSocket !== originatingSocket) return

            val newGen = sessionGeneration.incrementAndGet()
            cancelHeartbeatLocked()
            activeWebSocket = null
            activeClient = null
            com.nexus.android.crosscontrol.CrossControlAccessibilityService.stop()
            authChallengeOutstanding = false
            pendingPings.clear()

            if (isLocalIntentional || !isForeground) {
                if (!terminalSecurityFailure && _state.value != ConnectionState.Revoked && _state.value != ConnectionState.Failed) {
                    _state.value = ConnectionState.Disconnected
                }
                publishSnapshotLocked()
                onStatusLog(message)
                return
            }

            val currentCandidate = candidateEndpoints.getOrNull(candidateIndex)
            val canTryNextCandidate = candidateIndex + 1 < candidateEndpoints.size && activeTlsPin != null &&
                (failureKind == FailureKind.TransientNetwork || failureKind == FailureKind.TlsPinOrCertMismatch)

            if (canTryNextCandidate && !manualDisconnectSuppressed) {
                candidateIndex++
                nextCandidateUrl = candidateEndpoints[candidateIndex].url
                nextPin = activeTlsPin
                fallbackGen = newGen
            } else if (failureKind == FailureKind.TlsPinOrCertMismatch && targetPairedHost != null) {
                // Stored-endpoint or spoofed-discovery pin mismatch must NEVER permanently brick a paired host.
                if (currentCandidate?.isFromDiscovery != true) {
                    consecutiveStoredPinMismatches++
                }
                refreshDiscovery = true
                if (reconnectEnabledForSession) {
                    val rawDelay = reconnectPolicy.nextDelayMs(reconnectAttempt)
                    if (rawDelay != null) {
                        val cappedDelay = rawDelay.coerceAtMost(30_000L)
                        reconnectAttempt++
                        candidateIndex = 0
                        transitionStateLocked(ConnectionState.Reconnecting)
                        scheduledDelay = cappedDelay
                        scheduleReconnectLocked(cappedDelay, newGen)
                    } else {
                        autoConnectRetryExhausted = true
                        transitionStateLocked(ConnectionState.Failed)
                        onStatusLog("Endpoint certificate mismatch ($message). Waiting for host rediscovery.")
                    }
                } else {
                    transitionStateLocked(ConnectionState.Failed)
                    onStatusLog("Endpoint certificate mismatch ($message); rediscovery requested.")
                }
            } else if (FailureClassifier.isTerminalSecurityFailure(failureKind)) {
                terminalSecurityFailure = true
                reconnectEnabledForSession = false
                transitionStateLocked(if (failureKind == FailureKind.DeviceRevoked) ConnectionState.Revoked else ConnectionState.Failed)
                onStatusLog("Stopped retrying ($failureKind): $message")
                return
            } else if (reconnectEnabledForSession && targetPairedHost != null) {
                consecutiveStoredPinMismatches = 0
                val delay = reconnectPolicy.nextDelayMs(reconnectAttempt)
                if (delay != null) {
                    reconnectAttempt++
                    candidateIndex = 0
                    _state.value = ConnectionState.Reconnecting
                    publishSnapshotLocked()
                    scheduledDelay = delay
                    scheduleReconnectLocked(delay, newGen)
                } else {
                    autoConnectRetryExhausted = true
                    transitionStateLocked(ConnectionState.Failed)
                    onStatusLog("Max reconnect attempts reached ($message). Waiting for network recovery.")
                    return
                }
            } else {
                transitionStateLocked(ConnectionState.Failed)
                onStatusLog("Connection failed: $message")
                return
            }
        }

        if (refreshDiscovery) {
            onDiscoveryRefreshRequested()
        }
        if (nextCandidateUrl != null && nextPin != null && fallbackGen != null) {
            onStatusLog("Endpoint failed ($message); trying fallback $nextCandidateUrl...")
            beginConnectAttempt(nextCandidateUrl!!, nextPin!!, fallbackGen, ConnectIntent.AUTO_RECONNECT)
        } else if (scheduledDelay != null) {
            onStatusLog("Disconnected ($message). Reconnecting in ${scheduledDelay}ms (attempt $reconnectAttempt)...")
        }
    }

    private fun scheduleReconnectLocked(delayMs: Long, scheduledGen: Long) {
        reconnectFuture?.cancel(false)
        reconnectFuture = scheduler.schedule({
            val url: String?
            val pin: String?
            synchronized(stateLock) {
                if (scheduledGen != sessionGeneration.get()) return@schedule
                if (!isForeground || !reconnectEnabledForSession || manualDisconnectSuppressed || terminalSecurityFailure || hostIntentionallyStopped) {
                    return@schedule
                }
                if (_state.value != ConnectionState.Reconnecting) return@schedule
                val host = targetPairedHost ?: return@schedule
                if (host.revokedAtUtc != null) return@schedule
                url = candidateEndpoints.firstOrNull()?.url
                pin = host.tlsCertSha256
            }
            if (url != null && pin != null) {
                beginConnectAttempt(url, pin, scheduledGen, ConnectIntent.AUTO_RECONNECT)
            }
        }, delayMs, TimeUnit.MILLISECONDS)
    }

    private fun startHeartbeatLocked(gen: Long, targetSocket: WebSocket) {
        cancelHeartbeatLocked()
        heartbeatFuture = scheduler.scheduleWithFixedDelay({
            try {
                val pingId = UUID.randomUUID().toString()
                val shouldSend: Boolean
                synchronized(stateLock) {
                    shouldSend = gen == sessionGeneration.get() &&
                        activeWebSocket === targetSocket &&
                        _state.value == ConnectionState.PairedReady
                    if (shouldSend) {
                        activeHeartbeatPingId = pingId
                        recordPendingPing(pingId, System.nanoTime(), isHeartbeat = true)
                        heartbeatDeadlineFuture?.cancel(false)
                        heartbeatDeadlineFuture = scheduler.schedule({
                            handleHeartbeatTimeout(gen, targetSocket, pingId)
                        }, HEARTBEAT_TIMEOUT_MS, TimeUnit.MILLISECONDS)
                    }
                }
                if (shouldSend) {
                    val sent = sendEnvelopeOnSocket(
                        targetSocket,
                        ProtocolEnvelope(
                            v = 1,
                            type = MessageTypes.PING,
                            id = pingId,
                            timestampUtc = Instant.now().toString()
                        )
                    )
                    if (!sent) {
                        pendingPings.remove(pingId)
                        onStatusLog("Heartbeat send failed; closing stale session.")
                        targetSocket.cancel()
                    }
                }
            } catch (t: Throwable) {
                // Never let a transient error permanently cancel ScheduledExecutorService.
                onStatusLog("Heartbeat error: ${t.message ?: t.javaClass.simpleName}")
            }
        }, HEARTBEAT_INTERVAL_MS, HEARTBEAT_INTERVAL_MS, TimeUnit.MILLISECONDS)
    }

    private fun handleHeartbeatTimeout(gen: Long, targetSocket: WebSocket, pingId: String) {
        val timedOut: Boolean = synchronized(stateLock) {
            gen == sessionGeneration.get() &&
                activeWebSocket === targetSocket &&
                activeHeartbeatPingId == pingId
        }
        if (timedOut) {
            onStatusLog("Heartbeat timeout (${HEARTBEAT_TIMEOUT_MS}ms); closing stale session.")
            targetSocket.cancel()
        }
    }

    private fun cancelHeartbeatLocked() {
        heartbeatFuture?.cancel(false)
        heartbeatFuture = null
        heartbeatDeadlineFuture?.cancel(false)
        heartbeatDeadlineFuture = null
        activeHeartbeatPingId = null
    }

    private fun cancelTimersLocked() {
        reconnectFuture?.cancel(false)
        reconnectFuture = null
        handshakeTimeoutFuture?.cancel(false)
        handshakeTimeoutFuture = null
        cancelHeartbeatLocked()
    }

    private fun recordPendingPing(id: String, nanoTime: Long, isHeartbeat: Boolean) {
        if (pendingPings.size >= MAX_PENDING_PINGS) {
            val cutoff = nanoTime - TimeUnit.SECONDS.toNanos(30)
            for (k in pendingPings.keys) {
                val v = pendingPings[k]
                if (v != null && v.first < cutoff) {
                    pendingPings.remove(k)
                }
            }
            if (pendingPings.size >= MAX_PENDING_PINGS) {
                val firstKey = pendingPings.keys.firstOrNull()
                if (firstKey != null) pendingPings.remove(firstKey)
            }
        }
        pendingPings[id] = Pair(nanoTime, isHeartbeat)
    }

    fun sendPing(): Boolean {
        val ws = synchronized(stateLock) {
            if (_state.value != ConnectionState.PairedReady) return false
            activeWebSocket
        } ?: return false

        val id = UUID.randomUUID().toString()
        recordPendingPing(id, System.nanoTime(), isHeartbeat = false)
        val sent = sendEnvelopeOnSocket(
            ws,
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.PING,
                id = id,
                timestampUtc = Instant.now().toString()
            )
        )
        if (!sent) {
            pendingPings.remove(id)
        }
        return sent
    }

    fun sendChatMessage(text: String): Boolean {
        if (text.isBlank() || text.length > ProtocolValidator.MAX_CHAT_TEXT_LENGTH) {
            onStatusLog("Chat text must be 1..${ProtocolValidator.MAX_CHAT_TEXT_LENGTH} characters.")
            return false
        }
        val ws = synchronized(stateLock) {
            if (_state.value != ConnectionState.PairedReady) {
                onStatusLog("Cannot send chat: session is not PairedReady.")
                return false
            }
            activeWebSocket
        } ?: return false

        val payload = ChatMessagePayload(sender = localDeviceName, text = text)
        return sendEnvelopeOnSocket(
            ws,
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.CHAT_MESSAGE,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.now().toString(),
                payload = ProtocolJson.json.encodeToJsonElement(payload)
            )
        )
    }

    fun sendControlJson(type: String, payload: kotlinx.serialization.json.JsonElement?, expectedPeer: String? = null): Boolean {
        val ws = synchronized(stateLock) {
            if (expectedPeer != null && targetPairedHost?.hostDeviceId != expectedPeer) return false
            if (_state.value != ConnectionState.PairedReady) return false
            activeWebSocket
        } ?: return false
        return sendEnvelopeOnSocket(
            ws,
            ProtocolEnvelope(
                v = 1,
                type = type,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.now().toString(),
                payload = payload
            )
        )
    }

    fun activeTransferConnection(): Triple<String, String, String>? = synchronized(stateLock) {
        if (_state.value != ConnectionState.PairedReady) return null
        val url = activeEndpoint ?: return null
        val pin = activeTlsPin ?: return null
        val hostId = targetPairedHost?.hostDeviceId ?: return null
        Triple(url, pin, hostId)
    }

    private fun sendEnvelopeOnSocket(ws: WebSocket, envelope: ProtocolEnvelope): Boolean =
        ws.send(ProtocolJson.json.encodeToString(envelope))

    private fun sendHello(ws: WebSocket) {
        val hello = HelloPayload(
            protocolVersion = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
            minProtocolVersion = ProtocolNegotiator.CURRENT_MIN_PROTOCOL_VERSION,
            deviceId = identity.deviceId,
            deviceName = localDeviceName.take(ProtocolValidator.MAX_DEVICE_NAME_LENGTH),
            deviceKind = "android",
            osVersion = "Android ${Build.VERSION.RELEASE}",
            capabilities = listOf(
                "heartbeat.v1",
                "pair.v1",
                "auth.v1",
                "chat.v1",
                Capabilities.FILE_TRANSFER_V1,
                Capabilities.FILE_TRANSFER_V2,
                Capabilities.CLIPBOARD_SYNC_V1,
                Capabilities.CLIPBOARD_MEDIA_V1,
                Capabilities.CLIPBOARD_V1,
                Capabilities.NOTIFICATIONS_V1,
                Capabilities.DEVICE_INFO_V1,
                Capabilities.MEDIA_CONTROLS_V1,
                Capabilities.DEVICE_CONTROLS_V1,
                Capabilities.DEVICE_FIND_V1,
                Capabilities.PC_REMOTE_V1,
                Capabilities.SCREEN_MIRROR_V1,
                Capabilities.PC_DISPLAY_V1,
                Capabilities.CALLS_V1,
                Capabilities.PHONE_STORAGE_V1,
                Capabilities.PHONE_GALLERY_V1,
                Capabilities.PC_STORAGE_V1,
                com.nexus.android.crosscontrol.CrossControlProtocol.CAPABILITY
            )
        )
        val env = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.HELLO,
            id = UUID.randomUUID().toString(),
            timestampUtc = Instant.now().toString(),
            payload = ProtocolJson.json.encodeToJsonElement(hello)
        )
        ws.send(ProtocolJson.json.encodeToString(env))
    }

    private fun handleIncomingText(gen: Long, ws: WebSocket, text: String) {
        if (text.toByteArray(Charsets.UTF_8).size > ProtocolValidator.MAX_INCOMING_ENVELOPE_BYTES) {
            onStatusLog("Rejected oversized incoming frame (>16 KB).")
            ws.close(1009, "Message too large")
            return
        }

        val env = runCatching { ProtocolJson.json.decodeFromString<ProtocolEnvelope>(text) }.getOrNull()
        if (env == null || !ProtocolValidator.validateEnvelope(env).isValid) {
            onStatusLog("Received invalid protocol envelope.")
            return
        }

        when (env.type) {
            MessageTypes.WELCOME -> handleWelcome(gen, ws, env)
            MessageTypes.AUTH_CHALLENGE -> handleAuthChallenge(gen, ws, env)
            MessageTypes.AUTH_OK -> handleAuthOk(gen, ws, env)
            MessageTypes.PAIR_CHALLENGE -> handlePairChallenge(gen, ws, env)
            MessageTypes.PAIR_ACK -> handlePairAck(gen, ws, env)
            MessageTypes.PONG -> {
                val entry = env.replyTo?.let { pendingPings.remove(it) }
                if (entry != null) {
                    val (sentNanos, isHeartbeat) = entry
                    val rtt = (System.nanoTime() - sentNanos) / 1_000_000L
                    synchronized(stateLock) {
                        if (gen == sessionGeneration.get()) {
                            _lastRttMs.value = rtt
                            if (isHeartbeat && activeHeartbeatPingId == env.replyTo) {
                                heartbeatDeadlineFuture?.cancel(false)
                                heartbeatDeadlineFuture = null
                                activeHeartbeatPingId = null
                            }
                            publishSnapshotLocked()
                        }
                    }
                    if (!isHeartbeat) {
                        onStatusLog("Pong received (RTT: ${rtt}ms)")
                    }
                }
            }
            MessageTypes.PING -> {
                val canReply = synchronized(stateLock) {
                    gen == sessionGeneration.get() && activeWebSocket === ws && _state.value == ConnectionState.PairedReady
                }
                if (canReply) {
                    sendEnvelopeOnSocket(
                        ws,
                        ProtocolEnvelope(
                            v = 1,
                            type = MessageTypes.PONG,
                            id = UUID.randomUUID().toString(),
                            timestampUtc = Instant.now().toString(),
                            payload = env.payload,
                            replyTo = env.id
                        )
                    )
                }
            }
            MessageTypes.CHAT_MESSAGE -> {
                val chat = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<ChatMessagePayload>(it) }.getOrNull() }
                if (chat != null) {
                    onChatMessage(chat.sender, chat.text)
                    onStatusLog("${chat.sender}: ${chat.text}")
                }
            }
            MessageTypes.FILE_OFFER,
            MessageTypes.FILE_ACCEPT,
            MessageTypes.FILE_REJECT,
            MessageTypes.FILE_PROGRESS,
            MessageTypes.FILE_CANCEL,
            MessageTypes.FILE_COMPLETE,
            MessageTypes.FILE_FAILED -> onFileTransferMessage(env.type, env.payload)
            MessageTypes.CLIPBOARD_SYNC,
            MessageTypes.CLIPBOARD_ACK -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeClipboardPeer() else null
                }
                if (peer != null) onClipboardMessage(peer, env.type, env.payload)
            }
            MessageTypes.NOTIFICATION_SYNC,
            MessageTypes.NOTIFICATION_DISMISS,
            MessageTypes.NOTIFICATION_DISMISS_ALL,
            MessageTypes.NOTIFICATION_MARK_READ,
            MessageTypes.NOTIFICATION_REPLY -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeNotificationPeer() else null
                }
                if (peer != null) onNotificationMessage(peer, env.type, env.id, env.replyTo, env.payload)
            }
            MessageTypes.DEVICE_INFO_REQUEST -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeTelemetryPeer() else null
                }
                if (peer != null) onDeviceInfoMessage(peer, env.type, env.id, env.payload)
            }
            MessageTypes.MEDIA_COMMAND,
            MessageTypes.MEDIA_REQUEST -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeMediaPeer() else null
                }
                if (peer != null) onMediaMessage(peer, env.type, env.id, env.payload)
            }
            MessageTypes.DEVICE_CONTROLS_COMMAND,
            MessageTypes.DEVICE_CONTROLS_REQUEST -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeDeviceControlsPeer() else null
                }
                if (peer != null) onDeviceControlsMessage(peer, env.type, env.id, env.payload)
            }
            MessageTypes.DEVICE_FIND_COMMAND -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeFindPhonePeer() else null
                }
                if (peer != null) onFindPhoneMessage(peer, env.type, env.id, env.payload)
            }
            MessageTypes.CALLS_COMMAND,
            MessageTypes.CALLS_REQUEST -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeCallsPeer() else null
                }
                if (peer != null) onCallsMessage(peer, env.type, env.id, env.payload)
            }
            com.nexus.android.crosscontrol.CrossControlProtocol.SESSION_REQUEST,
            com.nexus.android.crosscontrol.CrossControlProtocol.SESSION_STOP,
            com.nexus.android.crosscontrol.CrossControlProtocol.INPUT,
            com.nexus.android.crosscontrol.CrossControlProtocol.KEY -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activeCrossControlPeer() else null
                }
                if (peer == null) {
                    com.nexus.android.crosscontrol.CrossControlAccessibilityService.recordTransportRejection("inactive_or_unsupported_peer")
                    return
                }
                if (!com.nexus.android.crosscontrol.CrossControlProtocol.isFreshTimestamp(env.timestampUtc)) {
                    com.nexus.android.crosscontrol.CrossControlAccessibilityService.recordTransportRejection("stale_or_unparseable_timestamp:${env.timestampUtc}")
                    return
                }
                if (text.toByteArray(Charsets.UTF_8).size > com.nexus.android.crosscontrol.CrossControlProtocol.MAX_ENVELOPE_BYTES) {
                    com.nexus.android.crosscontrol.CrossControlAccessibilityService.recordTransportRejection("envelope_too_large")
                    return
                }
                onCrossControlMessage(peer, env.type, env.payload)
            }
            MessageTypes.PC_REMOTE_STATUS,
            MessageTypes.PC_REMOTE_STATE,
            MessageTypes.PC_REMOTE_COMMAND_ACK -> {
                val peer = synchronized(stateLock) {
                    if (activeWebSocket === ws && gen == sessionGeneration.get()) activePcRemotePeer() else null
                }
                if (peer != null) onPcRemoteMessage(peer, env.type, env.id, env.payload)
            }
            MessageTypes.SCREEN_MIRROR_START_REQUEST,
            MessageTypes.SCREEN_MIRROR_SESSION_STOP,
            MessageTypes.SCREEN_MIRROR_KEYFRAME_REQUEST -> {
                val ok = synchronized(stateLock) { activeWebSocket === ws && gen == sessionGeneration.get() }
                if (ok) onScreenMirrorMessage(env.type, env.payload)
            }
            MessageTypes.PC_DISPLAY_SESSION_ACCEPT,
            MessageTypes.PC_DISPLAY_SESSION_REJECT,
            MessageTypes.PC_DISPLAY_SESSION_STOP,
            MessageTypes.PC_DISPLAY_STATE -> {
                val ok = synchronized(stateLock) { activeWebSocket === ws && gen == sessionGeneration.get() }
                if (ok) onPcDisplayMessage(env.type, env.payload)
            }
            com.nexus.android.telemetry.HostTelemetryStore.MSG_HOST_INFO -> {
                val ok = synchronized(stateLock) {
                    _state.value == ConnectionState.PairedReady && activeWebSocket === ws && gen == sessionGeneration.get()
                }
                if (ok) com.nexus.android.telemetry.HostTelemetryStore.updateFromPayload(env.payload)
            }
            com.nexus.android.webcam.WebcamBinaryProtocol.MSG_SESSION_ACCEPT,
            com.nexus.android.webcam.WebcamBinaryProtocol.MSG_SESSION_REJECT,
            com.nexus.android.webcam.WebcamBinaryProtocol.MSG_SESSION_STOP,
            com.nexus.android.webcam.WebcamBinaryProtocol.MSG_KEYFRAME_REQUEST,
            com.nexus.android.webcam.WebcamBinaryProtocol.MSG_SESSION_ERROR,
            com.nexus.android.webcam.WebcamBinaryProtocol.MSG_START_REQUEST,
            com.nexus.android.webcam.WebcamBinaryProtocol.MSG_REMOTE_COMMAND -> {
                val ok = synchronized(stateLock) { activeWebSocket === ws && gen == sessionGeneration.get() }
                if (ok) onWebcamMessage(env.type, env.payload)
            }
            com.nexus.android.audio.AudioBridgeProtocol.MSG_SESSION_REQUEST,
            com.nexus.android.audio.AudioBridgeProtocol.MSG_SESSION_STOP,
            com.nexus.android.audio.AudioBridgeProtocol.MSG_STATE -> {
                val ok = synchronized(stateLock) { activeWebSocket === ws && gen == sessionGeneration.get() }
                if (ok) onAudioMessage(env.type, env.payload)
            }
            MessageTypes.PHONE_STORAGE_ACCESS_REQUEST,
            MessageTypes.PHONE_STORAGE_LIST_REQUEST,
            MessageTypes.PHONE_STORAGE_LIST_CANCEL,
            MessageTypes.PHONE_STORAGE_DOWNLOAD_REQUEST,
            MessageTypes.PHONE_GALLERY_ACCESS_REQUEST,
            MessageTypes.PHONE_GALLERY_LIST_REQUEST,
            MessageTypes.PHONE_GALLERY_ALBUMS_REQUEST,
            MessageTypes.PHONE_GALLERY_THUMBNAIL_REQUEST,
            MessageTypes.PHONE_GALLERY_TRANSFER_REQUEST -> {
                val peerId = synchronized(stateLock) {
                    if (_state.value == ConnectionState.PairedReady && activeWebSocket === ws && gen == sessionGeneration.get()) {
                        targetPairedHost?.hostDeviceId
                    } else null
                }
                if (peerId != null) onPhoneStorageMessage(peerId, env.type, env.payload)
            }
            MessageTypes.PC_STORAGE_LIST_RESPONSE,
            MessageTypes.PC_STORAGE_DOWNLOAD_RESPONSE -> {
                val peerId = synchronized(stateLock) {
                    if (_state.value == ConnectionState.PairedReady && activeWebSocket === ws && gen == sessionGeneration.get()) {
                        targetPairedHost?.hostDeviceId
                    } else null
                }
                if (peerId != null) onPcStorageMessage(peerId, env.type, env.payload)
            }
            MessageTypes.SESSION_DISCONNECT -> handleSessionDisconnect(gen, ws, env)
            MessageTypes.HOST_STOPPING -> handleHostStopping(gen, ws, env)
            MessageTypes.ERROR -> {
                val err = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<ErrorPayload>(it) }.getOrNull() }
                if (err != null) {
                    val kind = FailureClassifier.classifyProtocolError(err.code, err.message)
                    if (FailureClassifier.isTerminalSecurityFailure(kind)) {
                        var revokedHostId: String? = null
                        synchronized(stateLock) {
                            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
                            sessionGeneration.incrementAndGet()
                            cancelTimersLocked()
                            terminalSecurityFailure = true
                            reconnectEnabledForSession = false
                            authChallengeOutstanding = false
                            if (kind == FailureKind.DeviceRevoked) {
                                revokedHostId = targetPairedHost?.hostDeviceId
                                _state.value = ConnectionState.Revoked
                            } else {
                                _state.value = ConnectionState.Failed
                            }
                            pendingPairing = null
                            activeWebSocket = null
                            publishSnapshotLocked()
                        }
                        if (revokedHostId != null) {
                            runCatching { hostStore.markHostRevoked(revokedHostId!!, Instant.now().toString()) }
                        }
                        onStatusLog("Host error [${err.code}]: ${err.message}")
                        ws.close(1008, err.code)
                    } else {
                        onStatusLog("Host error [${err.code}]: ${err.message}")
                    }
                }
            }
        }
    }

    private fun handleWelcome(gen: Long, ws: WebSocket, env: ProtocolEnvelope) {
        val payload = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<WelcomePayload>(it) }.getOrNull() }
        val validation = ProtocolValidator.validateWelcome(payload)
        if (!validation.isValid || payload == null) {
            synchronized(stateLock) {
                if (gen == sessionGeneration.get() && activeWebSocket === ws) {
                    transitionStateLocked(ConnectionState.Failed)
                }
            }
            onStatusLog("Invalid welcome payload.")
            return
        }
        val neg = ProtocolNegotiator.negotiate(
            VersionRange(ProtocolNegotiator.CURRENT_PROTOCOL_VERSION, ProtocolNegotiator.CURRENT_MIN_PROTOCOL_VERSION),
            VersionRange(payload.protocolVersion, payload.minProtocolVersion)
        )
        if (!neg.isCompatible) {
            synchronized(stateLock) {
                if (gen == sessionGeneration.get() && activeWebSocket === ws) {
                    terminalSecurityFailure = true
                    reconnectEnabledForSession = false
                    transitionStateLocked(ConnectionState.Failed)
                }
            }
            onStatusLog(neg.errorMessage ?: "Incompatible protocol version.")
            return
        }

        val qr: QrPairingPayload?
        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            activePeerCapabilities = payload.capabilities.toSet()
            transitionStateLocked(ConnectionState.Authenticating)
            qr = pendingPairing
        }
        onStatusLog("Welcome received from ${payload.deviceName}. Authenticating...")

        if (qr != null) {
            if (payload.deviceId != qr.hostDeviceId) {
                synchronized(stateLock) {
                    if (gen == sessionGeneration.get() && activeWebSocket === ws) {
                        terminalSecurityFailure = true
                        transitionStateLocked(ConnectionState.Failed)
                    }
                }
                onStatusLog("Host deviceId mismatch during pairing.")
                return
            }
            sendPairRequest(ws, qr)
        }
    }

    private fun sendPairRequest(ws: WebSocket, qr: QrPairingPayload) {
        val secretBytes = runCatching { Base64.getUrlDecoder().decode(qr.secret) }.getOrNull()
        if (secretBytes == null) {
            synchronized(stateLock) { transitionStateLocked(ConnectionState.Failed) }
            onStatusLog("Invalid pairing secret encoding.")
            return
        }

        val hmac = Transcripts.computePairingProofHmac(
            secretBytes = secretBytes,
            pairingId = qr.pairingId,
            joinerDeviceId = identity.deviceId,
            hostDeviceId = qr.hostDeviceId,
            joinerPublicKeySpkiBase64 = identity.publicKeySpkiBase64
        )
        val req = PairRequestPayload(
            pairingId = qr.pairingId,
            deviceId = identity.deviceId,
            deviceName = localDeviceName.take(ProtocolValidator.MAX_DEVICE_NAME_LENGTH),
            deviceKind = "android",
            publicKeySpkiBase64 = identity.publicKeySpkiBase64,
            hmacProofBase64 = Base64.getEncoder().encodeToString(hmac)
        )
        sendEnvelopeOnSocket(
            ws,
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.PAIR_REQUEST,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.now().toString(),
                payload = ProtocolJson.json.encodeToJsonElement(req)
            )
        )
        onStatusLog("Sent pair.request. Waiting for Windows host approval...")
    }

    private fun handlePairChallenge(gen: Long, ws: WebSocket, env: ProtocolEnvelope) {
        val qr: QrPairingPayload
        val pin: String
        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            qr = pendingPairing ?: return
            pin = activeTlsPin ?: return
        }
        val challenge = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<PairChallengePayload>(it) }.getOrNull() }
            ?: return

        if (challenge.pairingId != qr.pairingId || challenge.serverDeviceId != qr.hostDeviceId) {
            onStatusLog("Pair challenge mismatch.")
            return
        }

        val transcript = Transcripts.buildPairingCommitTranscript(
            pairingId = qr.pairingId,
            nonceBase64 = challenge.nonceBase64,
            hostDeviceId = qr.hostDeviceId,
            joinerDeviceId = identity.deviceId,
            tlsCertSha256 = pin
        )
        val sig = identity.signDerBase64(transcript)
        val commit = PairCommitPayload(
            pairingId = qr.pairingId,
            deviceId = identity.deviceId,
            signatureBase64 = sig
        )
        sendEnvelopeOnSocket(
            ws,
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.PAIR_COMMIT,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.now().toString(),
                payload = ProtocolJson.json.encodeToJsonElement(commit)
            )
        )
    }

    private fun handlePairAck(gen: Long, ws: WebSocket, env: ProtocolEnvelope) {
        val qr: QrPairingPayload
        val pin: String
        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            qr = pendingPairing ?: return
            pin = activeTlsPin ?: return
        }

        val ack = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<PairAckPayload>(it) }.getOrNull() }
            ?: return

        if (ack.pairingId != qr.pairingId ||
            ack.hostDeviceId != qr.hostDeviceId ||
            ack.hostPublicKeySpkiBase64 != qr.hostPublicKey
        ) {
            synchronized(stateLock) {
                if (gen == sessionGeneration.get() && activeWebSocket === ws) {
                    terminalSecurityFailure = true
                    transitionStateLocked(ConnectionState.Failed)
                }
            }
            onStatusLog("pair.ack host identity or public key mismatch.")
            return
        }

        val ackTranscript = Transcripts.buildPairingAckTranscript(
            pairingId = ack.pairingId,
            hostDeviceId = ack.hostDeviceId,
            joinerDeviceId = identity.deviceId,
            tlsCertSha256 = pin
        )
        if (!Transcripts.verifyDerSignature(qr.hostPublicKey, ackTranscript, ack.hostSignatureBase64)) {
            synchronized(stateLock) {
                if (gen == sessionGeneration.get() && activeWebSocket === ws) {
                    terminalSecurityFailure = true
                    transitionStateLocked(ConnectionState.Failed)
                }
            }
            onStatusLog("pair.ack host signature verification failed.")
            return
        }

        val record = PairedHostRecord(
            hostDeviceId = ack.hostDeviceId,
            hostName = ack.hostName,
            hostPublicKeySpkiBase64 = ack.hostPublicKeySpkiBase64,
            tlsCertSha256 = pin,
            endpoints = qr.endpoints,
            pairedAtUtc = Instant.now().toString(),
            revokedAtUtc = null
        )

        val committed: Boolean
        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            hostStore.upsertHost(record)
            pendingPairing = null
            targetPairedHost = record
            reconnectEnabledForSession = true
            autoConnectRetryExhausted = false
            reconnectAttempt = 0
            _state.value = ConnectionState.PairedReady
            publishSnapshotLocked()
            startHeartbeatLocked(gen, ws)
            committed = true
        }
        if (committed) {
            onStatusLog("Paired with ${ack.hostName}! State: PairedReady.")
            com.nexus.android.crosscontrol.CrossControlAccessibilityService.broadcastStatus()
        }
    }

    private fun handleAuthChallenge(gen: Long, ws: WebSocket, env: ProtocolEnvelope) {
        val host: PairedHostRecord
        val pin: String
        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            if (pendingPairing != null) return
            host = targetPairedHost ?: return
            pin = activeTlsPin ?: return
        }

        val ch = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<AuthChallengePayload>(it) }.getOrNull() }
            ?: return

        if (ch.serverDeviceId != host.hostDeviceId || ch.sessionId.isNullOrBlank()) {
            synchronized(stateLock) {
                if (gen == sessionGeneration.get() && activeWebSocket === ws) {
                    terminalSecurityFailure = true
                    transitionStateLocked(ConnectionState.Failed)
                }
            }
            onStatusLog("auth.challenge serverDeviceId or sessionId invalid.")
            return
        }

        val nowIso = Instant.now().toString()
        val transcript = Transcripts.buildAuthResponseTranscript(
            sessionId = ch.sessionId,
            nonceBase64 = ch.nonceBase64,
            serverDeviceId = ch.serverDeviceId,
            clientDeviceId = identity.deviceId,
            tlsCertSha256 = pin,
            expiresAtUtc = ch.expiresAtUtc,
            timestampUtc = nowIso
        )
        val sig = identity.signDerBase64(transcript)
        val resp = AuthResponsePayload(
            deviceId = identity.deviceId,
            signatureBase64 = sig,
            timestampUtc = nowIso
        )

        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            authChallengeOutstanding = true
        }

        sendEnvelopeOnSocket(
            ws,
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.AUTH_RESPONSE,
                id = UUID.randomUUID().toString(),
                timestampUtc = nowIso,
                payload = ProtocolJson.json.encodeToJsonElement(resp)
            )
        )
    }

    private fun handleAuthOk(gen: Long, ws: WebSocket, env: ProtocolEnvelope) {
        val ok = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<AuthOkPayload>(it) }.getOrNull() }
            ?: return

        var authedHostName: String? = null
        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            if (_state.value != ConnectionState.Authenticating || !authChallengeOutstanding) return
            val host = targetPairedHost ?: return
            if (ok.deviceId != identity.deviceId || ok.serverDeviceId != host.hostDeviceId) return

            authChallengeOutstanding = false
            val connectedEp = activeEndpoint
            if (connectedEp != null && host.endpoints.firstOrNull() != connectedEp) {
                val updated = host.copy(endpoints = (listOf(connectedEp) + host.endpoints).distinct().take(MAX_CANDIDATE_ENDPOINTS))
                runCatching { hostStore.upsertHost(updated) }
                targetPairedHost = updated
            }
            reconnectAttempt = 0
            consecutiveStoredPinMismatches = 0
            autoConnectRetryExhausted = false
            terminalSecurityFailure = false
            _state.value = ConnectionState.PairedReady
            publishSnapshotLocked()
            startHeartbeatLocked(gen, ws)
            authedHostName = targetPairedHost?.hostName ?: ok.serverDeviceId
        }
        if (authedHostName != null) {
            onStatusLog("Authenticated with $authedHostName. State: PairedReady.")
            com.nexus.android.crosscontrol.CrossControlAccessibilityService.broadcastStatus()
        }
    }

    private fun handleSessionDisconnect(gen: Long, ws: WebSocket, env: ProtocolEnvelope) {
        val payload = env.payload?.let {
            runCatching { ProtocolJson.json.decodeFromJsonElement<SessionDisconnectPayload>(it) }.getOrNull()
        }
        if (!ProtocolValidator.validateSessionDisconnect(payload).isValid) {
            onStatusLog("Ignored invalid session.disconnect payload.")
            return
        }

        val suppressReconnect = payload?.suppressAutoReconnect != false
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        var hostName: String? = null
        var accepted = false

        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            if (_state.value != ConnectionState.PairedReady) {
                // Reject unauthenticated session.disconnect attempts.
                return
            }
            accepted = true
            hostName = targetPairedHost?.hostName
            if (suppressReconnect) {
                sessionGeneration.incrementAndGet()
                cancelTimersLocked()
                socketToClose = activeWebSocket
                clientToShutdown = activeClient
                activeWebSocket = null
                activeClient = null
                authChallengeOutstanding = false
                pendingPings.clear()
                reconnectEnabledForSession = false
                pendingPairing = null
                targetPairedHost = null
                activeTlsPin = null
                activeEndpoint = null
                autoConnectRetryExhausted = false
                _state.value = ConnectionState.Disconnected
                _lastRttMs.value = null
                publishSnapshotLocked()
            }
        }

        if (!accepted) return

        // Send bounded ack on the open socket before closing so Windows can confirm delivery.
        runCatching {
            sendEnvelopeOnSocket(
                ws,
                ProtocolEnvelope(
                    v = 1,
                    type = MessageTypes.SESSION_DISCONNECT_ACK,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = Instant.now().toString(),
                    replyTo = env.id
                )
            )
        }

        if (suppressReconnect) {
            onStatusLog("${hostName ?: "Windows host"} requested explicit disconnect; auto-reconnect paused.")
            if (!scheduler.isShutdown) {
                runCatching {
                    scheduler.schedule({
                        closeSocketAsync(socketToClose, clientToShutdown, "Remote explicit disconnect")
                    }, 100, TimeUnit.MILLISECONDS)
                }
            } else {
                closeSocketAsync(socketToClose, clientToShutdown, "Remote explicit disconnect")
            }
            onRemoteExplicitDisconnect(hostName)
        }
    }

    private fun handleHostStopping(gen: Long, ws: WebSocket, env: ProtocolEnvelope) {
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        var hostName: String? = null
        var accepted = false

        synchronized(stateLock) {
            if (gen != sessionGeneration.get() || activeWebSocket !== ws) return
            if (_state.value != ConnectionState.PairedReady) return

            accepted = true
            hostName = targetPairedHost?.hostName
            hostIntentionallyStopped = true
            sessionGeneration.incrementAndGet()
            cancelTimersLocked()
            socketToClose = activeWebSocket
            clientToShutdown = activeClient
            activeWebSocket = null
            activeClient = null
            authChallengeOutstanding = false
            pendingPings.clear()
            autoConnectRetryExhausted = false
            _state.value = ConnectionState.Disconnected
            _lastRttMs.value = null
            publishSnapshotLocked()
        }

        if (!accepted) return
        onStatusLog("${hostName ?: "Windows host"} stopped intentionally; active retries suspended until host restarts.")
        closeSocketAsync(socketToClose, clientToShutdown, "Host stopping")
    }

    private fun closeSocketAsync(ws: WebSocket?, client: OkHttpClient?, reason: String) {
        if (ws == null && client == null) return
        runCatching {
            closeExecutor.execute {
                runCatching { ws?.close(1000, reason) }
                runCatching { client?.dispatcher?.executorService?.shutdown() }
                runCatching { client?.connectionPool?.evictAll() }
            }
        }
    }
}
