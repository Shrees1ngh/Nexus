package com.nexus.android

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.NotificationDismissAckPayload
import com.nexus.android.protocol.NotificationDismissAckStatuses
import com.nexus.android.protocol.NotificationDismissAllPayload
import com.nexus.android.protocol.NotificationDismissPayload
import com.nexus.android.protocol.NotificationDismissResultPayload
import com.nexus.android.protocol.NotificationMirrorStatuses
import com.nexus.android.protocol.NotificationPostPayload
import com.nexus.android.protocol.NotificationProtocolBounds
import com.nexus.android.protocol.NotificationProtocolValidator
import com.nexus.android.protocol.NotificationRemovePayload
import com.nexus.android.protocol.NotificationRemoveReasons
import com.nexus.android.protocol.NotificationReplyAckPayload
import com.nexus.android.protocol.NotificationReplyAckStatuses
import com.nexus.android.protocol.NotificationReplyPayload
import com.nexus.android.protocol.NotificationStatusPayload
import com.nexus.android.protocol.NotificationSyncActions
import com.nexus.android.protocol.NotificationSyncPayload
import com.nexus.android.protocol.NotificationSyncStages
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolEnvelopeSerializer
import com.nexus.android.protocol.ProtocolErrorCodes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolNegotiator
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.MessageDigest
import java.time.Instant

class NotificationProtocolValidatorTests {

    @Test
    fun canonicalContentHashMatchesPreimageHandlesRedactionAndTruncatesSurrogatesSafely() {
        val postedAt = Instant.parse("2026-12-10T10:15:30.123999Z")
        val hash = NotificationProtocolValidator.computeCanonicalContentHash(
            notificationKey = "0|app|42|1",
            packageName = "com.nexus.demo",
            appName = "Messages",
            title = "Hi \uD83D\uDE00",
            text = "Hello",
            subText = null,
            postedAtUtc = postedAt,
            canDismiss = true
        )

        val expectedPreimage =
            "10:0|app|42|1|14:com.nexus.demo|8:Messages|7:Hi \uD83D\uDE00|5:Hello|0:|2026-12-10T10:15:30.123Z|true"
        val expectedHash = MessageDigest.getInstance("SHA-256")
            .digest(expectedPreimage.toByteArray(Charsets.UTF_8))
            .joinToString("") { "%02x".format(it) }
        assertEquals(expectedHash, hash)

        val differentKeyHash = NotificationProtocolValidator.computeCanonicalContentHash(
            "0|app|43|1", "com.nexus.demo", "Messages", "Hi \uD83D\uDE00", "Hello", null, postedAt, true
        )
        assertNotEquals(hash, differentKeyHash)

        val redactedHash = NotificationProtocolValidator.computeCanonicalContentHash(
            "0|app|42|1", "com.nexus.demo", "Messages", null, null, null, postedAt, true
        )
        val post = NotificationPostPayload(
            notificationKey = "0|app|42|1",
            packageName = "com.nexus.demo",
            appName = "Messages",
            title = null,
            text = null,
            subText = null,
            postedAtUtc = "2026-12-10T10:15:30.123+00:00",
            canDismiss = true,
            contentHash = redactedHash,
            sequenceNumber = 1L,
            isSnapshot = false
        )
        assertTrue(NotificationProtocolValidator.validatePost(post).isValid)

        val truncated = NotificationProtocolValidator.truncateSurrogateSafe("A\uD83D\uDE00B", 2, 4)
        assertEquals("A", truncated)

        assertNull(NotificationProtocolValidator.parseStrictUtcTimestamp("2026-12-10 10:15:30Z"))
        assertNull(NotificationProtocolValidator.parseStrictUtcTimestamp("2026-12-10T10:15:30"))
        assertNull(NotificationProtocolValidator.parseStrictUtcTimestamp("2026-12-10T10:15:30+05:30"))
        assertNotNull(NotificationProtocolValidator.parseStrictUtcTimestamp("2026-12-10T10:15:30.123Z"))
    }

