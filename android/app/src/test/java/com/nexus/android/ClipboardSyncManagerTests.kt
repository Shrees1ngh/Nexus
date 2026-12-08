package com.nexus.android

import com.nexus.android.clipboard.ClipboardCapabilityState
import com.nexus.android.clipboard.ClipboardCoordinator
import com.nexus.android.clipboard.ClipboardPeer
import com.nexus.android.clipboard.ClipboardProtocol
import com.nexus.android.clipboard.ClipboardSyncManager
import com.nexus.android.clipboard.ClipboardWriteResult
import com.nexus.android.clipboard.LocalClipboard
import com.nexus.android.clipboard.NativeClipboardProvider
import com.nexus.android.protocol.ClipboardAckPayload
import com.nexus.android.protocol.ClipboardAckStatuses
import com.nexus.android.protocol.ClipboardSyncPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

class ClipboardSyncManagerTests {
    private class Fixture(scope: CoroutineScope) {
        var peer: ClipboardPeer? = ClipboardPeer("win", 1, ClipboardProtocol.SEQUENCED)
        var optIn = true
        var autoSend = true
        var autoReceive = true
        var now = 100_000L
        var result = ClipboardWriteResult.APPLIED
        var writes = 0
        var reads = 0
        var monitoring = false
        var clip = LocalClipboard("user copy")
        val sent = mutableListOf<Pair<String, JsonElement>>()

        val provider = object : NativeClipboardProvider {
            override val available = true
            override fun setMonitoring(enabled: Boolean) { monitoring = enabled }
            override fun read(): LocalClipboard { reads++; return clip }
            override fun write(text: String, canVerify: Boolean, htmlText: String?): ClipboardWriteResult {
                writes++
                return result
            }
        }

        val manager = ClipboardSyncManager(
            localDeviceId = { "phone" },
            activePeer = { peer },
            sendControlJson = { _, type, payload -> sent.add(type to payload) },
            isClipboardSyncEnabledForHost = { optIn },
            isAutoSendEnabledForHost = { autoSend },
            isAutoReceiveEnabledForHost = { autoReceive },
            applyLocalClipboard = { _, text, htmlText -> coordinator.write(text, htmlText) },
            scope = scope,
            nowMs = { now }
        )
        val coordinator: ClipboardCoordinator = ClipboardCoordinator(provider, manager, { peer },
            { optIn }, { autoSend }, { autoReceive })

        fun remote(id: String, seq: Long = 1, type: String = "text/plain", sensitive: Boolean = false,
            source: ClipboardPeer = peer!!, createdAt: String? = null, omitSequence: Boolean = false,
            origin: String = source.id) {
            val text = "नमस्ते Windows 🚀\nhttps://example.com"
            val sync = ClipboardSyncPayload(id, type, text, ProtocolValidator.computeUtf8Sha256Hex(text),
                origin, sensitive, seq, createdAt)
            val json = ProtocolJson.json.encodeToJsonElement(sync) as JsonObject
            manager.handleControlMessage(source, MessageTypes.CLIPBOARD_SYNC,
                if (omitSequence) JsonObject(json - "sequenceNumber") else json)
        }

        fun ack() = ProtocolJson.json.decodeFromJsonElement<ClipboardAckPayload>(sent.last().second)
        fun sync() = ProtocolJson.json.decodeFromJsonElement<ClipboardSyncPayload>(sent.last().second)
        fun reply(payload: ClipboardAckPayload, from: ClipboardPeer = peer!!) =
            manager.handleControlMessage(from, MessageTypes.CLIPBOARD_ACK, ProtocolJson.json.encodeToJsonElement(payload))
    }

    @Test
    fun monitoringFollowsFocusOptInDirectionsAndCapability() = runTest {
        val f = Fixture(backgroundScope)
        f.optIn = false
        f.coordinator.setForeground(true)
        f.coordinator.setWindowFocus(true)
        f.coordinator.onLocalClipboardChanged()
        assertFalse(f.monitoring)
        assertFalse(f.coordinator.sendCurrentClipboard().first)
        assertEquals(0, f.reads)

        f.coordinator.refresh { f.optIn = true }
        assertTrue(f.monitoring)
        assertEquals(ClipboardCapabilityState(true, true), f.coordinator.capabilityState)
        f.clip = LocalClipboard("same text", fromNexus = true)
        f.coordinator.onLocalClipboardChanged()
        assertTrue(f.sent.isEmpty())
        f.clip = LocalClipboard("same text")
        f.coordinator.onLocalClipboardChanged()
        assertEquals("same text", f.sync().text)

        f.coordinator.setForeground(false)
        assertFalse(f.monitoring)
        assertFalse(f.coordinator.sendCurrentClipboard().first)
        assertEquals(ClipboardCapabilityState(false, true), f.coordinator.capabilityState)
        f.coordinator.setForeground(true)
        f.coordinator.refresh { f.peer = f.peer!!.copy(protocol = ClipboardProtocol.NONE) }
        assertFalse(f.monitoring)
        assertFalse(f.manager.statusFlow.value.peerSupportsClipboard)
    }

