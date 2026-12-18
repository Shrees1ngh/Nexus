package com.nexus.android.pcremote

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PcRemoteAckStatuses
import com.nexus.android.protocol.PcRemoteActions
import com.nexus.android.protocol.PcRemoteButtons
import com.nexus.android.protocol.PcRemoteCommandAckPayload
import com.nexus.android.protocol.PcRemoteCommandPayload
import com.nexus.android.protocol.PcRemotePeer
import com.nexus.android.protocol.PcRemoteProtocolBounds
import com.nexus.android.protocol.PcRemoteProtocolValidator
import com.nexus.android.protocol.PcRemoteRequestPayload
import com.nexus.android.protocol.PcRemoteStatePayload
import com.nexus.android.protocol.PcRemoteStatusPayload
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.time.Instant
import java.util.UUID

data class PcRemoteUiState(
    val isConnected: Boolean = false,
    val peerSupported: Boolean = false,
    val isEnabledOnPc: Boolean = false,
    val hostName: String? = null,
    val volumePercent: Int = 0,
    val isMuted: Boolean = false,
    val allowPowerActions: Boolean = true,
    val isRingingPc: Boolean = false,
    val canHibernate: Boolean = false,
    val endpointHint: String? = null,
    val lastFeedback: String? = null,
    val lastFeedbackIsError: Boolean = false
)