    @Test
    fun statusPrecedenceAndInvariantsValidateConsistently() {
        val ts = "2026-12-10T10:15:30.000Z"
        assertTrue(
            NotificationProtocolValidator.validateStatus(
                NotificationStatusPayload(NotificationMirrorStatuses.DISABLED, false, false, false, true, false, 1L, ts)
            ).isValid
        )
        assertTrue(
            NotificationProtocolValidator.validateStatus(
                NotificationStatusPayload(NotificationMirrorStatuses.PERMISSION_DENIED, false, false, true, true, false, 2L, ts)
            ).isValid
        )
        assertTrue(
            NotificationProtocolValidator.validateStatus(
                NotificationStatusPayload(NotificationMirrorStatuses.PAUSED, false, true, true, true, true, 3L, ts)
            ).isValid
        )
        assertTrue(
            NotificationProtocolValidator.validateStatus(
                NotificationStatusPayload(NotificationMirrorStatuses.LISTENER_DISCONNECTED, false, true, true, false, false, 4L, ts)
            ).isValid
        )
        assertTrue(
            NotificationProtocolValidator.validateStatus(
                NotificationStatusPayload(NotificationMirrorStatuses.CONNECTED, true, true, true, false, false, 5L, ts)
            ).isValid
        )
        assertFalse(
            NotificationProtocolValidator.validateStatus(
                NotificationStatusPayload(NotificationMirrorStatuses.CONNECTED, true, false, true, false, false, 6L, ts)
            ).isValid
        )
        assertFalse(
            NotificationProtocolValidator.validateStatus(
                NotificationStatusPayload(NotificationMirrorStatuses.LISTENER_DISCONNECTED, false, true, true, true, false, 7L, ts)
            ).isValid
        )
    }

    @Test
    fun dynamicBatchSplittingEnforcesByteAndCountBounds() {
        val shortKeys = (1..100).map { "0|com.example.app|$it|tag" }
        val (shortBatches, shortErr) = ProtocolEnvelopeSerializer.tryPackBatches(
            items = shortKeys,
            maxCountPerBatch = NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE
        ) { envId, chunk ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_DISMISS_ALL,
                id = envId,
                timestampUtc = "2026-12-10T10:15:30.000Z",
                payload = ProtocolJson.json.encodeToJsonElement(NotificationDismissAllPayload(chunk))
            )
        }
        assertNull(shortErr)
        assertEquals(4, shortBatches!!.size)
        assertEquals(100, shortBatches.sumOf { it.items.size })

