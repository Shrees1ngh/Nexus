package com.nexus.android

import com.nexus.android.clipboard.ClipboardSyncManager
import com.nexus.android.protocol.ClipboardAckPayload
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
    fun clipboardSyncSecurityLoopSuppressionAndRateLimiting() {
        val sent = mutableListOf<Pair<String, JsonElement?>>()
        val applied = mutableListOf<String>()
        var autoSync = false
        var fakeNow = 100_000L

        val mgr = ClipboardSyncManager(
            localDeviceId = { "android-1" },
            activePeerDeviceId = { "win-1" },
            sendControlJson = { type, payload -> sent.add(type to payload); true },
            isAutoSyncEnabledForHost = { autoSync },
            applyLocalClipboard = { text -> applied.add(text); true },
            nowMs = { fakeNow }
        )

        // Sensitive and oversized content blocked
        assertFalse(mgr.publishLocalClipboard("pw123", isSensitive = true).first)
        assertFalse(mgr.publishLocalClipboard("a".repeat(ProtocolValidator.MAX_CLIPBOARD_TEXT_LENGTH + 1)).first)

        // Disabled opt-in rejects remote sync and sends ack
        val text = "hello from windows"
        val hash = ProtocolValidator.computeUtf8Sha256Hex(text)
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-1", "text/plain", text, hash, "win-1"))
        )
        assertEquals(0, applied.size)
        val ack1 = ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(sent.last().second!!)
        assertFalse(ack1.applied)
        assertEquals("clipboard_sync_disabled", ack1.reason)

        // Enable opt-in -> remote sync applies and suppresses echo
        autoSync = true
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-2", "text/plain", text, hash, "win-1"))
        )
        assertEquals(listOf(text), applied)
        assertFalse(mgr.publishLocalClipboard(text, requireAutoSyncEnabled = true).first)

        // Replay ignored
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-2", "text/plain", text, hash, "win-1"))
        )
        assertEquals(1, applied.size)

        // Tampered hash rejected
        mgr.handleControlMessage(
            MessageTypes.CLIPBOARD_SYNC,
            ProtocolJson.json.encodeToJsonElement(ClipboardSyncPayload("sync-bad", "text/plain", "evil", "0".repeat(64), "win-1"))
        )
        assertEquals(1, applied.size)

        // Rate limit (max 10 per 10s)
        fakeNow += 15_000L
        for (i in 0 until 10) {
            assertTrue(mgr.publishLocalClipboard("clip-$i", requireAutoSyncEnabled = true).first)
        }
        assertFalse(mgr.publishLocalClipboard("clip-overflow", requireAutoSyncEnabled = true).first)
    }
}
