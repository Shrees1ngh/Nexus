package com.nexus.android.clipboard

import com.nexus.android.protocol.ClipboardAckPayload
import com.nexus.android.protocol.ClipboardAckStatuses
import com.nexus.android.protocol.ClipboardSyncPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolErrorCodes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.time.Instant
import java.util.UUID

data class ClipboardSyncSnapshot(
    val lastDirection: String? = null,
    val lastCharCount: Int = 0,
    val lastPeerDeviceId: String? = null,
    val lastStatus: String? = null,
    val hasPendingManualCopy: Boolean = false,
    val pendingCharCount: Int = 0,
    val peerSupportsClipboard: Boolean = true,
    val lastLatencyMs: Long? = null,
    val hasActiveClipboardImage: Boolean = false,
    val isPaused: Boolean = false
)

enum class ClipboardProtocol { NONE, LEGACY, SEQUENCED }

data class ClipboardPeer(val id: String, val session: Long, val protocol: ClipboardProtocol)

enum class ClipboardWriteResult { APPLIED, UNVERIFIED, UNAVAILABLE, CANCELED }

class ClipboardSyncManager(
    private val localDeviceId: () -> String,
    private val activePeer: () -> ClipboardPeer?,
    private val sendControlJson: (ClipboardPeer, String, JsonElement) -> Boolean,
    private val isClipboardSyncEnabledForHost: (String) -> Boolean,
    private val isAutoSendEnabledForHost: (String) -> Boolean,
    private val isAutoReceiveEnabledForHost: (String) -> Boolean,
    private val applyLocalClipboard: (ClipboardPeer, String, String?) -> ClipboardWriteResult,
    private val scope: CoroutineScope,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    companion object {
        const val PENDING_LIFETIME_MS = 60_000L
        private const val DUPLICATE_SEND_WINDOW_MS = 1_000L
        private const val CONFLICT_CLOCK_SKEW_MS = 2_000L
        private const val RATE_WINDOW_MS = 10_000L
        private const val MAX_SYNCS_PER_WINDOW = 10
        private const val MAX_RECENT_SYNC_IDS = 256
    }

    private class Session(val peer: ClipboardPeer) {
        val recentIds = LinkedHashSet<String>()
        val incoming = ArrayDeque<Long>()
        val outgoing = ArrayDeque<Long>()
        var nextSequence = 1L
        var lastSequence = 0L
        var lastSentHash: String? = null
        var lastSentAt = 0L
    }

    private class PendingCopy(val peer: ClipboardPeer, val payload: ClipboardSyncPayload, val expiresAt: Long)
    private class AwaitingAck(val syncId: String, val sentAt: Long)

    private val lock = Any()
    private var session: Session? = null
    private var pending: PendingCopy? = null
    private var expiry: Job? = null
    private var awaiting: AwaitingAck? = null
    private var lastLocalChange: Long? = null
    private var paused: Boolean = false

    private val status = MutableStateFlow(ClipboardSyncSnapshot())
    val statusFlow = status.asStateFlow()

    fun setPaused(pause: Boolean) = synchronized(lock) {
        if (paused == pause) return
        paused = pause
        status.value = status.value.copy(
            isPaused = pause,
            lastStatus = if (pause) "Clipboard sync paused." else "Clipboard sync resumed."
        )
    }

    fun isPaused(): Boolean = synchronized(lock) { paused }

    fun reportStatus(message: String) {
        status.value = status.value.copy(lastStatus = message)
    }

    fun reportImageApplied(applied: Boolean) {
        status.value = status.value.copy(
            lastDirection = "Received",
            lastStatus = if (applied) "Received clipboard image." else "Clipboard image cached.",
            hasActiveClipboardImage = applied
        )
    }

    fun updateAvailability(change: () -> Unit = {}) = synchronized(lock) {
        change()
        val current = sessionLocked()?.peer
        if (current == null || !canReceive(current)) clearPending("Pending clipboard cleared.")
        if (current == null || !isClipboardSyncEnabledForHost(current.id)) awaiting = null
    }

    fun onLocalClipboardChanged(peer: ClipboardPeer, clip: LocalClipboard, autoSend: Boolean) = synchronized(lock) {
        if (sessionLocked()?.peer != peer) return
        if (!clip.fromNexus) {
            lastLocalChange = nowMs()
            if (autoSend) publishLocalClipboard(clip, requireAutoSend = true, expectedPeer = peer)
        }
    }

    fun publishLocalClipboard(clip: LocalClipboard, requireAutoSend: Boolean = false,
        expectedPeer: ClipboardPeer? = null): Pair<Boolean, String> =
        synchronized(lock) {
            val current = sessionLocked() ?: return false to "Connect to a Windows PC before syncing clipboard."
            if (paused) return false to "Clipboard synchronization is paused."
            val peer = current.peer
            if (expectedPeer != null && expectedPeer != peer) return false to "The connected PC changed."
            if (!isClipboardSyncEnabledForHost(peer.id) || requireAutoSend && !isAutoSendEnabledForHost(peer.id))
                return false to "Clipboard send is disabled for this PC."
            if (peer.protocol == ClipboardProtocol.NONE) return false to "Connected PC does not support clipboard."
            if (clip.sensitive) return false to "Skipped sensitive clipboard content."
            if (clip.fromNexus) return false to "This clipboard came from Nexus."
            val text = clip.text?.takeUnless { it.isEmpty() } ?: return false to "Clipboard has no supported text."
            if (text.length > ProtocolValidator.MAX_CLIPBOARD_TEXT_LENGTH ||
                text.toByteArray(Charsets.UTF_8).size > ProtocolValidator.MAX_CLIPBOARD_UTF8_BYTES
            ) return false to "Clipboard text exceeds the size limit."

            val now = nowMs()
            val hash = ProtocolValidator.computeUtf8Sha256Hex(text)
            if (requireAutoSend && hash == current.lastSentHash && now - current.lastSentAt < DUPLICATE_SEND_WINDOW_MS)
                return false to "Duplicate clipboard change ignored."
            val rawHtml = clip.htmlText?.takeIf { it.isNotBlank() }
            val textBytes = text.toByteArray(Charsets.UTF_8).size
            val usableHtml = rawHtml?.takeIf {
                textBytes + it.toByteArray(Charsets.UTF_8).size <= ProtocolValidator.MAX_CLIPBOARD_UTF8_BYTES
            }
            val contentType = if (usableHtml != null) "text/html" else "text/plain"
            val syncId = UUID.randomUUID().toString()
            val createdAt = Instant.ofEpochMilli(now).toString()
            val sync = ClipboardSyncPayload(syncId, contentType, text, hash, localDeviceId(),
                sequenceNumber = current.nextSequence, createdAtUtc = createdAt, htmlText = usableHtml)
            val payload = ProtocolJson.json.encodeToJsonElement(sync)
            val envelope = ProtocolEnvelope(1, MessageTypes.CLIPBOARD_SYNC, UUID.randomUUID().toString(), createdAt, payload)
            if (ProtocolJson.json.encodeToString(envelope).toByteArray(Charsets.UTF_8).size >
                ProtocolValidator.MAX_INCOMING_ENVELOPE_BYTES
            ) return false to "Clipboard message exceeds the envelope limit."
            if (!takeRateSlot(current.outgoing, now)) {
                onDiagnosticLog("[Clipboard] Send rejected syncId=$syncId peer=${peer.id}: rate_limited.")
                return false to "Clipboard sync rate limit exceeded."
            }
            if (!sendControlJson(peer, MessageTypes.CLIPBOARD_SYNC, payload)) {
                onDiagnosticLog("[Clipboard] Send failed syncId=$syncId peer=${peer.id} chars=${text.length}: transport_send_false.")
                return false to "Failed to send clipboard to Windows."
            }

            current.nextSequence++
            current.lastSentHash = hash
            current.lastSentAt = now
            awaiting = AwaitingAck(syncId, now)
            onDiagnosticLog("[Clipboard] Sent syncId=$syncId peer=${peer.id} seq=${sync.sequenceNumber} chars=${text.length}.")
            status.value = status.value.copy(lastDirection = "Sent", lastCharCount = text.length,
                lastPeerDeviceId = peer.id, lastStatus = "Sent ${text.length} chars (awaiting peer ack)", lastLatencyMs = null)
            true to "Sent ${text.length} characters."
        }

    fun handleControlMessage(peer: ClipboardPeer, type: String, payload: JsonElement?) = synchronized(lock) {
        val current = sessionLocked() ?: return
        if (current.peer != peer || peer.protocol == ClipboardProtocol.NONE) return
        if (type == MessageTypes.CLIPBOARD_ACK) {
            handleAck(decode<ClipboardAckPayload>(payload))
            return
        }
        val now = nowMs()
        if (type != MessageTypes.CLIPBOARD_SYNC || !takeRateSlot(current.incoming, now)) return
        val sync = decode<ClipboardSyncPayload>(payload) ?: return
        if (!ProtocolValidator.validateTransferId(sync.syncId).isValid) return
        val check = ProtocolValidator.validateClipboardSync(sync)
        if (!check.isValid) {
            val state = if (check.errorCode == ProtocolErrorCodes.UNSUPPORTED_TYPE)
                ClipboardAckStatuses.UNSUPPORTED else ClipboardAckStatuses.REJECTED
            ack(peer, sync.syncId, state, check.errorCode)
            return
        }
        if (sync.originDeviceId != peer.id) {
            ack(peer, sync.syncId, ClipboardAckStatuses.REJECTED, "origin_mismatch")
            return
        }
        if (peer.protocol == ClipboardProtocol.SEQUENCED &&
            ((payload as? JsonObject)?.containsKey("sequenceNumber") != true || sync.sequenceNumber <= current.lastSequence)
        ) {
            ack(peer, sync.syncId, ClipboardAckStatuses.REJECTED, "stale_sequence")
            return
        }
        if (!current.recentIds.add(sync.syncId)) return
        if (current.recentIds.size > MAX_RECENT_SYNC_IDS) current.recentIds.remove(current.recentIds.first())
        current.lastSequence = sync.sequenceNumber
        if (!canReceive(peer)) {
            ack(peer, sync.syncId, ClipboardAckStatuses.REJECTED, "clipboard_receive_disabled")
            return
        }
        val preserveLocal = shouldPreserveLocal(peer, sync, now)
        val result = if (preserveLocal) ClipboardWriteResult.UNAVAILABLE else write(peer, sync.text, sync.htmlText)
        when (result) {
            ClipboardWriteResult.APPLIED -> applied(peer, sync)
            ClipboardWriteResult.CANCELED -> Unit
            ClipboardWriteResult.UNAVAILABLE, ClipboardWriteResult.UNVERIFIED -> {
                val reason = when {
                    preserveLocal -> "newer_local_clipboard"
                    result == ClipboardWriteResult.UNVERIFIED -> "clipboard_write_unverified"
                    else -> "clipboard_write_unavailable"
                }
                val message = when (reason) {
                    "newer_local_clipboard" -> "Newer local clipboard preserved. Received text is ready to copy."
                    "clipboard_write_unverified" -> "Background write could not be verified. Received text is ready to copy."
                    else -> "Clipboard unavailable. Received text is ready to copy."
                }
                hold(peer, sync, now, message)
                ack(peer, sync.syncId, ClipboardAckStatuses.PENDING_MANUAL_COPY, reason)
            }
        }
    }

    fun copyPendingReceivedText(): Pair<Boolean, String> = synchronized(lock) {
        val current = sessionLocked()?.peer
        val copy = pending ?: return false to "No pending received clipboard text."
        if (nowMs() >= copy.expiresAt) {
            clearPending("Received clipboard expired.")
            return false to "Received clipboard expired."
        }
        if (current != copy.peer || !canReceive(copy.peer)) {
            clearPending("Pending clipboard cleared.")
            return false to "The sending device is unavailable."
        }
        if (write(copy.peer, copy.payload.text, copy.payload.htmlText) != ClipboardWriteResult.APPLIED)
            return false to "Clipboard write could not be verified. Keep Nexus focused and try again."
        applied(copy.peer, copy.payload)
        true to "Copied ${copy.payload.text.length} characters."
    }

    private fun sessionLocked(): Session? {
        val peer = activePeer()
        if (session?.peer != peer) {
            clearPending("Pending clipboard cleared.")
            awaiting = null
            session = peer?.let(::Session)
        }
        val supported = peer != null && peer.protocol != ClipboardProtocol.NONE
        if (status.value.peerSupportsClipboard != supported)
            status.value = status.value.copy(peerSupportsClipboard = supported)
        return session
    }

    private fun canReceive(peer: ClipboardPeer) =
        !paused && isClipboardSyncEnabledForHost(peer.id) && isAutoReceiveEnabledForHost(peer.id)

    private fun shouldPreserveLocal(peer: ClipboardPeer, sync: ClipboardSyncPayload, now: Long): Boolean {
        val local = lastLocalChange ?: return false
        val remote = sync.createdAtUtc?.let { runCatching { Instant.parse(it).toEpochMilli() }.getOrNull() } ?: return false
        if (now - local >= PENDING_LIFETIME_MS) return false
        return remote < local - CONFLICT_CLOCK_SKEW_MS ||
            remote <= local + CONFLICT_CLOCK_SKEW_MS && localDeviceId() > peer.id
    }

    private fun write(peer: ClipboardPeer, text: String, htmlText: String? = null): ClipboardWriteResult {
        if (activePeer() != peer || !canReceive(peer)) return ClipboardWriteResult.CANCELED
        return runCatching { applyLocalClipboard(peer, text, htmlText) }.getOrDefault(ClipboardWriteResult.UNAVAILABLE)
    }

    private fun hold(peer: ClipboardPeer, sync: ClipboardSyncPayload, now: Long, message: String) {
        val copy = PendingCopy(peer, sync, now + PENDING_LIFETIME_MS)
        expiry?.cancel()
        pending = copy
        expiry = scope.launch {
            delay(PENDING_LIFETIME_MS)
            synchronized(lock) { if (pending === copy) clearPending("Received clipboard expired.") }
        }
        status.value = status.value.copy(lastStatus = message, hasPendingManualCopy = true, pendingCharCount = sync.text.length)
    }

    private fun clearPending(message: String? = null) {
        if (pending == null) return
        pending = null
        expiry?.cancel()
        expiry = null
        status.value = status.value.copy(hasPendingManualCopy = false, pendingCharCount = 0,
            lastStatus = message ?: status.value.lastStatus)
    }

    private fun applied(peer: ClipboardPeer, sync: ClipboardSyncPayload) {
        clearPending()
        lastLocalChange = null
        awaiting = null
        status.value = status.value.copy(lastDirection = "Received", lastCharCount = sync.text.length,
            lastPeerDeviceId = peer.id, lastStatus = "Received ${sync.text.length} chars", lastLatencyMs = null)
        ack(peer, sync.syncId, ClipboardAckStatuses.APPLIED)
    }

    private fun ack(peer: ClipboardPeer, id: String, state: String, reason: String? = null) {
        sendControlJson(peer, MessageTypes.CLIPBOARD_ACK,
            ProtocolJson.json.encodeToJsonElement(ClipboardAckPayload(id, state == ClipboardAckStatuses.APPLIED, reason, state)))
    }

    private fun handleAck(ack: ClipboardAckPayload?) {
        val sent = awaiting ?: return
        if (ack == null || ack.syncId != sent.syncId || !ProtocolValidator.validateClipboardAck(ack).isValid) return
        val elapsed = (nowMs() - sent.sentAt).coerceAtLeast(0L)
        if (elapsed >= PENDING_LIFETIME_MS) {
            awaiting = null
            return
        }
        val state = ack.status ?: if (ack.applied) ClipboardAckStatuses.APPLIED else ClipboardAckStatuses.REJECTED
        if (state != ClipboardAckStatuses.PENDING_MANUAL_COPY) awaiting = null
        onDiagnosticLog("[Clipboard] Ack received syncId=${ack.syncId} status=$state reason=${ack.reason} rttMs=$elapsed.")
        val message = when (state) {
            ClipboardAckStatuses.APPLIED -> "Delivered to PC clipboard"
            ClipboardAckStatuses.PENDING_MANUAL_COPY -> "PC waiting for manual copy"
            ClipboardAckStatuses.UNSUPPORTED -> "PC does not support this clipboard format"
            else -> "PC rejected clipboard (${ack.reason ?: "rejected"})"
        }
        status.value = status.value.copy(lastStatus = message, lastLatencyMs = elapsed)
    }

    private fun takeRateSlot(timestamps: ArrayDeque<Long>, now: Long): Boolean {
        while (timestamps.isNotEmpty() && now - timestamps.first() >= RATE_WINDOW_MS) timestamps.removeFirst()
        if (timestamps.size >= MAX_SYNCS_PER_WINDOW) return false
        timestamps.addLast(now)
        return true
    }

    private inline fun <reified T> decode(payload: JsonElement?): T? =
        payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<T>(it) }.getOrNull() }
}
