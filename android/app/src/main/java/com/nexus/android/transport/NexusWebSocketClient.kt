package com.nexus.android.transport

import android.os.Build
import com.nexus.android.discovery.DiscoveredHostRegistry
import com.nexus.android.protocol.AuthChallengePayload
import com.nexus.android.protocol.AuthOkPayload
import com.nexus.android.protocol.AuthResponsePayload
import com.nexus.android.protocol.ChatMessagePayload
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.ErrorPayload
import com.nexus.android.protocol.HelloPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PairAckPayload
import com.nexus.android.protocol.PairChallengePayload
import com.nexus.android.protocol.PairCommitPayload
import com.nexus.android.protocol.PairRequestPayload
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolNegotiator
import com.nexus.android.protocol.ProtocolValidator
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.protocol.VersionRange
import com.nexus.android.protocol.WelcomePayload
import com.nexus.android.security.AndroidDeviceIdentity
import com.nexus.android.security.PinnedTlsFactory
import com.nexus.android.security.Transcripts
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.TrustedHostStore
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

private data class EndpointCandidate(val url: String, val isFromDiscovery: Boolean)

class NexusWebSocketClient(
    private val identity: AndroidDeviceIdentity,
    private val hostStore: TrustedHostStore,
    private val localDeviceName: String = Build.MODEL ?: "Android",
    private val reconnectPolicy: ReconnectPolicy = ReconnectPolicy(),
    private val onStatusLog: (String) -> Unit = {}
) {
    companion object {
        const val HEARTBEAT_INTERVAL_MS = 15_000L
        const val HEARTBEAT_TIMEOUT_MS = 10_000L
    }

    private val _state = MutableStateFlow(ConnectionState.Disconnected)
    val state: StateFlow<ConnectionState> = _state.asStateFlow()

    private val _lastRttMs = MutableStateFlow<Long?>(null)
    val lastRttMs: StateFlow<Long?> = _lastRttMs.asStateFlow()

    private val stateLock = Any()
    private val sessionGeneration = AtomicLong(0L)
    private val pendingPings = ConcurrentHashMap<String, Pair<Long, Boolean>>() // id -> (nanoTime, isHeartbeat)
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "nexus-ws-scheduler").apply { isDaemon = true }
    }

    private var activeWebSocket: WebSocket? = null
    private var activeClient: OkHttpClient? = null
    private var activeTlsPin: String? = null
    private var pendingPairing: QrPairingPayload? = null
    private var targetPairedHost: PairedHostRecord? = null
    private var candidateEndpoints: List<EndpointCandidate> = emptyList()
    private var candidateIndex: Int = 0
    private var activeEndpoint: String? = null

    private var reconnectEnabledForSession = false
    private var terminalSecurityFailure = false
    private var reconnectAttempt = 0
    private var reconnectFuture: ScheduledFuture<*>? = null
    private var heartbeatFuture: ScheduledFuture<*>? = null
    private var heartbeatDeadlineFuture: ScheduledFuture<*>? = null
    private var activeHeartbeatPingId: String? = null
    private var isForeground = true

    fun setForeground(foreground: Boolean) {
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        synchronized(stateLock) {
            isForeground = foreground
            if (!foreground) {
                sessionGeneration.incrementAndGet()
                cancelTimersLocked()
                socketToClose = activeWebSocket
                clientToShutdown = activeClient
                activeWebSocket = null
                activeClient = null
                pendingPings.clear()
                if (_state.value != ConnectionState.Revoked && _state.value != ConnectionState.Failed) {
                    _state.value = ConnectionState.Disconnected
                }
            }
        }
        closeSocketAsync(socketToClose, clientToShutdown, "App backgrounded")
    }

    fun startPairing(qr: QrPairingPayload) {
        val expires = runCatching { Instant.parse(qr.expiresAtUtc) }.getOrNull()
        if (expires == null || Instant.now().isAfter(expires)) {
            _state.value = ConnectionState.Failed
            onStatusLog("Pairing payload has expired.")
            return
        }

        val endpoints = qr.endpoints.filter { it.startsWith("wss://", ignoreCase = true) }
            .distinct().take(4).map { EndpointCandidate(it, isFromDiscovery = false) }
        if (endpoints.isEmpty()) {
            _state.value = ConnectionState.Failed
            onStatusLog("No valid wss:// endpoint in pairing payload.")
            return
        }

        synchronized(stateLock) {
            cancelTimersLocked()
            pendingPairing = qr
            targetPairedHost = null
            reconnectEnabledForSession = false
            terminalSecurityFailure = false
            reconnectAttempt = 0
            candidateEndpoints = endpoints
            candidateIndex = 0
        }
        beginConnectAttempt(endpoints[0].url, qr.tlsCertSha256)
    }

    fun connectToPairedHost(
        host: PairedHostRecord,
        discoveredEndpoints: List<String> = emptyList(),
        enableAutoReconnect: Boolean = true
    ) {
        val validDiscovered = discoveredEndpoints
            .filter { DiscoveredHostRegistry.isValidLanWssEndpoint(it) }
            .map { EndpointCandidate(it, isFromDiscovery = true) }
        val validStored = host.endpoints
            .filter { it.startsWith("wss://", ignoreCase = true) }
            .map { EndpointCandidate(it, isFromDiscovery = false) }

        val seenUrls = HashSet<String>()
        val candidates = (validDiscovered + validStored)
            .filter { seenUrls.add(it.url) }
            .take(4)

        if (candidates.isEmpty()) {
            _state.value = ConnectionState.Failed
            onStatusLog("No valid wss:// endpoint for ${host.hostName}.")
            return
        }

        synchronized(stateLock) {
            cancelTimersLocked()
            pendingPairing = null
            targetPairedHost = host
            reconnectEnabledForSession = enableAutoReconnect
            terminalSecurityFailure = false
            reconnectAttempt = 0
            candidateEndpoints = candidates
            candidateIndex = 0
        }
        beginConnectAttempt(candidates[0].url, host.tlsCertSha256)
    }

    fun onHostForgotten(hostDeviceId: String) {
        var shouldDisconnect = false
        synchronized(stateLock) {
            if (targetPairedHost?.hostDeviceId == hostDeviceId) {
                shouldDisconnect = true
            }
        }
        if (shouldDisconnect) {
            disconnect(userInitiated = true)
        }
    }

    fun onNetworkAvailable(discoveredEndpoints: List<String> = emptyList()) {
        val host: PairedHostRecord
        val pin: String
        synchronized(stateLock) {
            if (!isForeground || terminalSecurityFailure || !reconnectEnabledForSession) return
            if (_state.value != ConnectionState.Reconnecting && _state.value != ConnectionState.Disconnected) return
            host = targetPairedHost ?: return
            pin = host.tlsCertSha256
            if (discoveredEndpoints.isNotEmpty()) {
                val validDiscovered = discoveredEndpoints
                    .filter { DiscoveredHostRegistry.isValidLanWssEndpoint(it) }
                    .map { EndpointCandidate(it, isFromDiscovery = true) }
                val validStored = host.endpoints
                    .filter { it.startsWith("wss://", ignoreCase = true) }
                    .map { EndpointCandidate(it, isFromDiscovery = false) }
                val seen = HashSet<String>()
                candidateEndpoints = (validDiscovered + validStored).filter { seen.add(it.url) }.take(4)
            }
            if (candidateEndpoints.isEmpty()) return
            cancelTimersLocked()
            reconnectAttempt = 0
            candidateIndex = 0
        }
        onStatusLog("Network available; reconnecting...")
        beginConnectAttempt(candidateEndpoints[0].url, pin)
    }

    fun onNetworkLost() {
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        synchronized(stateLock) {
            if (_state.value == ConnectionState.Disconnected || _state.value == ConnectionState.Revoked) return
            sessionGeneration.incrementAndGet()
            cancelTimersLocked()
            socketToClose = activeWebSocket
            clientToShutdown = activeClient
            activeWebSocket = null
            activeClient = null
            pendingPings.clear()
            if (reconnectEnabledForSession && !terminalSecurityFailure && isForeground) {
                _state.value = ConnectionState.Reconnecting
                onStatusLog("Network lost; waiting for Wi-Fi to reconnect.")
            } else {
                _state.value = ConnectionState.Disconnected
            }
        }
        closeSocketAsync(socketToClose, clientToShutdown, "Network lost")
    }

    fun disconnect(userInitiated: Boolean = true) {
        var socketToClose: WebSocket? = null
        var clientToShutdown: OkHttpClient? = null
        synchronized(stateLock) {
            sessionGeneration.incrementAndGet()
            cancelTimersLocked()
            socketToClose = activeWebSocket
            clientToShutdown = activeClient
            activeWebSocket = null
            activeClient = null
            pendingPings.clear()
            if (userInitiated) {
                reconnectEnabledForSession = false
                pendingPairing = null
                targetPairedHost = null
                activeTlsPin = null
                activeEndpoint = null
            }
            if (_state.value != ConnectionState.Revoked) {
                _state.value = ConnectionState.Disconnected
            }
        }
        closeSocketAsync(socketToClose, clientToShutdown, "Client disconnecting")
    }

    fun shutdown() {
        disconnect(userInitiated = true)
        scheduler.shutdownNow()
    }

    private fun beginConnectAttempt(wssUrl: String, expectedTlsCertSha256: String) {
        val uri = runCatching { URI(wssUrl) }.getOrNull()
        require(uri != null && uri.scheme.equals("wss", ignoreCase = true)) {
            "Only wss:// URLs are permitted (plaintext ws:// is forbidden)."
        }

        var oldSocket: WebSocket?
        var oldClient: OkHttpClient?
        val gen: Long
        synchronized(stateLock) {
            if (!isForeground && pendingPairing == null) return
            gen = sessionGeneration.incrementAndGet()
            cancelHeartbeatLocked()
            oldSocket = activeWebSocket
            oldClient = activeClient
            activeWebSocket = null
            activeClient = null
            pendingPings.clear()
            activeTlsPin = expectedTlsCertSha256.trim().uppercase()
            activeEndpoint = wssUrl
            _state.value = ConnectionState.Connecting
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
                }
                onStatusLog("TLS pin verified. Sending hello...")
                sendHello(webSocket)
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                synchronized(stateLock) {
                    if (gen != sessionGeneration.get()) return
                }
                handleIncomingText(gen, text)
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
                handleTransportDrop(gen, isIntentional = (code == 1000), failureKind = FailureKind.TransientNetwork, message = "Connection closing: $reason")
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                val kind = FailureClassifier.classifyThrowable(t)
                handleTransportDrop(gen, isIntentional = false, failureKind = kind, message = t.message ?: "TLS/Network error")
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
        }
    }

    private fun handleTransportDrop(gen: Long, isIntentional: Boolean, failureKind: FailureKind, message: String) {
        var nextCandidateUrl: String? = null
        var nextPin: String? = null
        var scheduledDelay: Long? = null

        synchronized(stateLock) {
            if (gen != sessionGeneration.get()) return
            sessionGeneration.incrementAndGet()
            cancelHeartbeatLocked()
            activeWebSocket = null
            activeClient = null
            pendingPings.clear()

            if (isIntentional || !isForeground) {
                if (_state.value != ConnectionState.Revoked && _state.value != ConnectionState.Failed) {
                    _state.value = ConnectionState.Disconnected
                }
                onStatusLog(message)
                return
            }

            // Distinguish untrusted discovered endpoint failing TLS pin vs stored endpoint failing TLS pin.
            val currentCandidate = candidateEndpoints.getOrNull(candidateIndex)
            val canTryNextCandidate = candidateIndex + 1 < candidateEndpoints.size && activeTlsPin != null &&
                (failureKind == FailureKind.TransientNetwork ||
                    (failureKind == FailureKind.TlsPinOrCertMismatch && currentCandidate?.isFromDiscovery == true))

            if (canTryNextCandidate) {
                candidateIndex++
                nextCandidateUrl = candidateEndpoints[candidateIndex].url
                nextPin = activeTlsPin
            } else if (FailureClassifier.isTerminalSecurityFailure(failureKind)) {
                terminalSecurityFailure = true
                reconnectEnabledForSession = false
                _state.value = if (failureKind == FailureKind.DeviceRevoked) ConnectionState.Revoked else ConnectionState.Failed
                onStatusLog("Stopped retrying ($failureKind): $message")
                return
            } else if (reconnectEnabledForSession && targetPairedHost != null) {
                val delay = reconnectPolicy.nextDelayMs(reconnectAttempt)
                if (delay != null) {
                    reconnectAttempt++
                    candidateIndex = 0
                    _state.value = ConnectionState.Reconnecting
                    scheduledDelay = delay
                    scheduleReconnectLocked(delay)
                } else {
                    _state.value = ConnectionState.Failed
                    onStatusLog("Max reconnect attempts reached ($message).")
                    return
                }
            } else {
                _state.value = ConnectionState.Failed
                onStatusLog("Connection failed: $message")
                return
            }
        }

        if (nextCandidateUrl != null && nextPin != null) {
            onStatusLog("Endpoint failed ($message); trying fallback $nextCandidateUrl...")
            beginConnectAttempt(nextCandidateUrl!!, nextPin!!)
        } else if (scheduledDelay != null) {
            onStatusLog("Disconnected ($message). Reconnecting in ${scheduledDelay}ms (attempt $reconnectAttempt)...")
        }
    }

    private fun scheduleReconnectLocked(delayMs: Long) {
        reconnectFuture?.cancel(false)
        reconnectFuture = scheduler.schedule({
            val url: String?
            val pin: String?
            synchronized(stateLock) {
                if (!isForeground || !reconnectEnabledForSession || terminalSecurityFailure) return@schedule
                if (_state.value != ConnectionState.Reconnecting) return@schedule
                val host = targetPairedHost ?: return@schedule
                url = candidateEndpoints.firstOrNull()?.url
                pin = host.tlsCertSha256
            }
            if (url != null && pin != null) {
                beginConnectAttempt(url, pin)
            }
        }, delayMs, TimeUnit.MILLISECONDS)
    }

    private fun startHeartbeatLocked(gen: Long) {
        cancelHeartbeatLocked()
        heartbeatFuture = scheduler.scheduleWithFixedDelay({
            val pingId = UUID.randomUUID().toString()
            val shouldSend: Boolean
            synchronized(stateLock) {
                shouldSend = gen == sessionGeneration.get() && _state.value == ConnectionState.PairedReady
                if (shouldSend) {
                    activeHeartbeatPingId = pingId
                    pendingPings[pingId] = Pair(System.nanoTime(), true)
                    heartbeatDeadlineFuture?.cancel(false)
                    heartbeatDeadlineFuture = scheduler.schedule({
                        handleHeartbeatTimeout(gen, pingId)
                    }, HEARTBEAT_TIMEOUT_MS, TimeUnit.MILLISECONDS)
                }
            }
            if (shouldSend) {
                sendEnvelope(
                    ProtocolEnvelope(
                        v = 1,
                        type = MessageTypes.PING,
                        id = pingId,
                        timestampUtc = Instant.now().toString()
                    )
                )
            }
        }, HEARTBEAT_INTERVAL_MS, HEARTBEAT_INTERVAL_MS, TimeUnit.MILLISECONDS)
    }

    private fun handleHeartbeatTimeout(gen: Long, pingId: String) {
        var socketToClose: WebSocket? = null
        synchronized(stateLock) {
            if (gen != sessionGeneration.get()) return
            if (activeHeartbeatPingId != pingId) return
            socketToClose = activeWebSocket
        }
        if (socketToClose != null) {
            onStatusLog("Heartbeat timeout (${HEARTBEAT_TIMEOUT_MS}ms); closing stale session.")
            socketToClose?.cancel()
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
        cancelHeartbeatLocked()
    }

    fun sendPing(): Boolean {
        val id = UUID.randomUUID().toString()
        pendingPings[id] = Pair(System.nanoTime(), false)
        return sendEnvelope(
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.PING,
                id = id,
                timestampUtc = Instant.now().toString()
            )
        )
    }

    fun sendChatMessage(text: String): Boolean {
        if (_state.value != ConnectionState.PairedReady) {
            onStatusLog("Cannot send chat: session is not PairedReady.")
            return false
        }
        val payload = ChatMessagePayload(sender = localDeviceName, text = text)
        return sendEnvelope(
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.CHAT_MESSAGE,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.now().toString(),
                payload = ProtocolJson.json.encodeToJsonElement(payload)
            )
        )
    }

    private fun sendEnvelope(envelope: ProtocolEnvelope): Boolean {
        val ws = synchronized(stateLock) { activeWebSocket } ?: return false
        return ws.send(ProtocolJson.json.encodeToString(envelope))
    }

    private fun sendHello(ws: WebSocket) {
        val hello = HelloPayload(
            protocolVersion = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
            minProtocolVersion = ProtocolNegotiator.CURRENT_MIN_PROTOCOL_VERSION,
            deviceId = identity.deviceId,
            deviceName = localDeviceName.take(ProtocolValidator.MAX_DEVICE_NAME_LENGTH),
            deviceKind = "android",
            osVersion = "Android ${Build.VERSION.RELEASE}",
            capabilities = listOf("heartbeat.v1", "pair.v1", "auth.v1", "chat.v1")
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

    private fun handleIncomingText(gen: Long, text: String) {
        val env = runCatching { ProtocolJson.json.decodeFromString<ProtocolEnvelope>(text) }.getOrNull()
        if (env == null || !ProtocolValidator.validateEnvelope(env).isValid) {
            onStatusLog("Received invalid protocol envelope.")
            return
        }

        when (env.type) {
            MessageTypes.WELCOME -> handleWelcome(gen, env)
            MessageTypes.AUTH_CHALLENGE -> handleAuthChallenge(env)
            MessageTypes.AUTH_OK -> handleAuthOk(gen, env)
            MessageTypes.PAIR_CHALLENGE -> handlePairChallenge(env)
            MessageTypes.PAIR_ACK -> handlePairAck(gen, env)
            MessageTypes.PONG -> {
                val entry = env.replyTo?.let { pendingPings.remove(it) }
                if (entry != null) {
                    val (sentNanos, isHeartbeat) = entry
                    val rtt = (System.nanoTime() - sentNanos) / 1_000_000L
                    _lastRttMs.value = rtt
                    if (isHeartbeat) {
                        synchronized(stateLock) {
                            if (activeHeartbeatPingId == env.replyTo) {
                                heartbeatDeadlineFuture?.cancel(false)
                                heartbeatDeadlineFuture = null
                                activeHeartbeatPingId = null
                            }
                        }
                    } else {
                        onStatusLog("Pong received (RTT: ${rtt}ms)")
                    }
                }
            }
            MessageTypes.CHAT_MESSAGE -> {
                val chat = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<ChatMessagePayload>(it) }.getOrNull() }
                if (chat != null) {
                    onStatusLog("${chat.sender}: ${chat.text}")
                }
            }
            MessageTypes.ERROR -> {
                val err = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<ErrorPayload>(it) }.getOrNull() }
                if (err != null) {
                    val kind = FailureClassifier.classifyProtocolError(err.code, err.message)
                    if (FailureClassifier.isTerminalSecurityFailure(kind)) {
                        var wsToClose: WebSocket?
                        synchronized(stateLock) {
                            if (gen != sessionGeneration.get()) return
                            sessionGeneration.incrementAndGet()
                            cancelTimersLocked()
                            terminalSecurityFailure = true
                            reconnectEnabledForSession = false
                            pendingPairing = null
                            wsToClose = activeWebSocket
                            activeWebSocket = null
                            _state.value = if (kind == FailureKind.DeviceRevoked) ConnectionState.Revoked else ConnectionState.Failed
                        }
                        onStatusLog("Host error [${err.code}]: ${err.message}")
                        wsToClose?.close(1008, err.code)
                    } else {
                        onStatusLog("Host error [${err.code}]: ${err.message}")
                    }
                }
            }
        }
    }

    private fun handleWelcome(gen: Long, env: ProtocolEnvelope) {
        val payload = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<WelcomePayload>(it) }.getOrNull() }
        val validation = ProtocolValidator.validateWelcome(payload)
        if (!validation.isValid || payload == null) {
            _state.value = ConnectionState.Failed
            onStatusLog("Invalid welcome payload.")
            return
        }
        val neg = ProtocolNegotiator.negotiate(
            VersionRange(ProtocolNegotiator.CURRENT_PROTOCOL_VERSION, ProtocolNegotiator.CURRENT_MIN_PROTOCOL_VERSION),
            VersionRange(payload.protocolVersion, payload.minProtocolVersion)
        )
        if (!neg.isCompatible) {
            synchronized(stateLock) {
                terminalSecurityFailure = true
                reconnectEnabledForSession = false
                _state.value = ConnectionState.Failed
            }
            onStatusLog(neg.errorMessage ?: "Incompatible protocol version.")
            return
        }
        synchronized(stateLock) {
            if (gen != sessionGeneration.get()) return
            _state.value = ConnectionState.Authenticating
        }
        onStatusLog("Welcome received from ${payload.deviceName}. Authenticating...")

        val qr = pendingPairing
        if (qr != null) {
            if (payload.deviceId != qr.hostDeviceId) {
                _state.value = ConnectionState.Failed
                onStatusLog("Host deviceId mismatch during pairing.")
                return
            }
            sendPairRequest(qr)
        }
    }

    private fun sendPairRequest(qr: QrPairingPayload) {
        val secretBytes = runCatching { Base64.getUrlDecoder().decode(qr.secret) }.getOrNull()
        if (secretBytes == null) {
            _state.value = ConnectionState.Failed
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
        sendEnvelope(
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

    private fun handlePairChallenge(env: ProtocolEnvelope) {
        val qr = pendingPairing ?: return
        val pin = activeTlsPin ?: return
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
        sendEnvelope(
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.PAIR_COMMIT,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.now().toString(),
                payload = ProtocolJson.json.encodeToJsonElement(commit)
            )
        )
    }

    private fun handlePairAck(gen: Long, env: ProtocolEnvelope) {
        val qr = pendingPairing ?: return
        val pin = activeTlsPin ?: return
        val ack = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<PairAckPayload>(it) }.getOrNull() }
            ?: return

        if (ack.pairingId != qr.pairingId || ack.hostDeviceId != qr.hostDeviceId) {
            _state.value = ConnectionState.Failed
            onStatusLog("pair.ack host mismatch.")
            return
        }

        val ackTranscript = Transcripts.buildPairingAckTranscript(
            pairingId = ack.pairingId,
            hostDeviceId = ack.hostDeviceId,
            joinerDeviceId = identity.deviceId,
            tlsCertSha256 = pin
        )
        if (!Transcripts.verifyDerSignature(qr.hostPublicKey, ackTranscript, ack.hostSignatureBase64)) {
            _state.value = ConnectionState.Failed
            onStatusLog("pair.ack host signature verification failed.")
            return
        }

        val record = PairedHostRecord(
            hostDeviceId = ack.hostDeviceId,
            hostName = ack.hostName,
            hostPublicKeySpkiBase64 = ack.hostPublicKeySpkiBase64,
            tlsCertSha256 = pin,
            endpoints = qr.endpoints,
            pairedAtUtc = Instant.now().toString()
        )
        hostStore.upsertHost(record)
        synchronized(stateLock) {
            if (gen != sessionGeneration.get()) return
            pendingPairing = null
            targetPairedHost = record
            reconnectEnabledForSession = true
            reconnectAttempt = 0
            _state.value = ConnectionState.PairedReady
            startHeartbeatLocked(gen)
        }
        onStatusLog("Paired with ${ack.hostName}! State: PairedReady.")
    }

    private fun handleAuthChallenge(env: ProtocolEnvelope) {
        if (pendingPairing != null) return
        val host = targetPairedHost ?: return
        val pin = activeTlsPin ?: return
        val ch = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<AuthChallengePayload>(it) }.getOrNull() }
            ?: return

        if (ch.serverDeviceId != host.hostDeviceId || ch.sessionId.isNullOrBlank()) {
            _state.value = ConnectionState.Failed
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
        sendEnvelope(
            ProtocolEnvelope(
                v = 1,
                type = MessageTypes.AUTH_RESPONSE,
                id = UUID.randomUUID().toString(),
                timestampUtc = nowIso,
                payload = ProtocolJson.json.encodeToJsonElement(resp)
            )
        )
    }

    private fun handleAuthOk(gen: Long, env: ProtocolEnvelope) {
        val ok = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<AuthOkPayload>(it) }.getOrNull() }
            ?: return
        if (ok.deviceId == identity.deviceId) {
            val host = targetPairedHost
            val connectedEp = activeEndpoint
            if (host != null && connectedEp != null && host.endpoints.firstOrNull() != connectedEp) {
                val updated = host.copy(endpoints = (listOf(connectedEp) + host.endpoints).distinct().take(4))
                hostStore.upsertHost(updated)
                targetPairedHost = updated
            }
            synchronized(stateLock) {
                if (gen != sessionGeneration.get()) return
                reconnectAttempt = 0
                terminalSecurityFailure = false
                _state.value = ConnectionState.PairedReady
                startHeartbeatLocked(gen)
            }
            onStatusLog("Authenticated with ${targetPairedHost?.hostName ?: ok.serverDeviceId}. State: PairedReady.")
        }
    }

    private fun closeSocketAsync(ws: WebSocket?, client: OkHttpClient?, reason: String) {
        if (ws == null && client == null) return
        scheduler.execute {
            runCatching { ws?.close(1000, reason) }
            runCatching { client?.dispatcher?.executorService?.shutdown() }
            runCatching { client?.connectionPool?.evictAll() }
        }
    }
}
