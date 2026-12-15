package com.nexus.android.controls

import com.nexus.android.protocol.DeviceAudioRoutes
import com.nexus.android.protocol.DeviceControlAckStatuses
import com.nexus.android.protocol.DeviceControlsCommandAckPayload
import com.nexus.android.protocol.DeviceControlsCommandPayload
import com.nexus.android.protocol.DeviceControlsProtocolBounds
import com.nexus.android.protocol.DeviceControlsProtocolValidator
import com.nexus.android.protocol.DeviceControlsRequestPayload
import com.nexus.android.protocol.DeviceControlsRequestReasons
import com.nexus.android.protocol.DeviceControlsSharingStatuses
import com.nexus.android.protocol.DeviceControlsStatePayload
import com.nexus.android.protocol.DeviceControlsStatusPayload
import com.nexus.android.protocol.DeviceControlsStatusReasons
import com.nexus.android.protocol.DeviceRingModes
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.NotificationProtocolValidator
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolEnvelopeSerializer
import com.nexus.android.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.time.Instant
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

data class DeviceControlsPeer(
    val id: String,
    val session: Long,
    val supported: Boolean
)

data class DeviceControlsUiState(
    val activeHostId: String? = null,
    val sharingEnabledForActiveHost: Boolean = false,
    val peerSupportsDeviceControls: Boolean = false,
    val writeSettingsGranted: Boolean = false,
    val dndAccessGranted: Boolean = false,
    val mediaVolume: Int = 0,
    val mediaVolumeMax: Int = 15,
    val brightnessPercent: Int? = null,
    val audioRoute: String = DeviceAudioRoutes.UNKNOWN,
    val dndEnabled: Boolean = false,
    val torchSupported: Boolean = false,
    val torchEnabled: Boolean = false,
    val ringMode: String = DeviceRingModes.UNKNOWN,
    val lastError: String? = null
)

/**
 * Serialized Android manager for `device.controls.v1`:
 * per-host opt-in (default false), 120ms coalesced OS state push, unidirectional `sendLock`
 * over session-scoped monotonic `sequenceNumber`, command execution & `replyTo`-correlated acks.
 */
