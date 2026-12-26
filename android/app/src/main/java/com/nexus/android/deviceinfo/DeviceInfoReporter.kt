package com.nexus.android.deviceinfo

import com.nexus.android.protocol.DeviceInfoPayload
import com.nexus.android.protocol.DeviceInfoProtocolValidator
import com.nexus.android.protocol.DeviceInfoRequestPayload
import com.nexus.android.protocol.DeviceInfoStatusPayload
import com.nexus.android.protocol.DeviceInfoStatusReasons
import com.nexus.android.protocol.DeviceInfoStatuses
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
import kotlin.math.abs

data class DeviceTelemetryPeer(
    val id: String,
    val session: Long,
    val supported: Boolean
)

data class DeviceTelemetryUiState(
    val activeHostId: String? = null,
    val sharingEnabledForActiveHost: Boolean = true,
    val peerSupportsTelemetry: Boolean = false,
    val isTransmitting: Boolean = false,
    val status: String = DeviceInfoStatuses.DISABLED,
    val lastSnapshot: DeviceTelemetrySnapshot? = null,
    val lastSentAtUtc: String? = null,
    val lastError: String? = null
)

/**
 * Coordinates event-driven Android device & battery telemetry reporting over `device.info.v1`.
 * Serializes all mutable state onto a dedicated executor and registers OS listeners exclusively
 * while an authenticated `PairedReady` session is active, capable, and opted in for that host.
 */