    @Test
    fun unsupportedSensitiveAndUnauthenticatedContentNeverWrites() = runTest {
        val f = Fixture(backgroundScope)
        assertFalse(f.manager.publishLocalClipboard(LocalClipboard("secret", sensitive = true)).first)
        assertFalse(f.manager.publishLocalClipboard(LocalClipboard("a".repeat(ProtocolValidator.MAX_CLIPBOARD_TEXT_LENGTH + 1))).first)
        f.coordinator.refresh { f.autoReceive = false }
        f.remote("disabled")
        assertEquals("clipboard_receive_disabled", f.ack().reason)
        f.coordinator.refresh { f.autoReceive = true }
        f.remote("mime", 2, type = "image/png")
        assertEquals(ClipboardAckStatuses.UNSUPPORTED, f.ack().status)
        f.remote("secret", 2, sensitive = true)
        assertFalse(f.ack().applied)
        f.remote("different-origin", 2, origin = "other")
        assertEquals("origin_mismatch", f.ack().reason)
        f.remote("missing-seq", 2, omitSequence = true)
        assertEquals("stale_sequence", f.ack().reason)
        assertEquals(0, f.writes)
        f.remote("good", 2)
        f.remote("good", 2)
        assertEquals(1, f.writes)
    }

    @Test
    fun legacyMessagesWithoutSequenceAreReplayProtectedAndRateLimited() = runTest {
        val f = Fixture(backgroundScope)
        f.peer = f.peer!!.copy(protocol = ClipboardProtocol.LEGACY)
        repeat(11) { f.remote("legacy-$it", omitSequence = true) }
        assertEquals(10, f.writes)
        f.now += 10_000L
        f.remote("legacy-0", omitSequence = true)
        assertEquals(10, f.writes)
        f.remote("legacy-next", omitSequence = true)
        assertEquals(11, f.writes)
        repeat(10) {
            assertTrue(f.manager.publishLocalClipboard(LocalClipboard("clip-$it"), requireAutoSend = true).first)
        }
        assertFalse(f.manager.publishLocalClipboard(LocalClipboard("overflow")).first)
    }

    @Test
    fun pendingExpiresAndOnlyVerifiedWritesAreAcknowledgedAsApplied() = runTest {
        val f = Fixture(backgroundScope)
        f.result = ClipboardWriteResult.UNVERIFIED
        f.remote("bg")
        assertEquals(ClipboardAckStatuses.PENDING_MANUAL_COPY, f.ack().status)
        assertEquals("clipboard_write_unverified", f.ack().reason)
        assertFalse(f.ack().applied)
        assertTrue(f.manager.statusFlow.value.hasPendingManualCopy)
        f.result = ClipboardWriteResult.APPLIED
        assertTrue(f.manager.copyPendingReceivedText().first)
        assertTrue(f.ack().applied)
        assertEquals("bg", f.ack().syncId)

        f.result = ClipboardWriteResult.UNAVAILABLE
        f.remote("expire", 2)
        f.now += ClipboardSyncManager.PENDING_LIFETIME_MS
        assertFalse(f.manager.copyPendingReceivedText().first)
        assertFalse(f.manager.statusFlow.value.hasPendingManualCopy)
        assertEquals(3, f.writes)
    }

    @Test
    fun canceledDisconnectedAndReplacedSessionsCannotWriteOrAcknowledge() = runTest {
        val f = Fixture(backgroundScope)
        val old = f.peer!!
        f.result = ClipboardWriteResult.CANCELED
        f.remote("cancel")
        assertTrue(f.sent.isEmpty())
        assertFalse(f.manager.statusFlow.value.hasPendingManualCopy)

        f.result = ClipboardWriteResult.UNAVAILABLE
        f.remote("pending", 2)
        f.coordinator.refresh { f.peer = null }
        assertFalse(f.manager.copyPendingReceivedText().first)
        f.coordinator.refresh { f.peer = old.copy(session = 2) }
        f.remote("old-frame", 3, source = old)
        assertEquals(2, f.writes)
        f.remote("new-session")
        assertEquals(3, f.writes)
        f.coordinator.refresh { f.optIn = false }
        assertFalse(f.manager.copyPendingReceivedText().first)
    }

    @Test
    fun simultaneousChangesAndAcknowledgementsUseTheCurrentOperation() = runTest {
        val f = Fixture(backgroundScope)
        f.coordinator.setForeground(true)
        f.coordinator.setWindowFocus(true)
        f.coordinator.onLocalClipboardChanged()
        val first = f.sync()
        val localTime = f.now
        f.now += 1
        f.clip = LocalClipboard("newer local")
        f.coordinator.onLocalClipboardChanged()
        val second = f.sync()
        f.reply(ClipboardAckPayload(first.syncId, true))
        f.reply(ClipboardAckPayload(second.syncId, false, status = ClipboardAckStatuses.APPLIED))
        assertTrue(f.manager.statusFlow.value.lastStatus!!.contains("awaiting"))
        f.reply(ClipboardAckPayload(second.syncId, true), f.peer!!.copy(session = 0))
        assertTrue(f.manager.statusFlow.value.lastStatus!!.contains("awaiting"))
        f.reply(ClipboardAckPayload(second.syncId, true))
        assertEquals("Delivered to PC clipboard", f.manager.statusFlow.value.lastStatus)

        f.remote("old", createdAt = Instant.ofEpochMilli(localTime - 4_000).toString())
        assertEquals("newer_local_clipboard", f.ack().reason)
        assertEquals(0, f.writes)
        f.remote("race", 2, createdAt = Instant.ofEpochMilli(f.now).toString())
        assertTrue(f.ack().applied)
        assertEquals(1, f.writes)
    }
}