        val ackItems = (1..45).map { i ->
            NotificationDismissResultPayload(
                notificationKey = "k${"%03d".format(i)}-" + "y".repeat(245),
                status = NotificationDismissAckStatuses.LISTENER_DISCONNECTED,
                reason = "r".repeat(128)
            )
        }
        val (ackBatches, ackErr) = ProtocolEnvelopeSerializer.tryPackBatches(
            items = ackItems,
            maxCountPerBatch = NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE
        ) { envId, chunk ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_DISMISS_ACK,
                id = envId,
                timestampUtc = "2026-12-10T10:15:30.000Z",
                payload = ProtocolJson.json.encodeToJsonElement(NotificationDismissAckPayload(chunk, 99L)),
                replyTo = "req-1"
            )
        }
        assertNull(ackErr)
        assertTrue("Ack items must split across >= 2 byte-bounded batches", ackBatches!!.size >= 2)
        assertTrue(ackBatches.all { it.utf8ByteCount <= NotificationProtocolBounds.MAX_ENVELOPE_BYTES && it.items.size <= 32 })

        val huge = ProtocolEnvelope(
            v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
            type = MessageTypes.NOTIFICATION_POST,
            id = "env-oversized",
            timestampUtc = "2026-12-10T10:15:30.000Z",
            payload = JsonObject(mapOf("pad" to JsonPrimitive("z".repeat(17000))))
        )
        val oversized = ProtocolEnvelopeSerializer.serializeAndValidate(huge)
        assertFalse(oversized.isValid)
        assertEquals(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, oversized.errorCode)
    }

    @Test
    fun syncRemoveDismissAndAckInvariantsValidateProperly() {
        assertTrue(
            NotificationProtocolValidator.validateSync(
                NotificationSyncPayload(action = NotificationSyncActions.REQUEST_SNAPSHOT)
            ).isValid
        )

        val emptyBegin = NotificationSyncPayload(
            action = NotificationSyncActions.SNAPSHOT,
            stage = NotificationSyncStages.BEGIN,
            syncId = "sync-1",
            expectedItemCount = 0,
            totalSnapshotKeys = 0,
            totalManifestChunks = 0,
            truncatedBeyondCap = false,
            sequenceNumber = 1L
        )
        assertTrue(NotificationProtocolValidator.validateSync(emptyBegin).isValid)
        assertFalse(NotificationProtocolValidator.validateSync(emptyBegin.copy(expectedItemCount = 1)).isValid)

        assertFalse(
            NotificationProtocolValidator.validateRemove(
                NotificationRemovePayload(listOf("k1", "k1"), NotificationRemoveReasons.CANCELED, 2L)
            ).isValid
        )

        val ack = NotificationDismissAckPayload(
            results = listOf(NotificationDismissResultPayload("k1", NotificationDismissAckStatuses.ACCEPTED)),
            sequenceNumber = 3L
        )
        assertFalse(NotificationProtocolValidator.validateDismissAck(ack, replyTo = null).isValid)
        assertTrue(NotificationProtocolValidator.validateDismissAck(ack, replyTo = "env-1").isValid)
        assertTrue(
            NotificationProtocolValidator.validateDismiss(
                NotificationDismissPayload("k1"),
                envelopeId = "env-1"
            ).isValid
        )
        assertTrue(
            NotificationProtocolValidator.validateMarkRead(
                NotificationDismissPayload("k1"),
                envelopeId = "env-mark-1"
            ).isValid
        )
        assertTrue(
            NotificationProtocolValidator.validateMarkReadAck(
                NotificationDismissAckPayload(
                    results = listOf(NotificationDismissResultPayload("k1", NotificationDismissAckStatuses.ACCEPTED)),
                    sequenceNumber = 4L
                ),
                replyTo = "env-mark-1"
            ).isValid
        )
        assertFalse(
            NotificationProtocolValidator.validateMarkReadAck(
                NotificationDismissAckPayload(
                    results = listOf(NotificationDismissResultPayload("k1", NotificationDismissAckStatuses.ACCEPTED)),
                    sequenceNumber = 4L
                ),
                replyTo = null
            ).isValid
        )
        assertTrue(
            NotificationProtocolValidator.validateRemove(
                NotificationRemovePayload(listOf("k1"), NotificationRemoveReasons.MARKED_READ, 5L)
            ).isValid
        )

        val badEmptyEnd = NotificationSyncPayload(
            action = NotificationSyncActions.SNAPSHOT,
            stage = NotificationSyncStages.END,
            syncId = "sync-end-1",
            expectedItemCount = 0,
            sentItemCount = 0,
            totalSnapshotKeys = 0,
            totalManifestChunks = 1,
            complete = true,
            sequenceNumber = 4L
        )
        assertFalse(NotificationProtocolValidator.validateSync(badEmptyEnd).isValid)

        val (badPack, badPackErr) = ProtocolEnvelopeSerializer.tryPackBatches(listOf("k1"), 0) { _, _ ->
            error("Should not invoke buildEnvelope")
        }
        assertNull(badPack)
        assertNotNull(badPackErr)
    }

    @Test
    fun `validateReply and validateReplyAck enforce bounds and replyTo`() {
        val validReply = NotificationReplyPayload(
            notificationKey = "0|com.whatsapp|1",
            replyText = "On my way 👍"
        )
        assertTrue(NotificationProtocolValidator.validateReply(validReply, envelopeId = "rep-1").isValid)
        assertFalse(NotificationProtocolValidator.validateReply(validReply, envelopeId = null).isValid)
        assertFalse(NotificationProtocolValidator.validateReply(validReply.copy(replyText = "   "), envelopeId = "rep-1").isValid)
        assertFalse(
            NotificationProtocolValidator.validateReply(
                validReply.copy(replyText = "a".repeat(NotificationProtocolBounds.MAX_REPLY_TEXT_LENGTH + 1)),
                envelopeId = "rep-1"
            ).isValid
        )

        val validAck = NotificationReplyAckPayload(
            notificationKey = "0|com.whatsapp|1",
            status = NotificationReplyAckStatuses.SENT,
            sequenceNumber = 1L
        )
        assertTrue(NotificationProtocolValidator.validateReplyAck(validAck, replyTo = "rep-1").isValid)
        assertFalse(NotificationProtocolValidator.validateReplyAck(validAck, replyTo = null).isValid)
        assertFalse(NotificationProtocolValidator.validateReplyAck(validAck.copy(sequenceNumber = 0L), replyTo = "rep-1").isValid)
        assertFalse(NotificationProtocolValidator.validateReplyAck(validAck.copy(status = "unknown"), replyTo = "rep-1").isValid)
    }
}