class DeviceInfoReporter(
    private val provider: DeviceInfoProvider,
    private val observation: DeviceTelemetryObservation,
    private val activePeer: () -> DeviceTelemetryPeer?,
    private val sendSerializedEnvelope: (peer: DeviceTelemetryPeer, rawJson: String) -> Boolean,
    private val isTelemetryEnabledForHost: (hostId: String) -> Boolean,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val onDiagnosticLog: (String) -> Unit = {},
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "nexus-device-info").apply { isDaemon = true }
    }
) {
    companion object {
        const val MIN_UPDATE_INTERVAL_MS = 2_000L
        const val MANUAL_REFRESH_COOLDOWN_MS = 3_000L
        const val THERMAL_DELTA_THRESHOLD_CELSIUS = 0.5
        const val STORAGE_DELTA_THRESHOLD_BYTES = 64L * 1024L * 1024L
    }

    private val _uiState = MutableStateFlow(DeviceTelemetryUiState())
    val uiState: StateFlow<DeviceTelemetryUiState> = _uiState.asStateFlow()

    // Owned exclusively by `scheduler` thread.
    private var currentPeer: DeviceTelemetryPeer? = null
    private var sessionSequence = 0L
    private var lastSentTelemetry: DeviceTelemetrySnapshot? = null
    private var lastSentAtMs = 0L
    private var lastManualRefreshMs = Long.MIN_VALUE
    private var pendingFlushFuture: ScheduledFuture<*>? = null
    private var isObservationActive = false
    private var lastError: String? = null

    fun onSessionChanged(newPeer: DeviceTelemetryPeer?) {
        if (newPeer == null) {
            // Stop OS receivers immediately without waiting for queued work when tearing down session.
            observation.stop()
        }
        enqueue { reconcileSessionLocked(newPeer) }
    }

    fun onEnvironmentChanged() {
        enqueue { handleEnvironmentChangedLocked() }
    }

    fun refreshSharingPreference() {
        enqueue { handleSharingPreferenceChangedLocked() }
    }

    fun handleIncomingControlMessage(
        peer: DeviceTelemetryPeer,
        type: String,
        envelopeId: String,
        payload: JsonElement?
    ) {
        if (type != MessageTypes.DEVICE_INFO_REQUEST) return
        val req = payload?.let {
            runCatching { ProtocolJson.json.decodeFromJsonElement<DeviceInfoRequestPayload>(it) }.getOrNull()
        }
        val valid = DeviceInfoProtocolValidator.validateRequest(req, envelopeId)
        if (!valid.isValid) {
            onDiagnosticLog("Rejected invalid device.info.request: ${valid.errorMessage ?: "invalid"}")
            return
        }
        enqueue { handleIncomingRequestLocked(peer, envelopeId) }
    }

    fun shutdown() {
        observation.stop()
        enqueue {
            cancelPendingFlushLocked()
            stopObservationLocked()
            resetSessionStateLocked(null)
            publishUiStateLocked(isEnabled = false)
        }
        scheduler.shutdown()
    }

    private fun enqueue(task: () -> Unit) {
        if (scheduler.isShutdown) return
        runCatching { scheduler.execute(task) }
    }

    private fun reconcileSessionLocked(rawPeer: DeviceTelemetryPeer?) {
        val peer = rawPeer ?: activePeer()
        if (peer == null) {
            cancelPendingFlushLocked()
            stopObservationLocked()
            resetSessionStateLocked(null)
            publishUiStateLocked(isEnabled = false)
            return
        }

        val sessionChanged = currentPeer == null ||
            currentPeer!!.id != peer.id ||
            currentPeer!!.session != peer.session

        if (!sessionChanged && currentPeer!!.supported == peer.supported) {
            return
        }

        cancelPendingFlushLocked()
        stopObservationLocked()
        resetSessionStateLocked(peer)

        if (!peer.supported) {
            publishUiStateLocked(isEnabled = isTelemetryEnabledForHost(peer.id))
            return
        }

        val enabled = isTelemetryEnabledForHost(peer.id)
        if (!enabled) {
            sendStatusLocked(peer, DeviceInfoStatuses.DISABLED, DeviceInfoStatusReasons.SESSION_START)
            publishUiStateLocked(isEnabled = false)
            return
        }

        startObservationLocked()
        val snapshot = provider.captureSnapshot()
        sendTelemetryLocked(peer, MessageTypes.DEVICE_INFO_SNAPSHOT, snapshot, replyTo = null)
        publishUiStateLocked(isEnabled = true)
    }

    private fun handleSharingPreferenceChangedLocked() {
        val peer = activePeer()
        if (peer == null) {
            stopObservationLocked()
            cancelPendingFlushLocked()
            resetSessionStateLocked(null)
            publishUiStateLocked(isEnabled = false)
            return
        }

        if (currentPeer == null || currentPeer!!.id != peer.id || currentPeer!!.session != peer.session) {
            reconcileSessionLocked(peer)
            return
        }

        if (!peer.supported) {
            stopObservationLocked()
            publishUiStateLocked(isEnabled = isTelemetryEnabledForHost(peer.id))
            return
        }

        val enabled = isTelemetryEnabledForHost(peer.id)
        if (!enabled) {
            cancelPendingFlushLocked()
            stopObservationLocked()
            lastSentTelemetry = null
            lastSentAtMs = 0L
            sendStatusLocked(peer, DeviceInfoStatuses.DISABLED, DeviceInfoStatusReasons.USER_DISABLED)
            publishUiStateLocked(isEnabled = false)
            return
        }

        val wasObserving = isObservationActive
        startObservationLocked()
        if (!wasObserving || lastSentTelemetry == null) {
            sendStatusLocked(peer, DeviceInfoStatuses.ENABLED, DeviceInfoStatusReasons.USER_ENABLED)
            val snapshot = provider.captureSnapshot()
            sendTelemetryLocked(peer, MessageTypes.DEVICE_INFO_SNAPSHOT, snapshot, replyTo = null)
        }
        publishUiStateLocked(isEnabled = true)
    }

    private fun handleEnvironmentChangedLocked() {
        val peer = activePeer()
        if (peer == null || peer != currentPeer || !peer.supported || !isTelemetryEnabledForHost(peer.id)) {
            stopObservationLocked()
            cancelPendingFlushLocked()
            if (peer == null) {
                resetSessionStateLocked(null)
                publishUiStateLocked(isEnabled = false)
            }
            return
        }

        val candidate = provider.captureSnapshot()
        val prev = lastSentTelemetry
        if (prev == null) {
            cancelPendingFlushLocked()
            sendTelemetryLocked(peer, MessageTypes.DEVICE_INFO_SNAPSHOT, candidate, replyTo = null)
            publishUiStateLocked(isEnabled = true)
            return
        }

        if (!hasMeaningfulChange(prev, candidate)) {
            return
        }

        val elapsed = nowMs() - lastSentAtMs
        if (elapsed >= MIN_UPDATE_INTERVAL_MS || elapsed < 0L) {
            cancelPendingFlushLocked()
            sendTelemetryLocked(peer, MessageTypes.DEVICE_INFO_UPDATE, candidate, replyTo = null)
            publishUiStateLocked(isEnabled = true)
        } else if (pendingFlushFuture == null || pendingFlushFuture!!.isDone) {
            val remainingMs = (MIN_UPDATE_INTERVAL_MS - elapsed).coerceAtLeast(1L)
            pendingFlushFuture = runCatching {
                scheduler.schedule({ flushCoalescedUpdateLocked() }, remainingMs, TimeUnit.MILLISECONDS)
            }.getOrNull()
        }
    }

    private fun flushCoalescedUpdateLocked() {
        pendingFlushFuture = null
        val peer = activePeer()
        if (peer == null || peer != currentPeer || !peer.supported || !isTelemetryEnabledForHost(peer.id)) {
            stopObservationLocked()
            return
        }
        val candidate = provider.captureSnapshot()
        val prev = lastSentTelemetry
        if (prev == null) {
            sendTelemetryLocked(peer, MessageTypes.DEVICE_INFO_SNAPSHOT, candidate, replyTo = null)
        } else if (hasMeaningfulChange(prev, candidate)) {
            sendTelemetryLocked(peer, MessageTypes.DEVICE_INFO_UPDATE, candidate, replyTo = null)
        }
        publishUiStateLocked(isEnabled = true)
    }

    private fun handleIncomingRequestLocked(peer: DeviceTelemetryPeer, requestId: String) {
        val livePeer = activePeer()
        if (livePeer == null || livePeer != peer || livePeer != currentPeer || !livePeer.supported) {
            return
        }

        if (!isTelemetryEnabledForHost(livePeer.id)) {
            sendStatusLocked(livePeer, DeviceInfoStatuses.DISABLED, DeviceInfoStatusReasons.USER_DISABLED)
            publishUiStateLocked(isEnabled = false)
            return
        }

        val now = nowMs()
        if (lastManualRefreshMs != Long.MIN_VALUE && (now - lastManualRefreshMs) in 0 until MANUAL_REFRESH_COOLDOWN_MS) {
            return
        }
        lastManualRefreshMs = now
        cancelPendingFlushLocked()
        val snapshot = provider.captureSnapshot()
        sendTelemetryLocked(livePeer, MessageTypes.DEVICE_INFO_SNAPSHOT, snapshot, replyTo = requestId)
        publishUiStateLocked(isEnabled = true)
    }

    private fun sendTelemetryLocked(
        peer: DeviceTelemetryPeer,
        messageType: String,
        snapshot: DeviceTelemetrySnapshot,
        replyTo: String?
    ): Boolean {
        val nextSeq = sessionSequence + 1L
        val now = nowMs()
        val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(now))
        val payload = DeviceInfoPayload(
            sequenceNumber = nextSeq,
            capturedAtUtc = nowIso,
            deviceName = snapshot.deviceName,
            manufacturer = snapshot.manufacturer,
            model = snapshot.model,
            androidVersion = snapshot.androidVersion,
            sdkInt = snapshot.sdkInt,
            batteryPresent = snapshot.batteryPresent,
            batteryPercent = snapshot.batteryPercent,
            chargingState = snapshot.chargingState,
            powerSource = snapshot.powerSource,
            batteryHealth = snapshot.batteryHealth,
            batteryTemperatureCelsius = snapshot.batteryTemperatureCelsius,
            powerSaveMode = snapshot.powerSaveMode,
            networkTransport = snapshot.networkTransport,
            storageTotalBytes = snapshot.storageTotalBytes,
            storageAvailableBytes = snapshot.storageAvailableBytes
        )
        val check = DeviceInfoProtocolValidator.validateDeviceInfo(payload)
        if (!check.isValid) {
            lastError = check.errorMessage
            onDiagnosticLog("Skipped invalid local telemetry snapshot: ${check.errorMessage}")
            return false
        }

        val env = ProtocolEnvelope(
            v = 1,
            type = messageType,
            id = UUID.randomUUID().toString(),
            timestampUtc = nowIso,
            payload = ProtocolJson.json.encodeToJsonElement(payload),
            replyTo = replyTo
        )
        val packed = ProtocolEnvelopeSerializer.serializeAndValidate(env)
        if (!packed.isValid || packed.rawJson == null) {
            lastError = packed.errorMessage
            onDiagnosticLog("Telemetry envelope failed size/envelope validation: ${packed.errorMessage}")
            return false
        }

        val sent = sendSerializedEnvelope(peer, packed.rawJson)
        if (sent) {
            sessionSequence = nextSeq
            lastSentTelemetry = snapshot
            lastSentAtMs = now
            lastError = null
        } else {
            lastError = "Transport rejected telemetry frame."
        }
        return sent
    }

    private fun sendStatusLocked(
        peer: DeviceTelemetryPeer,
        status: String,
        reason: String
    ): Boolean {
        val nextSeq = sessionSequence + 1L
        val now = nowMs()
        val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(now))
        val payload = DeviceInfoStatusPayload(
            sequenceNumber = nextSeq,
            capturedAtUtc = nowIso,
            status = status,
            reason = reason
        )
        val check = DeviceInfoProtocolValidator.validateStatus(payload)
        if (!check.isValid) return false

        val env = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.DEVICE_INFO_STATUS,
            id = UUID.randomUUID().toString(),
            timestampUtc = nowIso,
            payload = ProtocolJson.json.encodeToJsonElement(payload)
        )
        val packed = ProtocolEnvelopeSerializer.serializeAndValidate(env)
        if (!packed.isValid || packed.rawJson == null) return false

        val sent = sendSerializedEnvelope(peer, packed.rawJson)
        if (sent) {
            sessionSequence = nextSeq
            lastError = null
        }
        return sent
    }

    private fun hasMeaningfulChange(prev: DeviceTelemetrySnapshot, next: DeviceTelemetrySnapshot): Boolean {
        if (prev.deviceName != next.deviceName ||
            prev.manufacturer != next.manufacturer ||
            prev.model != next.model ||
            prev.androidVersion != next.androidVersion ||
            prev.sdkInt != next.sdkInt ||
            prev.batteryPresent != next.batteryPresent ||
            prev.batteryPercent != next.batteryPercent ||
            prev.chargingState != next.chargingState ||
            prev.powerSource != next.powerSource ||
            prev.batteryHealth != next.batteryHealth ||
            prev.powerSaveMode != next.powerSaveMode ||
            prev.networkTransport != next.networkTransport ||
            prev.storageTotalBytes != next.storageTotalBytes
        ) {
            return true
        }
        val oldAvail = prev.storageAvailableBytes
        val newAvail = next.storageAvailableBytes
        if ((oldAvail == null) != (newAvail == null)) {
            return true
        }
        if (oldAvail != null && newAvail != null && abs(newAvail - oldAvail) >= STORAGE_DELTA_THRESHOLD_BYTES) {
            return true
        }
        val oldTemp = prev.batteryTemperatureCelsius
        val newTemp = next.batteryTemperatureCelsius
        return when {
            oldTemp == null && newTemp == null -> false
            oldTemp == null || newTemp == null -> true
            else -> abs(newTemp - oldTemp) >= THERMAL_DELTA_THRESHOLD_CELSIUS
        }
    }

    private fun startObservationLocked() {
        if (!isObservationActive) {
            observation.start { onEnvironmentChanged() }
            isObservationActive = true
        }
    }

    private fun stopObservationLocked() {
        if (isObservationActive) {
            observation.stop()
            isObservationActive = false
        }
    }

    private fun cancelPendingFlushLocked() {
        pendingFlushFuture?.cancel(false)
        pendingFlushFuture = null
    }

    private fun resetSessionStateLocked(peer: DeviceTelemetryPeer?) {
        currentPeer = peer
        sessionSequence = 0L
        lastSentTelemetry = null
        lastSentAtMs = 0L
        lastManualRefreshMs = Long.MIN_VALUE
        lastError = null
    }

    private fun publishUiStateLocked(isEnabled: Boolean) {
        val peer = currentPeer
        val last = lastSentTelemetry
        val status = when {
            peer == null || !peer.supported || !isEnabled -> DeviceInfoStatuses.DISABLED
            else -> DeviceInfoStatuses.ENABLED
        }
        _uiState.value = DeviceTelemetryUiState(
            activeHostId = peer?.id,
            sharingEnabledForActiveHost = isEnabled,
            peerSupportsTelemetry = peer?.supported ?: false,
            isTransmitting = peer != null && peer.supported && isEnabled && isObservationActive,
            status = status,
            lastSnapshot = last,
            lastSentAtUtc = if (last != null && lastSentAtMs > 0L) {
                NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(lastSentAtMs))
            } else null,
            lastError = lastError
        )
    }
}
