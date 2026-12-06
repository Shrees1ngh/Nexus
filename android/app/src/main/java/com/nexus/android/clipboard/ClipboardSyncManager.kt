package com.nexus.android.clipboard

import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.PersistableBundle
import com.nexus.android.protocol.Capabilities
import com.nexus.android.protocol.ClipboardAckPayload
import com.nexus.android.protocol.ClipboardAckStatuses
import com.nexus.android.protocol.ClipboardSyncPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolErrorCodes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.time.Instant
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

data class ClipboardSyncSnapshot(
    val lastDirection: String? = null,
    val lastCharCount: Int = 0,
    val lastPeerDeviceId: String? = null,
    val lastStatus: String? = null,
    val hasPendingManualCopy: Boolean = false,
    val pendingCharCount: Int = 0,
    val peerSupportsClipboard: Boolean = true,
    val lastLatencyMs: Long? = null
)

class ClipboardSyncManager(
    private val localDeviceId: () -> String,
    private val activePeerDeviceId: () -> String?,
    private val sendControlJson: (type: String, payload: JsonElement?) -> Boolean,
    private val isClipboardSyncEnabledForHost: (String) -> Boolean,
    private val isAutoSendEnabledForHost: (String) -> Boolean = isClipboardSyncEnabledForHost,
    private val isAutoReceiveEnabledForHost: (String) -> Boolean = isClipboardSyncEnabledForHost,
    private val peerSupportsClipboard: () -> Boolean = { true },
    private val applyLocalClipboard: (String) -> Boolean,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val onStatusLog: (String) -> Unit = {}
) {
    companion object {
        const val ECHO_SUPPRESSION_WINDOW_MS = 5_000L
        const val DUPLICATE_SEND_WINDOW_MS = 1_000L
        const val CONFLICT_CLOCK_SKEW_MS = 2_000L
        const val RATE_WINDOW_MS = 10_000L
        const val MAX_SYNCS_PER_WINDOW = 10
        const val MAX_RECENT_SYNC_IDS = 256
    }

    private val lock = Any()
    private val recentSyncIds = ArrayDeque<String>()
    private val recentSyncIdSet = HashSet<String>()
    private val outgoingTimestamps = ArrayDeque<Long>()
    private val sentAtBySyncId = HashMap<String, Long>()

    private var nextSendSeq: Long = 1L
    private var lastReceivedSeq: Long = 0L
    private var pendingRemoteEchoHash: String? = null
    private var pendingRemoteEchoActive: Boolean = false
    private var lastRemoteAppliedAtMs: Long = 0L
    private var lastSentHash: String? = null
    private var lastSentAtMs: Long = 0L
    private var localGeneration: Long = 0L
    private var lastLocalUserCopyGeneration: Long = 0L
    private var lastSyncedGeneration: Long = 0L
    private var lastLocalUserCopyMs: Long = 0L
    private var pendingManualCopyText: String? = null
    private var pendingManualCopyPeerId: String? = null

    private val _statusFlow = MutableStateFlow(ClipboardSyncSnapshot())
    val statusFlow: StateFlow<ClipboardSyncSnapshot> = _statusFlow.asStateFlow()

    fun onPeerConnected(supportsClipboard: Boolean) {
        synchronized(lock) {
            nextSendSeq = 1L
            lastReceivedSeq = 0L
            _statusFlow.value = _statusFlow.value.copy(peerSupportsClipboard = supportsClipboard)
        }
    }

    fun onPeerDisconnected() {
        synchronized(lock) {
            nextSendSeq = 1L
            lastReceivedSeq = 0L
            pendingRemoteEchoActive = false
            pendingRemoteEchoHash = null
            pendingManualCopyText = null
            pendingManualCopyPeerId = null
            _statusFlow.value = _statusFlow.value.copy(
                hasPendingManualCopy = false,
                pendingCharCount = 0
            )
        }
    }

    fun onSyncSettingDisabled() {
        synchronized(lock) {
            pendingManualCopyText = null
            pendingManualCopyPeerId = null
            _statusFlow.value = _statusFlow.value.copy(
                hasPendingManualCopy = false,
                pendingCharCount = 0
            )
        }
    }

    fun copyPendingReceivedText(): Pair<Boolean, String> {
        val textToCopy: String?
        val peerId: String?
        synchronized(lock) {
            textToCopy = pendingManualCopyText
            peerId = pendingManualCopyPeerId
        }
        if (textToCopy.isNullOrEmpty()) {
            return false to "No pending received clipboard text."
        }

        val now = nowMs()
        val hash = ProtocolValidator.computeUtf8Sha256Hex(textToCopy)
        synchronized(lock) {
            localGeneration++
            pendingRemoteEchoHash = hash
            pendingRemoteEchoActive = true
            lastRemoteAppliedAtMs = now
        }

        val applied = runCatching { applyLocalClipboard(textToCopy) }.getOrDefault(false)
        if (!applied) {
            synchronized(lock) {
                pendingRemoteEchoActive = false
                pendingRemoteEchoHash = null
                _statusFlow.value = _statusFlow.value.copy(
                    lastStatus = "Clipboard write unavailable. Keep Nexus focused and tap Copy Received Text."
                )
            }
            return false to "Could not write to Android clipboard."
        }

        synchronized(lock) {
            pendingManualCopyText = null
            pendingManualCopyPeerId = null
            lastSyncedGeneration = localGeneration
            _statusFlow.value = _statusFlow.value.copy(
                lastDirection = "Received",
                lastCharCount = textToCopy.length,
                lastPeerDeviceId = peerId,
                lastStatus = "Copied ${textToCopy.length} chars to clipboard",
                hasPendingManualCopy = false,
                pendingCharCount = 0
            )
        }
        return true to "Copied ${textToCopy.length} characters."
    }

    fun publishLocalClipboard(
        text: String?,
        isSensitive: Boolean = false,
        requireAutoSyncEnabled: Boolean = false
    ): Pair<Boolean, String> {
        if (isSensitive) {
            return false to "Skipped sensitive clipboard content."
        }
        if (text.isNullOrEmpty()) {
            return false to "Clipboard is empty."
        }
        if (text.length > ProtocolValidator.MAX_CLIPBOARD_TEXT_LENGTH ||
            text.toByteArray(Charsets.UTF_8).size > ProtocolValidator.MAX_CLIPBOARD_UTF8_BYTES
        ) {
            return false to "Clipboard text exceeds ${ProtocolValidator.MAX_CLIPBOARD_UTF8_BYTES / 1024} KiB limit."
        }
        val peerId = activePeerDeviceId()
            ?: return false to "Connect to a Windows PC before syncing clipboard."

        if (!peerSupportsClipboard()) {
            return false to "Connected PC does not support clipboard.sync.v1."
        }

        val now = nowMs()
        val hash = ProtocolValidator.computeUtf8Sha256Hex(text)
        val seq: Long

        synchronized(lock) {
            if (!isClipboardSyncEnabledForHost(peerId)) {
                return false to "Universal clipboard is disabled for this PC."
            }
            if (requireAutoSyncEnabled && !isAutoSendEnabledForHost(peerId)) {
                return false to "Automatic clipboard send is disabled for this PC."
            }
            if (pendingRemoteEchoActive &&
                hash == pendingRemoteEchoHash &&
                (now - lastRemoteAppliedAtMs) < ECHO_SUPPRESSION_WINDOW_MS
            ) {
                pendingRemoteEchoActive = false
                pendingRemoteEchoHash = null
                return false to "Suppressed echo of recently received clipboard."
            }

            localGeneration++
            lastLocalUserCopyGeneration = localGeneration
            lastLocalUserCopyMs = now

            if (requireAutoSyncEnabled && hash == lastSentHash && (now - lastSentAtMs) < DUPLICATE_SEND_WINDOW_MS) {
                return false to "Duplicate clipboard change ignored."
            }
            while (outgoingTimestamps.isNotEmpty() && (now - outgoingTimestamps.first()) > RATE_WINDOW_MS) {
                outgoingTimestamps.removeFirst()
            }
            if (outgoingTimestamps.size >= MAX_SYNCS_PER_WINDOW) {
                return false to "Clipboard sync rate limit exceeded."
            }
            outgoingTimestamps.addLast(now)
            lastSentHash = hash
            lastSentAtMs = now
            seq = nextSendSeq++
        }

        val syncId = UUID.randomUUID().toString().replace("-", "")
        val createdAtIso = Instant.ofEpochMilli(now).toString()
        val payload = ClipboardSyncPayload(
            syncId = syncId,
            contentType = "text/plain",
            text = text,
            contentHash = hash,
            originDeviceId = localDeviceId(),
            isSensitive = false,
            sequenceNumber = seq,
            createdAtUtc = createdAtIso
        )
        val payloadJson = ProtocolJson.json.encodeToJsonElement(payload)
        val envelope = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.CLIPBOARD_SYNC,
            id = UUID.randomUUID().toString(),
            timestampUtc = createdAtIso,
            payload = payloadJson
        )
        val envelopeBytes = ProtocolJson.json.encodeToString(envelope).toByteArray(Charsets.UTF_8).size
        if (envelopeBytes > ProtocolValidator.MAX_INCOMING_ENVELOPE_BYTES) {
            return false to "Clipboard message exceeds 16 KiB envelope limit."
        }

        synchronized(lock) {
            if (sentAtBySyncId.size >= 128) sentAtBySyncId.clear()
            sentAtBySyncId[syncId] = now
        }

        val ok = sendControlJson(MessageTypes.CLIPBOARD_SYNC, payloadJson)
        if (!ok) {
            synchronized(lock) { sentAtBySyncId.remove(syncId) }
            return false to "Failed to send clipboard to Windows."
        }
        synchronized(lock) {
            lastSyncedGeneration = localGeneration
            _statusFlow.value = _statusFlow.value.copy(
                lastDirection = "Sent",
                lastCharCount = text.length,
                lastPeerDeviceId = peerId,
                lastStatus = "Sent ${text.length} chars (awaiting peer ack)"
            )
        }
        onStatusLog("[Clipboard] Sent ${text.length} chars to $peerId (seq=$seq).")
        return true to "Sent ${text.length} characters."
    }

    fun handleControlMessage(type: String, payload: JsonElement?) {
        when (type) {
            MessageTypes.CLIPBOARD_SYNC -> handleRemoteSync(payload)
            MessageTypes.CLIPBOARD_ACK -> handleRemoteAck(payload)
        }
    }

    private fun handleRemoteSync(payload: JsonElement?) {
        val sync = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<ClipboardSyncPayload>(it) }.getOrNull() }
            ?: return
        val check = ProtocolValidator.validateClipboardSync(sync)
        if (!check.isValid) {
            if (ProtocolValidator.validateTransferId(sync.syncId).isValid) {
                val ackStatus = if (check.errorCode == ProtocolErrorCodes.UNSUPPORTED_TYPE) {
                    ClipboardAckStatuses.UNSUPPORTED
                } else {
                    ClipboardAckStatuses.REJECTED
                }
                sendControlJson(
                    MessageTypes.CLIPBOARD_ACK,
                    ProtocolJson.json.encodeToJsonElement(
                        ClipboardAckPayload(
                            syncId = sync.syncId,
                            applied = false,
                            reason = check.errorCode ?: "invalid_clipboard",
                            status = ackStatus
                        )
                    )
                )
            }
            return
        }

        val peerId = activePeerDeviceId() ?: return
        if (sync.originDeviceId != peerId) {
            sendControlJson(
                MessageTypes.CLIPBOARD_ACK,
                ProtocolJson.json.encodeToJsonElement(
                    ClipboardAckPayload(
                        syncId = sync.syncId,
                        applied = false,
                        reason = "origin_mismatch",
                        status = ClipboardAckStatuses.REJECTED
                    )
                )
            )
            return
        }

        val now = nowMs()
        synchronized(lock) {
            if (sync.syncId in recentSyncIdSet) return
            recentSyncIds.addLast(sync.syncId)
            recentSyncIdSet.add(sync.syncId)
            if (recentSyncIds.size > MAX_RECENT_SYNC_IDS) {
                val old = recentSyncIds.removeFirst()
                recentSyncIdSet.remove(old)
            }

            if (sync.sequenceNumber <= lastReceivedSeq) {
                sendControlJson(
                    MessageTypes.CLIPBOARD_ACK,
                    ProtocolJson.json.encodeToJsonElement(
                        ClipboardAckPayload(
                            syncId = sync.syncId,
                            applied = false,
                            reason = "stale_sequence",
                            status = ClipboardAckStatuses.REJECTED
                        )
                    )
                )
                return
            }
            lastReceivedSeq = sync.sequenceNumber

            if (!isClipboardSyncEnabledForHost(peerId) || !isAutoReceiveEnabledForHost(peerId)) {
                sendControlJson(
                    MessageTypes.CLIPBOARD_ACK,
                    ProtocolJson.json.encodeToJsonElement(
                        ClipboardAckPayload(
                            syncId = sync.syncId,
                            applied = false,
                            reason = "clipboard_receive_disabled",
                            status = ClipboardAckStatuses.REJECTED
                        )
                    )
                )
                return
            }

            val remoteCreatedMs = sync.createdAtUtc?.let { runCatching { Instant.parse(it).toEpochMilli() }.getOrNull() }
            if (remoteCreatedMs != null &&
                lastLocalUserCopyGeneration > lastSyncedGeneration &&
                lastLocalUserCopyMs > remoteCreatedMs + CONFLICT_CLOCK_SKEW_MS
            ) {
                pendingManualCopyText = sync.text
                pendingManualCopyPeerId = peerId
                _statusFlow.value = _statusFlow.value.copy(
                    lastStatus = "Held remote clipboard (${sync.text.length} chars) — newer local copy preserved",
                    hasPendingManualCopy = true,
                    pendingCharCount = sync.text.length
                )
                sendControlJson(
                    MessageTypes.CLIPBOARD_ACK,
                    ProtocolJson.json.encodeToJsonElement(
                        ClipboardAckPayload(
                            syncId = sync.syncId,
                            applied = false,
                            reason = "newer_local_clipboard",
                            status = ClipboardAckStatuses.PENDING_MANUAL_COPY
                        )
                    )
                )
                return
            }

            localGeneration++
            pendingRemoteEchoHash = sync.contentHash.lowercase()
            pendingRemoteEchoActive = true
            lastRemoteAppliedAtMs = now
        }

        val applied = runCatching { applyLocalClipboard(sync.text) }.getOrDefault(false)
        if (applied) {
            sendControlJson(
                MessageTypes.CLIPBOARD_ACK,
                ProtocolJson.json.encodeToJsonElement(
                    ClipboardAckPayload(
                        syncId = sync.syncId,
                        applied = true,
                        reason = null,
                        status = ClipboardAckStatuses.APPLIED
                    )
                )
            )
            synchronized(lock) {
                pendingManualCopyText = null
                pendingManualCopyPeerId = null
                lastSyncedGeneration = localGeneration
                _statusFlow.value = _statusFlow.value.copy(
                    lastDirection = "Received",
                    lastCharCount = sync.text.length,
                    lastPeerDeviceId = peerId,
                    lastStatus = "Received ${sync.text.length} chars",
                    hasPendingManualCopy = false,
                    pendingCharCount = 0
                )
            }
            onStatusLog("[Clipboard] Applied ${sync.text.length} chars from $peerId (seq=${sync.sequenceNumber}).")
        } else {
            synchronized(lock) {
                pendingRemoteEchoActive = false
                pendingRemoteEchoHash = null
                pendingManualCopyText = sync.text
                pendingManualCopyPeerId = peerId
                _statusFlow.value = _statusFlow.value.copy(
                    lastStatus = "Background restriction or clipboard error (${sync.text.length} chars ready to copy)",
                    hasPendingManualCopy = true,
                    pendingCharCount = sync.text.length
                )
            }
            sendControlJson(
                MessageTypes.CLIPBOARD_ACK,
                ProtocolJson.json.encodeToJsonElement(
                    ClipboardAckPayload(
                        syncId = sync.syncId,
                        applied = false,
                        reason = "clipboard_write_unavailable",
                        status = ClipboardAckStatuses.PENDING_MANUAL_COPY
                    )
                )
            )
            onStatusLog("[Clipboard] Stored ${sync.text.length} chars for manual copy from $peerId.")
        }
    }

    private fun handleRemoteAck(payload: JsonElement?) {
        val ack = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(it) }.getOrNull() }
            ?: return
        if (!ProtocolValidator.validateClipboardAck(ack).isValid) return
        val now = nowMs()
        val latencyMs = synchronized(lock) {
            sentAtBySyncId.remove(ack.syncId)?.let { (now - it).coerceAtLeast(0L) }
        }
        val effectiveStatus = ack.status ?: if (ack.applied) ClipboardAckStatuses.APPLIED else ClipboardAckStatuses.REJECTED
        val statusMsg = when (effectiveStatus) {
            ClipboardAckStatuses.APPLIED -> if (latencyMs != null) "Delivered to PC ($latencyMs ms)" else "Delivered to PC"
            ClipboardAckStatuses.PENDING_MANUAL_COPY -> "PC waiting for manual copy"
            ClipboardAckStatuses.UNSUPPORTED -> "PC does not support this clipboard format"
            else -> "PC rejected clipboard (${ack.reason ?: "rejected"})"
        }
        _statusFlow.value = _statusFlow.value.copy(
            lastStatus = statusMsg,
            lastLatencyMs = latencyMs ?: _statusFlow.value.lastLatencyMs
        )
        onStatusLog("[Clipboard] Ack for ${ack.syncId}: applied=${ack.applied}, status=$effectiveStatus.")
    }
}