class PcRemoteController(
    private val activePeer: () -> PcRemotePeer?,
    private val sendSerializedEnvelope: (PcRemotePeer, String) -> Boolean,
    private val hostDisplayName: (String) -> String = { "Windows PC" },
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    private val lock = Any()
    private val _uiState = MutableStateFlow(PcRemoteUiState())
    val uiState: StateFlow<PcRemoteUiState> = _uiState.asStateFlow()

    private var currentSessionKey: String? = null
    private var lastIncomingSeq: Long = 0L

    fun onSessionChanged(peer: PcRemotePeer?) {
        val nextKey = peer?.let { "${it.id}#${it.session}" }
        synchronized(lock) {
            if (currentSessionKey == nextKey && peer != null) return
            currentSessionKey = nextKey
            lastIncomingSeq = 0L
        }

        if (peer == null) {
            _uiState.value = PcRemoteUiState()
            return
        }

        _uiState.value = PcRemoteUiState(
            isConnected = true,
            peerSupported = peer.supported,
            isEnabledOnPc = false,
            hostName = hostDisplayName(peer.id),
            lastFeedback = if (peer.supported) {
                "Waiting for PC Remote status from ${hostDisplayName(peer.id)}..."
            } else {
                "Update Nexus on Windows to use PC Remote."
            }
        )
        if (peer.supported) {
            requestRefresh()
        }
    }

    fun requestRefresh() {
        val peer = activePeer() ?: return
        if (!peer.supported) return
        val sessionId = "${peer.id}-${peer.session}"
        sendEnvelope(
            peer,
            MessageTypes.PC_REMOTE_REQUEST,
            ProtocolJson.json.encodeToJsonElement(PcRemoteRequestPayload(sessionId = sessionId))
        )
    }

    fun handleIncomingControlMessage(
        peer: PcRemotePeer,
        type: String,
        payload: JsonElement?
    ) {
        if (!peer.supported) return
        when (type) {
            MessageTypes.PC_REMOTE_STATUS -> {
                val status = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<PcRemoteStatusPayload>(it) }.getOrNull()
                }
                if (status == null || !PcRemoteProtocolValidator.validateStatus(status).isValid) return
                synchronized(lock) {
                    if (status.sequenceNumber <= lastIncomingSeq) return
                    lastIncomingSeq = status.sequenceNumber
                }
                _uiState.update { current ->
                    current.copy(
                        isConnected = true,
                        peerSupported = true,
                        isEnabledOnPc = status.enabledForDevice,
                        hostName = hostDisplayName(peer.id),
                        lastFeedback = if (status.enabledForDevice) {
                            "PC Remote active for ${hostDisplayName(peer.id)}."
                        } else {
                            "Permission required: enable 'PC remote' for this phone on ${hostDisplayName(peer.id)}."
                        },
                        lastFeedbackIsError = !status.enabledForDevice
                    )
                }
            }

            MessageTypes.PC_REMOTE_STATE -> {
                val state = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<PcRemoteStatePayload>(it) }.getOrNull()
                }
                if (state == null || !PcRemoteProtocolValidator.validateState(state).isValid) return
                synchronized(lock) {
                    if (state.sequenceNumber <= lastIncomingSeq) return
                    lastIncomingSeq = state.sequenceNumber
                }
                _uiState.update { current ->
                    current.copy(
                        isConnected = true,
                        peerSupported = true,
                        isEnabledOnPc = state.canControlInput,
                        hostName = state.hostName,
                        volumePercent = state.volumePercent,
                        isMuted = state.isMuted,
                        allowPowerActions = state.allowPowerActions,
                        isRingingPc = state.isRinging,
                        canHibernate = state.canHibernate,
                        endpointHint = state.endpointHint ?: current.endpointHint
                    )
                }
            }

            MessageTypes.PC_REMOTE_COMMAND_ACK -> {
                val ack = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<PcRemoteCommandAckPayload>(it) }.getOrNull()
                } ?: return
                _uiState.update { current ->
                    current.copy(
                        isEnabledOnPc = if (ack.status == PcRemoteAckStatuses.DISABLED &&
                            ack.action !in setOf(
                                PcRemoteActions.SLEEP_PC,
                                PcRemoteActions.HIBERNATE_PC,
                                PcRemoteActions.RESTART_PC,
                                PcRemoteActions.SHUTDOWN_PC
                            )
                        ) false else current.isEnabledOnPc,
                        allowPowerActions = if (ack.status == PcRemoteAckStatuses.DISABLED &&
                            ack.action in setOf(
                                PcRemoteActions.SLEEP_PC,
                                PcRemoteActions.HIBERNATE_PC,
                                PcRemoteActions.RESTART_PC,
                                PcRemoteActions.SHUTDOWN_PC
                            )
                        ) false else current.allowPowerActions,
                        isRingingPc = when {
                            ack.action == PcRemoteActions.RING_PC && ack.status == PcRemoteAckStatuses.EXECUTED -> true
                            ack.action == PcRemoteActions.STOP_RING_PC && ack.status == PcRemoteAckStatuses.EXECUTED -> false
                            else -> current.isRingingPc
                        },
                        volumePercent = ack.volumePercent ?: current.volumePercent,
                        isMuted = ack.isMuted ?: current.isMuted,
                        lastFeedback = if (ack.status != PcRemoteAckStatuses.EXECUTED || !ack.detail.isNullOrBlank()) {
                            ack.detail ?: ack.status
                        } else {
                            current.lastFeedback
                        },
                        lastFeedbackIsError = ack.status != PcRemoteAckStatuses.EXECUTED
                    )
                }
                if (ack.status != PcRemoteAckStatuses.EXECUTED) {
                    onDiagnosticLog("[PcRemote] ${ack.action}: ${ack.status} (${ack.detail ?: ""})")
                }
            }
        }
    }

    fun movePointer(dx: Int, dy: Int): Boolean = sendCommand(
        PcRemoteActions.POINTER_MOVE,
        dx = dx.coerceIn(-PcRemoteProtocolBounds.MAX_POINTER_DELTA, PcRemoteProtocolBounds.MAX_POINTER_DELTA),
        dy = dy.coerceIn(-PcRemoteProtocolBounds.MAX_POINTER_DELTA, PcRemoteProtocolBounds.MAX_POINTER_DELTA)
    )

    fun click(button: String = PcRemoteButtons.LEFT, doubleClick: Boolean = false): Boolean =
        sendCommand(PcRemoteActions.POINTER_CLICK, button = button, doubleClick = doubleClick)

    fun scroll(dx: Int, dy: Int): Boolean = sendCommand(
        PcRemoteActions.POINTER_SCROLL,
        dx = dx.coerceIn(-PcRemoteProtocolBounds.MAX_SCROLL_DELTA, PcRemoteProtocolBounds.MAX_SCROLL_DELTA),
        dy = dy.coerceIn(-PcRemoteProtocolBounds.MAX_SCROLL_DELTA, PcRemoteProtocolBounds.MAX_SCROLL_DELTA)
    )

    fun typeText(text: String): Boolean {
        val chunks = PcRemoteLiveTyping.chunkTextSafely(text)
        if (chunks.isEmpty()) return false
        for (chunk in chunks) {
            if (!sendCommand(PcRemoteActions.TYPE_TEXT, text = chunk)) {
                return false
            }
        }
        return true
    }

    fun tapKey(key: String): Boolean = sendCommand(PcRemoteActions.KEY_TAP, key = key)

    fun sendPresentation(cmd: String): Boolean = sendCommand(PcRemoteActions.PRESENTATION, text = cmd)

    fun setVolume(percent: Int): Boolean = sendCommand(PcRemoteActions.SET_VOLUME, percent = percent.coerceIn(0, 100))

    fun toggleMute(): Boolean = sendCommand(PcRemoteActions.TOGGLE_MUTE)

    fun lockWorkstationConfirmed(): Boolean = sendCommand(PcRemoteActions.LOCK_PC, confirmed = true)

    fun findPc(): Boolean = sendCommand(PcRemoteActions.FIND_PC)

    fun ringPc(): Boolean = sendCommand(PcRemoteActions.RING_PC)

    fun stopRingPc(): Boolean = sendCommand(PcRemoteActions.STOP_RING_PC)

    fun sleepPcConfirmed(): Boolean = sendCommand(PcRemoteActions.SLEEP_PC, confirmed = true)

    fun hibernatePcConfirmed(): Boolean = sendCommand(PcRemoteActions.HIBERNATE_PC, confirmed = true)

    fun restartPcConfirmed(): Boolean = sendCommand(PcRemoteActions.RESTART_PC, confirmed = true)

    fun shutdownPcConfirmed(): Boolean = sendCommand(PcRemoteActions.SHUTDOWN_PC, confirmed = true)

    private fun sendCommand(
        action: String,
        dx: Int = 0,
        dy: Int = 0,
        button: String? = null,
        doubleClick: Boolean = false,
        text: String? = null,
        key: String? = null,
        percent: Int? = null,
        confirmed: Boolean = false
    ): Boolean {
        val peer = activePeer() ?: return false
        if (!peer.supported) return false
        val sessionId = "${peer.id}-${peer.session}"
        val cmd = PcRemoteCommandPayload(
            sessionId = sessionId,
            action = action,
            dx = dx,
            dy = dy,
            button = button,
            doubleClick = doubleClick,
            text = text,
            key = key,
            percent = percent,
            confirmed = confirmed
        )
        if (!PcRemoteProtocolValidator.validateCommand(cmd).isValid) return false
        return sendEnvelope(
            peer,
            MessageTypes.PC_REMOTE_COMMAND,
            ProtocolJson.json.encodeToJsonElement(cmd)
        )
    }

    private fun sendEnvelope(peer: PcRemotePeer, type: String, payload: JsonElement): Boolean {
        val env = ProtocolEnvelope(
            v = 1,
            type = type,
            id = UUID.randomUUID().toString(),
            timestampUtc = Instant.now().toString(),
            payload = payload
        )
        val rawJson = ProtocolJson.json.encodeToString(env)
        if (rawJson.toByteArray(Charsets.UTF_8).size > PcRemoteProtocolBounds.MAX_ENVELOPE_BYTES) return false
        return sendSerializedEnvelope(peer, rawJson)
    }
}
