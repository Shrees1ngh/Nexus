package com.nexus.android.transport

import android.os.Build
import com.nexus.android.protocol.AuthChallengePayload
import com.nexus.android.protocol.AuthOkPayload
import com.nexus.android.protocol.AuthResponsePayload
import com.nexus.android.protocol.ChatMessagePayload
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.ErrorPayload
import com.nexus.android.protocol.HelloPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PairAbortPayload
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

class NexusWebSocketClient(
    private val identity: AndroidDeviceIdentity,
    private val hostStore: TrustedHostStore,
    private val localDeviceName: String = Build.MODEL ?: "Android",
    private val onStatusLog: (String) -> Unit = {}
) {
    private val _state = MutableStateFlow(ConnectionState.Disconnected)
    val state: StateFlow<ConnectionState> = _state.asStateFlow()

    private val _lastRttMs = MutableStateFlow<Long?>(null)
    val lastRttMs: StateFlow<Long?> = _lastRttMs.asStateFlow()

    private val pendingPings = ConcurrentHashMap<String, Long>()
    private var webSocket: WebSocket? = null
    private var client: OkHttpClient? = null

    private var activeTlsPin: String? = null
    private var pendingPairing: QrPairingPayload? = null
    private var targetPairedHost: PairedHostRecord? = null

    fun startPairing(qr: QrPairingPayload) {
        val expires = runCatching { Instant.parse(qr.expiresAtUtc) }.getOrNull()
        if (expires == null || Instant.now().isAfter(expires)) {
            _state.value = ConnectionState.Failed
            onStatusLog("Pairing payload has expired.")
            return
        }

        val endpoint = qr.endpoints.firstOrNull { it.startsWith("wss://", ignoreCase = true) }
        if (endpoint == null) {
            _state.value = ConnectionState.Failed
            onStatusLog("No valid wss:// endpoint in pairing payload.")
            return
        }

        pendingPairing = qr
        targetPairedHost = null
        connectInternal(endpoint, qr.tlsCertSha256)
    }

    fun connectToPairedHost(host: PairedHostRecord) {
        val endpoint = host.endpoints.firstOrNull { it.startsWith("wss://", ignoreCase = true) }
        if (endpoint == null) {
            _state.value = ConnectionState.Failed
            onStatusLog("No valid wss:// endpoint for ${host.hostName}.")
            return
        }

        pendingPairing = null
        targetPairedHost = host
        connectInternal(endpoint, host.tlsCertSha256)
    }

    private fun connectInternal(wssUrl: String, expectedTlsCertSha256: String) {
        val uri = runCatching { URI(wssUrl) }.getOrNull()
        require(uri != null && uri.scheme.equals("wss", ignoreCase = true)) {
            "Only wss:// URLs are permitted (plaintext ws:// is forbidden)."
        }

        disconnectInternal(keepTargets = true)
        activeTlsPin = expectedTlsCertSha256.trim().uppercase()
        _state.value = ConnectionState.Connecting
        onStatusLog("Connecting to $wssUrl (pinned)...")

        val okClient = PinnedTlsFactory.createPinnedOkHttpClient(expectedTlsCertSha256)
        client = okClient

        val request = Request.Builder().url(wssUrl).build()
        webSocket = okClient.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                _state.value = ConnectionState.PinningVerified
                onStatusLog("TLS pin verified. Sending hello...")
                sendHello(webSocket)
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                handleIncomingText(text)
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
                if (_state.value != ConnectionState.Revoked && _state.value != ConnectionState.Failed) {
                    _state.value = ConnectionState.Disconnected
                }
                onStatusLog("Connection closing: $reason")
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                _state.value = ConnectionState.Failed
                onStatusLog("Connection failed: ${t.message ?: "TLS/Network error"}")
            }
        })
    }

    fun sendPing(): Boolean {
        val id = UUID.randomUUID().toString()
        pendingPings[id] = System.nanoTime()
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

    fun disconnect() {
        disconnectInternal(keepTargets = false)
    }

    private fun disconnectInternal(keepTargets: Boolean) {
        webSocket?.close(1000, "Client disconnecting")
        webSocket = null
        client?.dispatcher?.executorService?.shutdown()
        client?.connectionPool?.evictAll()
        client = null
        pendingPings.clear()
        if (!keepTargets) {
            pendingPairing = null
            targetPairedHost = null
            activeTlsPin = null
        }
        _state.value = ConnectionState.Disconnected
    }

    private fun sendEnvelope(envelope: ProtocolEnvelope): Boolean {
        val ws = webSocket ?: return false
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

    private fun handleIncomingText(text: String) {
        val env = runCatching { ProtocolJson.json.decodeFromString<ProtocolEnvelope>(text) }.getOrNull()
        if (env == null || !ProtocolValidator.validateEnvelope(env).isValid) {
            onStatusLog("Received invalid protocol envelope.")
            return
        }

        when (env.type) {
            MessageTypes.WELCOME -> handleWelcome(env)
            MessageTypes.AUTH_CHALLENGE -> handleAuthChallenge(env)
            MessageTypes.AUTH_OK -> handleAuthOk(env)
            MessageTypes.PAIR_CHALLENGE -> handlePairChallenge(env)
            MessageTypes.PAIR_ACK -> handlePairAck(env)
            MessageTypes.PONG -> {
                val sentNanos = env.replyTo?.let { pendingPings.remove(it) }
                if (sentNanos != null) {
                    _lastRttMs.value = (System.nanoTime() - sentNanos) / 1_000_000L
                }
                onStatusLog("Pong received (RTT: ${_lastRttMs.value ?: "?"} ms)")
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
                    val isRevoked = err.code == "forbidden" && err.message.contains("revoked", ignoreCase = true)
                    if (isRevoked) {
                        _state.value = ConnectionState.Revoked
                        onStatusLog("Host error [${err.code}]: ${err.message}")
                        webSocket?.close(1008, "Device revoked")
                    } else if (_state.value == ConnectionState.Authenticating
                        || err.code == "unauthorized"
                        || err.code == "pairing_rejected"
                        || err.code == "pairing_expired"
                    ) {
                        _state.value = ConnectionState.Failed
                        pendingPairing = null
                        onStatusLog("Authentication/pairing failed [${err.code}]: ${err.message}")
                        webSocket?.close(1008, err.code)
                    } else {
                        onStatusLog("Host error [${err.code}]: ${err.message}")
                    }
                }
            }
        }
    }

    private fun handleWelcome(env: ProtocolEnvelope) {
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
            _state.value = ConnectionState.Failed
            onStatusLog(neg.errorMessage ?: "Incompatible protocol version.")
            return
        }
        _state.value = ConnectionState.Authenticating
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

    private fun handlePairAck(env: ProtocolEnvelope) {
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
        pendingPairing = null
        targetPairedHost = record
        _state.value = ConnectionState.PairedReady
        onStatusLog("Paired with ${ack.hostName}! State: PairedReady.")
    }

    private fun handleAuthChallenge(env: ProtocolEnvelope) {
        if (pendingPairing != null) {
            // Pairing flow is active on this connection; ignore initial auth.challenge.
            return
        }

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

    private fun handleAuthOk(env: ProtocolEnvelope) {
        val ok = env.payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<AuthOkPayload>(it) }.getOrNull() }
            ?: return
        if (ok.deviceId == identity.deviceId) {
            _state.value = ConnectionState.PairedReady
            onStatusLog("Authenticated with ${targetPairedHost?.hostName ?: ok.serverDeviceId}. State: PairedReady.")
        }
    }
}
