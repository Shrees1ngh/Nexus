package com.nexus.android

import com.nexus.android.clipboard.ClipboardSyncManager
import com.nexus.android.protocol.ClipboardAckPayload
import com.nexus.android.protocol.ClipboardAckStatuses
import com.nexus.android.protocol.ClipboardSyncPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ClipboardSyncManagerTests {

    @Test
    fun clipboardSyncSecuritySequencingFallbackAndPrivacy() {
        val sent = mutableListOf<Pair<String, JsonElement?>>()
        val applied = mutableListOf<String>()
        val logs = mutableListOf<String>()
        var syncEnabled = false
        var autoSend = false
        var autoReceive = false
        var peerConnected = true
        var peerSupports = true
        var allowWrite = true
        var fakeNow = 100_000L

        val mgr = ClipboardSyncManager(
            localDeviceId = { "android-1" },
            activePeerDeviceId = { if (peerConnected) "win-1" else null },
            sendControlJson = { type, payload -> sent.add(type to payload); true },
            isClipboardSyncEnabledForHost = { syncEnabled },
            isAutoSendEnabledForHost = { autoSend },
            isAutoReceiveEnabledForHost = { autoReceive },
            peerSupportsClipboard = { peerSupports },
            applyLocalClipboard = { text ->
                if (!allowWrite) false else { applied.add(text); true }
            },
            nowMs = { fakeNow },
            onStatusLog = { logs.add(it) }
        )

        // Empty, sensitive, and oversized content blocked
        assertFalse(mgr.publishLocalClipboard("").first)
        assertFalse(mgr.publishLocalClipboard("pw123", isSensitive = true).first)
        assertFalse(mgr.publishLocalClipboard("a".repeat(ProtocolValidator.MAX_CLIPBOARD_TEXT_LENGTH + 1)).first)

        // Disabled opt-in rejects remote sync and sends rejected ack
        val text = "नमस्ते Windows 🚀\nhttps://example.com"
        val hash = ProtocolValidator.computeUtf8Sha256Hex(text)
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-1", "text/plain", text, hash, "win-1", false, 1L))
        )
        assertEquals(0, applied.size)
        val ack1 = ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(sent.last().second!!)
        assertFalse(ack1.applied)
        assertEquals(ClipboardAckStatuses.REJECTED, ack1.status)
        assertEquals("clipboard_receive_disabled", ack1.reason)

        // Independent send/receive: enable master + autoSend only -> receive still rejected
        syncEnabled = true
        autoSend = true
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-2", "text/plain", text, hash, "win-1", false, 2L))
        )
        assertEquals(0, applied.size)

        // Enable autoReceive -> Unicode/Hindi/emoji/multiline applies and suppresses echo
        autoReceive = true
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-3", "text/plain", text, hash, "win-1", false, 3L))
        )
        assertEquals(listOf(text), applied)
        val ackApplied = ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(sent.last().second!!)
        assertTrue(ackApplied.applied)
        assertEquals(ClipboardAckStatuses.APPLIED, ackApplied.status)
        assertFalse(mgr.publishLocalClipboard(text, requireAutoSyncEnabled = true).first)

        // Genuine new user copy after echo suppression is consumed is NOT permanently suppressed
        fakeNow += 2_000L
        assertTrue(mgr.publishLocalClipboard(text, requireAutoSyncEnabled = true).first)

        // Replay & stale sequence rejected
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-3", "text/plain", text, hash, "win-1", false, 3L))
        )
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-stale", "text/plain", text, hash, "win-1", false, 2L))
        )
        assertEquals(1, applied.size)

        // Unsupported MIME type returns unsupported status
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-mime", "image/png", text, hash, "win-1", false, 4L))
        )
        val ackMime = ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(sent.last().second!!)
        assertEquals(ClipboardAckStatuses.UNSUPPORTED, ackMime.status)

        // Background write failure -> pending_manual_copy fallback & manual Copy Received Text
        allowWrite = false
        val fallbackText = "android manual copy fallback"
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(
                ClipboardSyncPayload(
                    "sync-bg",
                    "text/plain",
                    fallbackText,
                    ProtocolValidator.computeUtf8Sha256Hex(fallbackText),
                    "win-1",
                    false,
                    5L
                )
            )
        )
        assertTrue(mgr.statusFlow.value.hasPendingManualCopy)
        val ackPending = ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(sent.last().second!!)
        assertEquals(ClipboardAckStatuses.PENDING_MANUAL_COPY, ackPending.status)
        allowWrite = true
        assertTrue(mgr.copyPendingReceivedText().first)
        assertFalse(mgr.statusFlow.value.hasPendingManualCopy)

        // Disconnect clears pending state and prevents offline send
        peerConnected = false
        mgr.onPeerDisconnected()
        assertFalse(mgr.publishLocalClipboard("offline text", requireAutoSyncEnabled = true).first)

        // Older peer without capability rejected cleanly
        peerConnected = true
        peerSupports = false
        assertFalse(mgr.publishLocalClipboard("to old pc", requireAutoSyncEnabled = false).first)
        peerSupports = true

        // Rate limit (max 10 per 10s)
        fakeNow += 15_000L
        for (i in 0 until 10) {
            assertTrue(mgr.publishLocalClipboard("clip-$i", requireAutoSyncEnabled = true).first)
        }
        assertFalse(mgr.publishLocalClipboard("clip-overflow", requireAutoSyncEnabled = true).first)

        // Privacy: logs must never contain clipboard text or hashes
        assertTrue(logs.none { it.contains(text) || it.contains(hash.take(12)) || it.contains(fallbackText) })
    }
}