class AndroidClipboardBridge(
    context: Context,
    private val onLocalClipboardChanged: (text: String?, isSensitive: Boolean) -> Unit
) {
    private val appContext = context.applicationContext
    private val mainHandler = Handler(Looper.getMainLooper())
    private val clipboardManager = appContext.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
    private var registered = false
    private val windowFocused = AtomicBoolean(false)

    private val listener = ClipboardManager.OnPrimaryClipChangedListener {
        // Android 10+ restricts background clipboard reads; only read when Nexus has window focus.
        if (!windowFocused.get()) return@OnPrimaryClipChangedListener
        val (text, sensitive) = readPrimaryText()
        if (text != null || sensitive) {
            onLocalClipboardChanged(text, sensitive)
        }
    }

    fun setWindowFocus(hasFocus: Boolean) {
        windowFocused.set(hasFocus)
    }

    fun hasWindowFocus(): Boolean = windowFocused.get()

    fun start() {
        mainHandler.post {
            if (!registered && clipboardManager != null) {
                clipboardManager.addPrimaryClipChangedListener(listener)
                registered = true
            }
        }
    }

    fun stop() {
        mainHandler.post {
            if (registered) {
                runCatching { clipboardManager?.removePrimaryClipChangedListener(listener) }
                registered = false
            }
        }
    }

    fun readPrimaryText(): Pair<String?, Boolean> {
        val cm = clipboardManager ?: return null to false
        return runCatching {
            val clip = cm.primaryClip ?: return@runCatching null to false
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                val sensitive = clip.description.extras?.getBoolean(ClipDescription.EXTRA_IS_SENSITIVE, false) == true
                if (sensitive) return@runCatching null to true
            }
            if (clip.itemCount <= 0) return@runCatching null to false
            val text = clip.getItemAt(0).coerceToText(appContext)?.toString()
            text to false
        }.getOrDefault(null to false)
    }

    fun writePrimaryText(text: String): Boolean {
        val cm = clipboardManager ?: return false
        val performWrite = {
            runCatching {
                val clip = ClipData.newPlainText("Nexus", text)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    clip.description.extras = PersistableBundle().apply {
                        putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, false)
                    }
                }
                cm.setPrimaryClip(clip)
                true
            }.getOrDefault(false)
        }

        if (Looper.myLooper() == Looper.getMainLooper()) {
            return performWrite()
        }

        val result = AtomicBoolean(false)
        val latch = CountDownLatch(1)
        val posted = mainHandler.post {
            result.set(performWrite())
            latch.countDown()
        }
        if (!posted) return false
        runCatching { latch.await(1500L, TimeUnit.MILLISECONDS) }
        return result.get()
    }
}
