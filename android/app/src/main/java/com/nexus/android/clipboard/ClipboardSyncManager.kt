package com.nexus.android.clipboard

import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.os.Build
import android.os.Handler
import android.os.Looper
import com.nexus.android.protocol.ClipboardAckPayload
import com.nexus.android.protocol.ClipboardSyncPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.util.UUID

data class ClipboardSyncSnapshot(
    val lastDirection: String? = null,
    val lastCharCount: Int = 0,
    val lastPeerDeviceId: String? = null,
    val lastStatus: String? = null
)

class ClipboardSyncManager(
    private val localDeviceId: () -> String,
    private val activePeerDeviceId: () -> String?,
    private val sendControlJson: (type: String, payload: JsonElement?) -> Boolean,
    private val isAutoSyncEnabledForHost: (String) -> Boolean,
    private val applyLocalClipboard: (String) -> Boolean,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val onStatusLog: (String) -> Unit = {}
) {
    companion object {
        const val ECHO_SUPPRESSION_WINDOW_MS = 5_000L
        const val DUPLICATE_SEND_WINDOW_MS = 1_000L
        const val RATE_WINDOW_MS = 10_000L
        const val MAX_SYNCS_PER_WINDOW = 10
    }

    private val lock = Any()
    private val recentSyncIds = ArrayDeque<String>()
    private val recentSyncIdSet = HashSet<String>()
    private val outgoingTimestamps = ArrayDeque<Long>()

    private var lastRemoteHash: String? = null
    private var lastRemoteAppliedAtMs: Long = 0L
    private var lastSentHash: String? = null
    private var lastSentAtMs: Long = 0L

    private val _statusFlow = MutableStateFlow(ClipboardSyncSnapshot())
    val statusFlow: StateFlow<ClipboardSyncSnapshot> = _statusFlow.asStateFlow()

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
            return false to "Clipboard text exceeds ${ProtocolValidator.MAX_CLIPBOARD_TEXT_LENGTH} character limit."
        }
        val peerId = activePeerDeviceId()
            ?: return false to "Connect to a Windows PC before syncing clipboard."

        val now = nowMs()
        val hash = ProtocolValidator.computeUtf8Sha256Hex(text)

        synchronized(lock) {
            if (requireAutoSyncEnabled && !isAutoSyncEnabledForHost(peerId)) {
                return false to "Universal clipboard is disabled for this PC."
            }
            if (hash == lastRemoteHash && (now - lastRemoteAppliedAtMs) < ECHO_SUPPRESSION_WINDOW_MS) {
                return false to "Suppressed echo of recently received clipboard."
            }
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
        }

        val syncId = UUID.randomUUID().toString().replace("-", "")
        val payload = ClipboardSyncPayload(
            syncId = syncId,
            contentType = "text/plain",
            text = text,
            contentHash = hash,
            originDeviceId = localDeviceId(),
            isSensitive = false
        )
        val ok = sendControlJson(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(payload)
        )
        if (!ok) {
            return false to "Failed to send clipboard to Windows."
        }
        val snap = ClipboardSyncSnapshot(
            lastDirection = "Sent",
            lastCharCount = text.length,
            lastPeerDeviceId = peerId,
            lastStatus = "Sent ${text.length} chars"
        )
        _statusFlow.value = snap
        onStatusLog("[Clipboard] Sent ${text.length} chars (hash=${hash.take(12)}...) to $peerId.")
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
                sendControlJson(
                    MessageTypes.CLIPBOARD_ACK,
                    ProtocolJson.json.encodeToJsonElement(
                        ClipboardAckPayload(sync.syncId, applied = false, reason = check.errorCode ?: "invalid_clipboard")
                    )
                )
            }
            return
        }

        val peerId = activePeerDeviceId() ?: return
        val now = nowMs()
        synchronized(lock) {
            if (sync.syncId in recentSyncIdSet) return
            recentSyncIds.addLast(sync.syncId)
            recentSyncIdSet.add(sync.syncId)
            if (recentSyncIds.size > 256) {
                val old = recentSyncIds.removeFirst()
                recentSyncIdSet.remove(old)
            }

            if (!isAutoSyncEnabledForHost(peerId)) {
                sendControlJson(
                    MessageTypes.CLIPBOARD_ACK,
                    ProtocolJson.json.encodeToJsonElement(
                        ClipboardAckPayload(sync.syncId, applied = false, reason = "clipboard_sync_disabled")
                    )
                )
                return
            }

            lastRemoteHash = sync.contentHash.lowercase()
            lastRemoteAppliedAtMs = now
        }

        val applied = runCatching { applyLocalClipboard(sync.text) }.getOrDefault(false)
        sendControlJson(
            MessageTypes.CLIPBOARD_ACK,
            ProtocolJson.json.encodeToJsonElement(
                ClipboardAckPayload(sync.syncId, applied = applied, reason = if (applied) null else "clipboard_unavailable")
            )
        )
        if (applied) {
            _statusFlow.value = ClipboardSyncSnapshot(
                lastDirection = "Received",
                lastCharCount = sync.text.length,
                lastPeerDeviceId = peerId,
                lastStatus = "Received ${sync.text.length} chars"
            )
            onStatusLog("[Clipboard] Applied ${sync.text.length} chars (hash=${sync.contentHash.take(12)}...) from $peerId.")
        }
    }

    private fun handleRemoteAck(payload: JsonElement?) {
        val ack = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(it) }.getOrNull() }
            ?: return
        if (!ProtocolValidator.validateClipboardAck(ack).isValid) return
        if (!ack.applied && ack.reason != null) {
            _statusFlow.value = _statusFlow.value.copy(lastStatus = "Peer skipped clipboard (${ack.reason})")
            onStatusLog("[Clipboard] Peer did not apply sync ${ack.syncId}: ${ack.reason}.")
        }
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

    private val listener = ClipboardManager.OnPrimaryClipChangedListener {
        val (text, sensitive) = readPrimaryText()
        onLocalClipboardChanged(text, sensitive)
    }

    fun start() {
        mainHandler.post {
            if (!registered && clipboardManager != null) {
                clipboardManager.addPrimaryClipChangedListener(listener)
                registered = true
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
        return runCatching {
            if (Looper.myLooper() == Looper.getMainLooper()) {
                cm.setPrimaryClip(ClipData.newPlainText("Nexus", text))
            } else {
                mainHandler.post {
                    runCatching { cm.setPrimaryClip(ClipData.newPlainText("Nexus", text)) }
                }
            }
            true
        }.getOrDefault(false)
    }
}