class DeviceControlsManager(
    private val gateway: DeviceControlsOsGateway,
    private val activePeer: () -> DeviceControlsPeer?,
    private val sendSerializedEnvelope: (peer: DeviceControlsPeer, rawJson: String) -> Boolean,
    private val isSharingEnabledForHost: (hostId: String) -> Boolean,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val onDiagnosticLog: (String) -> Unit = {},
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "nexus-device-controls-mgr").apply { isDaemon = true }
    }
) {

    companion object {
        const val COALESCE_WINDOW_MS = 120L
        const val REFRESH_COOLDOWN_MS = 2_000L
    }

    private data class StatusSnapshot(
        val sharingEnabled: Boolean,
        val writeSettingsGranted: Boolean,
        val dndAccessGranted: Boolean
    )

    private class SessionRuntime(val peer: DeviceControlsPeer) {
        var nextSequence: Long = 1L
        var lastStatus: StatusSnapshot? = null
        var lastStatePayload: DeviceControlsStatePayload? = null
        var lastRefreshRequestMs: Long = Long.MIN_VALUE
    }

    private val _uiState = MutableStateFlow(DeviceControlsUiState())
    val uiState: StateFlow<DeviceControlsUiState> = _uiState.asStateFlow()

    private val sendLock = Any()

    private var currentSession: SessionRuntime? = null
    private var isObservingOs = false
    private var pendingCoalesceFuture: ScheduledFuture<*>? = null
    private var lastError: String? = null

    @Volatile
    private var shutdownStarted = false

    fun onSessionChanged(newPeer: DeviceControlsPeer?) {
        if (shutdownStarted) return
        if (newPeer == null) {
            gateway.stopObserving()
        }
        enqueue {
            if (shutdownStarted) return@enqueue
            reconcileSessionLocked(newPeer)
        }
    }

    fun refreshEnvironmentAndSettings(forceStateResync: Boolean = false) {
        if (shutdownStarted) return
        enqueue {
            if (shutdownStarted) return@enqueue
            val session = currentSession ?: run {
                publishUiStateLocked(null, null)
                return@enqueue
            }
            reconcileObservationAndPushLocked(
                session = session,
                reason = null,
                forceStatus = false,
                forceStateResync = forceStateResync
            )
        }
    }

    fun handleIncomingControlMessage(
        peer: DeviceControlsPeer,
        type: String,
        envelopeId: String,
        payload: JsonElement?
    ) {
        if (shutdownStarted) return
        when (type) {
            MessageTypes.DEVICE_CONTROLS_COMMAND -> {
                val cmd = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<DeviceControlsCommandPayload>(it) }.getOrNull()
                }
                val valid = DeviceControlsProtocolValidator.validateCommand(cmd, envelopeId)
                enqueue {
                    if (shutdownStarted) return@enqueue
                    val session = currentSession ?: return@enqueue
                    if (session.peer != peer || !peer.supported) return@enqueue
                    if (!valid.isValid || cmd == null) {
                        if (cmd != null && cmd.target.isNotBlank()) {
                            emitCommandAckLocked(
                                session = session,
                                replyTo = envelopeId,
                                target = cmd.target,
                                status = DeviceControlAckStatuses.INVALID_PARAMETER,
                                detail = valid.errorMessage
                            )
                        }
                        onDiagnosticLog("[DeviceControls] Rejected invalid command (${valid.errorCode}).")
                        return@enqueue
                    }
                    handleValidatedCommandLocked(session, envelopeId, cmd)
                }
            }

            MessageTypes.DEVICE_CONTROLS_REQUEST -> {
                val req = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<DeviceControlsRequestPayload>(it) }.getOrNull()
                }
                val valid = DeviceControlsProtocolValidator.validateRequest(req, envelopeId)
                if (!valid.isValid || req == null) return
                enqueue {
                    if (shutdownStarted) return@enqueue
                    val session = currentSession ?: return@enqueue
                    if (session.peer != peer || !peer.supported) return@enqueue
                    handleValidatedRequestLocked(session, req)
                }
            }
        }
    }

    fun shutdown() {
        shutdownStarted = true
        runCatching { gateway.stopObserving() }
        enqueueForce {
            cancelCoalesceLocked()
            currentSession = null
            isObservingOs = false
            publishUiStateLocked(null, null)
        }
        scheduler.shutdown()
    }

    private fun enqueue(block: () -> Unit) {
        if (shutdownStarted || scheduler.isShutdown) return
        runCatching { scheduler.execute(block) }
    }

    private fun enqueueForce(block: () -> Unit) {
        if (scheduler.isShutdown) return
        runCatching { scheduler.execute(block) }
    }

    private fun reconcileSessionLocked(rawPeer: DeviceControlsPeer?) {
        val peer = rawPeer ?: activePeer()
        if (peer == null) {
            cancelCoalesceLocked()
            gateway.stopObserving()
            isObservingOs = false
            currentSession = null
            publishUiStateLocked(null, null)
            return
        }

        val existing = currentSession
        if (existing != null && existing.peer == peer) {
            reconcileObservationAndPushLocked(existing, reason = null, forceStatus = false)
            return
        }

        cancelCoalesceLocked()
        gateway.stopObserving()
        isObservingOs = false

        val fresh = SessionRuntime(peer)
        currentSession = fresh
        reconcileObservationAndPushLocked(fresh, reason = DeviceControlsStatusReasons.SESSION_START, forceStatus = peer.supported)
    }

    private fun reconcileObservationAndPushLocked(
        session: SessionRuntime,
        reason: String?,
        forceStatus: Boolean,
        forceStateResync: Boolean = false
    ) {
        if (!session.peer.supported) {
            cancelCoalesceLocked()
            gateway.stopObserving()
            isObservingOs = false
            session.lastStatePayload = null
            publishUiStateLocked(session, null)
            return
        }

        val statusSnap = StatusSnapshot(
            sharingEnabled = isSharingEnabledForHost(session.peer.id),
            writeSettingsGranted = gateway.isWriteSettingsGranted(),
            dndAccessGranted = gateway.isDndAccessGranted()
        )
        val prevStatus = session.lastStatus
        val statusChanged = prevStatus != statusSnap
        val effectiveReason = reason ?: when {
            prevStatus == null -> DeviceControlsStatusReasons.SESSION_START
            prevStatus.sharingEnabled && !statusSnap.sharingEnabled -> DeviceControlsStatusReasons.USER_DISABLED
            !prevStatus.sharingEnabled && statusSnap.sharingEnabled -> DeviceControlsStatusReasons.USER_ENABLED
            else -> DeviceControlsStatusReasons.PERMISSIONS_CHANGED
        }

        if (statusChanged || forceStatus) {
            emitStatusLocked(session, statusSnap, effectiveReason)
        }

        if (!statusSnap.sharingEnabled) {
            cancelCoalesceLocked()
            if (isObservingOs) {
                gateway.stopObserving()
                isObservingOs = false
            }
            session.lastStatePayload = null
            publishUiStateLocked(session, null)
            return
        }

        val startedNow = if (!isObservingOs) {
            val ok = gateway.startObserving { scheduleCoalescedSync() }
            isObservingOs = ok
            lastError = if (ok) null else "Unable to observe phone controls."
            ok
        } else {
            false
        }

        if (isObservingOs && (startedNow || statusChanged || forceStateResync || session.lastStatePayload == null)) {
            captureAndEmitStateLocked(session, forceEmit = true)
        } else {
            val latest = runCatching { gateway.readState() }.getOrNull()
            publishUiStateLocked(session, latest)
        }
    }

    private fun scheduleCoalescedSync() {
        if (shutdownStarted || scheduler.isShutdown) return
        enqueue {
            if (shutdownStarted) return@enqueue
            pendingCoalesceFuture?.cancel(false)
            pendingCoalesceFuture = runCatching {
                scheduler.schedule({
                    enqueue {
                        if (shutdownStarted) return@enqueue
                        val session = currentSession ?: return@enqueue
                        if (session.peer.supported && isSharingEnabledForHost(session.peer.id) && isObservingOs) {
                            val newPermStatus = StatusSnapshot(
                                sharingEnabled = true,
                                writeSettingsGranted = gateway.isWriteSettingsGranted(),
                                dndAccessGranted = gateway.isDndAccessGranted()
                            )
                            if (newPermStatus != session.lastStatus) {
                                emitStatusLocked(session, newPermStatus, DeviceControlsStatusReasons.PERMISSIONS_CHANGED)
                            }
                            captureAndEmitStateLocked(session, forceEmit = false)
                        }
                    }
                }, COALESCE_WINDOW_MS, TimeUnit.MILLISECONDS)
            }.getOrNull()
        }
    }

    private fun cancelCoalesceLocked() {
        pendingCoalesceFuture?.cancel(false)
        pendingCoalesceFuture = null
    }

    private fun captureAndEmitStateLocked(session: SessionRuntime, forceEmit: Boolean): OsDeviceControlsSnapshot? {
        if (!isSharingEnabledForHost(session.peer.id)) return null
        val os = runCatching { gateway.readState() }.getOrNull() ?: return null

        val prev = session.lastStatePayload
        val isDuplicate = !forceEmit &&
            prev != null &&
            prev.mediaVolume == os.mediaVolume &&
            prev.mediaVolumeMax == os.mediaVolumeMax &&
            prev.mediaMuted == os.mediaMuted &&
            prev.brightnessPercent == os.brightnessPercent &&
            prev.brightnessAuto == os.brightnessAuto &&
            prev.brightnessWritable == os.brightnessWritable &&
            prev.audioRoute == os.audioRoute &&
            prev.inCallRoutingSupported == os.inCallRoutingSupported &&
            prev.dndEnabled == os.dndEnabled &&
            prev.dndAccessGranted == os.dndAccessGranted &&
            prev.torchSupported == os.torchSupported &&
            prev.torchAvailable == os.torchAvailable &&
            prev.torchEnabled == os.torchEnabled &&
            prev.ringMode == os.ringMode

        if (!isDuplicate) {
            val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
            var sentOk = false
            var committedPayload: DeviceControlsStatePayload? = null
            synchronized(sendLock) {
                if (currentSession !== session || activePeer() != session.peer) return@synchronized
                val seq = session.nextSequence
                val payload = DeviceControlsStatePayload(
                    sequenceNumber = seq,
                    capturedAtUtc = nowIso,
                    mediaVolume = os.mediaVolume,
                    mediaVolumeMax = os.mediaVolumeMax,
                    mediaMuted = os.mediaMuted,
                    brightnessPercent = os.brightnessPercent,
                    brightnessAuto = os.brightnessAuto,
                    brightnessWritable = os.brightnessWritable,
                    audioRoute = os.audioRoute,
                    inCallRoutingSupported = os.inCallRoutingSupported,
                    dndEnabled = os.dndEnabled,
                    dndAccessGranted = os.dndAccessGranted,
                    torchSupported = os.torchSupported,
                    torchAvailable = os.torchAvailable,
                    torchEnabled = os.torchEnabled,
                    ringMode = os.ringMode
                )
                val env = ProtocolEnvelope(
                    v = 1,
                    type = MessageTypes.DEVICE_CONTROLS_STATE,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = nowIso,
                    payload = ProtocolJson.json.encodeToJsonElement(payload)
                )
                val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(env, DeviceControlsProtocolBounds.MAX_ENVELOPE_BYTES)
                val rawJson = serialized.rawJson
                if (serialized.isValid && rawJson != null && sendSerializedEnvelope(session.peer, rawJson)) {
                    session.nextSequence = seq + 1L
                    committedPayload = payload
                    sentOk = true
                }
            }
            if (sentOk) {
                session.lastStatePayload = committedPayload
                lastError = null
            } else {
                onDiagnosticLog("[DeviceControls] Failed to enqueue device.controls.state.")
            }
        }

        publishUiStateLocked(session, os)
        return os
    }

    private fun handleValidatedCommandLocked(
        session: SessionRuntime,
        envelopeId: String,
        cmd: DeviceControlsCommandPayload
    ) {
        if (!isSharingEnabledForHost(session.peer.id)) {
            emitCommandAckLocked(
                session = session,
                replyTo = envelopeId,
                target = cmd.target,
                status = DeviceControlAckStatuses.DISABLED,
                detail = "Phone controls sharing is off on this phone."
            )
            return
        }

        val result = gateway.executeCommand(
            target = cmd.target,
            action = cmd.action,
            intValue = cmd.intValue,
            boolValue = cmd.boolValue,
            modeValue = cmd.modeValue
        )
        emitCommandAckLocked(
            session = session,
            replyTo = envelopeId,
            target = cmd.target,
            status = result.status,
            detail = result.detail
        )
        onDiagnosticLog("[DeviceControls] target=${cmd.target} action=${cmd.action} status=${result.status}")

        if (result.status == DeviceControlAckStatuses.EXECUTED ||
            result.status == DeviceControlAckStatuses.PERMISSION_DENIED ||
            result.status == DeviceControlAckStatuses.BUSY
        ) {
            captureAndEmitStateLocked(session, forceEmit = true)
        }
    }

    private fun handleValidatedRequestLocked(session: SessionRuntime, req: DeviceControlsRequestPayload) {
        val now = nowMs()
        if (req.reason != DeviceControlsRequestReasons.USER_ENABLED &&
            session.lastRefreshRequestMs != Long.MIN_VALUE &&
            now - session.lastRefreshRequestMs < REFRESH_COOLDOWN_MS
        ) {
            return
        }
        session.lastRefreshRequestMs = now

        val statusSnap = StatusSnapshot(
            sharingEnabled = isSharingEnabledForHost(session.peer.id),
            writeSettingsGranted = gateway.isWriteSettingsGranted(),
            dndAccessGranted = gateway.isDndAccessGranted()
        )
        emitStatusLocked(session, statusSnap, DeviceControlsStatusReasons.STATE_CHANGED)
        if (statusSnap.sharingEnabled && isObservingOs) {
            captureAndEmitStateLocked(session, forceEmit = true)
        }
    }

    private fun emitStatusLocked(session: SessionRuntime, status: StatusSnapshot, reason: String) {
        val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
        var sent = false
        synchronized(sendLock) {
            if (currentSession !== session || activePeer() != session.peer) return@synchronized
            val seq = session.nextSequence
            val payload = DeviceControlsStatusPayload(
                sequenceNumber = seq,
                capturedAtUtc = nowIso,
                status = if (status.sharingEnabled) DeviceControlsSharingStatuses.ENABLED else DeviceControlsSharingStatuses.DISABLED,
                writeSettingsGranted = status.writeSettingsGranted,
                dndAccessGranted = status.dndAccessGranted,
                reason = reason
            )
            val env = ProtocolEnvelope(
                v = 1,
                type = MessageTypes.DEVICE_CONTROLS_STATUS,
                id = UUID.randomUUID().toString(),
                timestampUtc = nowIso,
                payload = ProtocolJson.json.encodeToJsonElement(payload)
            )
            val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(env, DeviceControlsProtocolBounds.MAX_ENVELOPE_BYTES)
            val rawJson = serialized.rawJson
            if (serialized.isValid && rawJson != null && sendSerializedEnvelope(session.peer, rawJson)) {
                session.nextSequence = seq + 1L
                sent = true
            }
        }
        if (sent) {
            session.lastStatus = status
        }
    }

    private fun emitCommandAckLocked(
        session: SessionRuntime,
        replyTo: String,
        target: String,
        status: String,
        detail: String?
    ) {
        val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
        val safeDetail = detail?.let {
            NotificationProtocolValidator.sanitizeSingleLineLabel(it)
                .take(DeviceControlsProtocolBounds.MAX_DETAIL_LENGTH)
                .ifEmpty { null }
        }
        synchronized(sendLock) {
            if (currentSession !== session || activePeer() != session.peer) return@synchronized
            val seq = session.nextSequence
            val payload = DeviceControlsCommandAckPayload(
                sequenceNumber = seq,
                capturedAtUtc = nowIso,
                target = target,
                status = status,
                detail = safeDetail
            )
            val env = ProtocolEnvelope(
                v = 1,
                type = MessageTypes.DEVICE_CONTROLS_COMMAND_ACK,
                id = UUID.randomUUID().toString(),
                timestampUtc = nowIso,
                payload = ProtocolJson.json.encodeToJsonElement(payload),
                replyTo = replyTo
            )
            val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(env, DeviceControlsProtocolBounds.MAX_ENVELOPE_BYTES)
            val rawJson = serialized.rawJson
            if (serialized.isValid && rawJson != null && sendSerializedEnvelope(session.peer, rawJson)) {
                session.nextSequence = seq + 1L
            }
        }
    }

    private fun publishUiStateLocked(session: SessionRuntime?, os: OsDeviceControlsSnapshot?) {
        val hostId = session?.peer?.id
        val enabled = hostId != null && isSharingEnabledForHost(hostId)
        val writeGranted = gateway.isWriteSettingsGranted()
        val dndGranted = gateway.isDndAccessGranted()
        _uiState.value = DeviceControlsUiState(
            activeHostId = hostId,
            sharingEnabledForActiveHost = enabled,
            peerSupportsDeviceControls = session?.peer?.supported == true,
            writeSettingsGranted = writeGranted,
            dndAccessGranted = dndGranted,
            mediaVolume = os?.mediaVolume ?: 0,
            mediaVolumeMax = os?.mediaVolumeMax ?: 15,
            brightnessPercent = os?.brightnessPercent,
            audioRoute = os?.audioRoute ?: DeviceAudioRoutes.UNKNOWN,
            dndEnabled = os?.dndEnabled ?: false,
            torchSupported = os?.torchSupported ?: false,
            torchEnabled = os?.torchEnabled ?: false,
            ringMode = os?.ringMode ?: DeviceRingModes.UNKNOWN,
            lastError = lastError
        )
    }
}
