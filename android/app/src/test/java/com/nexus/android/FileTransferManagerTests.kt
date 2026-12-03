package com.nexus.android

import com.nexus.android.protocol.FileAcceptPayload
import com.nexus.android.protocol.FileCompletePayload
import com.nexus.android.protocol.FileNameSanitizer
import com.nexus.android.protocol.FileOfferPayload
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.transfers.AndroidTransferHistoryStore
import com.nexus.android.transfers.FileTransferEnvironment
import com.nexus.android.transfers.FileTransferManager
import com.nexus.android.transfers.LocalFileMetadata
import com.nexus.android.transfers.PendingReceiveTarget
import com.nexus.android.transfers.TransferHistoryEntry
import com.nexus.android.transfers.TransferHistoryStorage
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.nio.file.Files

class FileTransferManagerTests {

    private class FakeEnv : FileTransferEnvironment {
        var availBytes: Long? = 10_000_000_000L
        val deletedTargets = mutableListOf<String>()
        val finalizedTargets = mutableListOf<String>()
        private val out = ByteArrayOutputStream()

        override fun queryFileMetadata(uriString: String) = LocalFileMetadata("sample.bin", 4L, "application/octet-stream")
        override fun openInputStream(uriString: String): InputStream = ByteArrayInputStream(byteArrayOf(1, 2, 3, 4))
        override fun createPendingDestination(sanitizedFileName: String, mimeType: String?) = object : PendingReceiveTarget {
            override val displayLocation: String = "Downloads/Nexus/$sanitizedFileName"
            override fun openOutputStream(): OutputStream = out
        }
        override fun finalizeDestination(target: PendingReceiveTarget) {
            finalizedTargets.add(target.displayLocation)
        }
        override fun deletePendingDestination(target: PendingReceiveTarget) {
            deletedTargets.add(target.displayLocation)
        }
        override fun availableDownloadBytes(): Long? = availBytes
        override fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient = OkHttpClient()
    }

    @Test
    fun fileNameSanitizerStripsTraversalAndReservedNames() {
        assertEquals("evil.exe", FileNameSanitizer.sanitize("../../Windows/evil.exe"))
        assertEquals("secret.txt", FileNameSanitizer.sanitize("..\\..\\secret.txt"))
        assertEquals("_CON.txt", FileNameSanitizer.sanitize("CON.txt"))
        assertEquals("received_file", FileNameSanitizer.sanitize(".."))
    }

    @Test
    fun managerHandlesOfferRejectCancelDuplicateAndInsufficientStorage() {
        val sent = mutableListOf<Pair<String, JsonElement?>>()
        val env = FakeEnv()
        val mgr = FileTransferManager(
            localDeviceId = { "android-1" },
            activeConnectionInfo = { Triple("wss://192.168.1.50:5443/ws", "00".repeat(32), "host-1") },
            sendControlJson = { type, payload ->
                sent.add(type to payload)
                true
            },
            environment = env,
            scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        )

        // 1) Outgoing offer & rejection
        assertTrue(mgr.offerFile("content://sample/1"))
        val offerId = mgr.transfersFlow.value.first().transferId
        assertEquals(FileTransferState.Offered, mgr.transfersFlow.value.first().state)
        assertEquals(MessageTypes.FILE_OFFER, sent.last().first)

        // Second concurrent offer is queued sequentially rather than sent concurrently (1 active per peer)
        val offerCountBeforeSecond = sent.count { it.first == MessageTypes.FILE_OFFER }
        assertTrue(mgr.offerFile("content://sample/2"))
        assertEquals(offerCountBeforeSecond, sent.count { it.first == MessageTypes.FILE_OFFER })
        assertEquals(1, mgr.transfersFlow.value.count { it.state == FileTransferState.Queued })

        mgr.handleControlMessage(
            MessageTypes.FILE_REJECT,
            ProtocolJson.json.encodeToJsonElement(com.nexus.android.protocol.FileRejectPayload(offerId, "declined"))
        )
        assertEquals(FileTransferState.Rejected, mgr.transfersFlow.value.first { it.transferId == offerId }.state)
        mgr.cancelAllTransfers()

        // 2) Incoming offer with insufficient storage -> fails & sends file.failed
        env.availBytes = 100L
        mgr.handleControlMessage(
            MessageTypes.FILE_OFFER,
            ProtocolJson.json.encodeToJsonElement(FileOfferPayload("tx-big", "../../big.iso", 1_000_000L))
        )
        val incoming = mgr.transfersFlow.value.first { it.transferId == "tx-big" }
        assertEquals("big.iso", incoming.fileName)
        assertEquals(FileTransferDirection.WindowsToAndroid, incoming.direction)
        assertFalse(mgr.acceptIncoming("tx-big"))
        assertEquals(FileTransferState.Failed, mgr.transfersFlow.value.first { it.transferId == "tx-big" }.state)
        assertEquals(MessageTypes.FILE_FAILED, sent.last().first)

        // 3) Duplicate transferId -> sends file.failed
        mgr.handleControlMessage(
            MessageTypes.FILE_OFFER,
            ProtocolJson.json.encodeToJsonElement(FileOfferPayload("tx-big", "dup.iso", 10L))
        )
        assertEquals(MessageTypes.FILE_FAILED, sent.last().first)

        // 4) Incoming offer -> accept -> cancel
        env.availBytes = 10_000_000L
        mgr.handleControlMessage(
            MessageTypes.FILE_OFFER,
            ProtocolJson.json.encodeToJsonElement(FileOfferPayload("tx-cancel", "doc.pdf", 500L))
        )
        assertTrue(mgr.acceptIncoming("tx-cancel"))
        assertEquals(MessageTypes.FILE_ACCEPT, sent.last().first)
        mgr.cancelTransfer("tx-cancel", "user_cancelled")
        assertEquals(FileTransferState.Cancelled, mgr.transfersFlow.value.first { it.transferId == "tx-cancel" }.state)
        assertEquals(MessageTypes.FILE_CANCEL, sent.last().first)
    }

    @Test
    fun externalShareRequiresChosenPeerAndAppendsBehindExistingTransfer() {
        val released = mutableListOf<String>()
        val env = object : FileTransferEnvironment by FakeEnv() {
            override fun queryFileMetadata(uriString: String) = LocalFileMetadata("test.bin", 12, null)
            override fun releaseTemporarySource(source: String) { released.add(source) }
        }
        var peer: String? = "PC1"
        val manager = FileTransferManager({ "phone" }, { peer?.let { Triple("wss://local/ws", "pin", it) } },
            { _, _ -> true }, env)
        val source = "nexus-stage:" + "a".repeat(32)
        assertEquals(1, manager.enqueueOutgoingFiles(listOf("content://document/original")))
        assertEquals(0, manager.enqueueOutgoingFiles(listOf(source), "PC2"))
        assertEquals(1, manager.enqueueOutgoingFiles(listOf(source), "PC1"))
        val queued = manager.transfersFlow.value.single { it.state == FileTransferState.Queued }
        manager.cancelTransfer(queued.transferId)
        assertEquals(listOf(source), released)
        peer = null
        assertEquals(0, manager.enqueueOutgoingFiles(listOf(source), "PC1"))
        assertFalse(manager.retryTransfer(queued.transferId))
    }

    @Test
    fun phase5bSequentialQueueCancelRemoveRetryAndContentUriFailure() {
        val sent = mutableListOf<Pair<String, JsonElement?>>()
        var failMissingUri = false
        val env = object : FileTransferEnvironment {
            override fun queryFileMetadata(uriString: String): LocalFileMetadata? {
                if (failMissingUri || uriString.contains("missing")) return null
                val name = uriString.substringAfterLast('/') + ".bin"
                return LocalFileMetadata(name, 100L, "application/octet-stream")
            }
            override fun openInputStream(uriString: String): InputStream = ByteArrayInputStream(ByteArray(100))
            override fun createPendingDestination(sanitizedFileName: String, mimeType: String?) = null
            override fun finalizeDestination(target: PendingReceiveTarget) {}
            override fun deletePendingDestination(target: PendingReceiveTarget) {}
            override fun availableDownloadBytes(): Long? = 10_000_000L
            override fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient = OkHttpClient()
        }

        val mgr = FileTransferManager(
            localDeviceId = { "android-1" },
            activeConnectionInfo = { Triple("wss://192.168.1.50:5443/ws", "00".repeat(32), "host-1") },
            sendControlJson = { type, payload ->
                sent.add(type to payload)
                true
            },
            environment = env,
            scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        )

        // Missing SAF URI is skipped cleanly while valid URIs enqueue
        val queuedCount = mgr.enqueueOutgoingFiles(
            listOf("content://doc/one", "content://doc/missing", "content://doc/two", "content://doc/three")
        )
        assertEquals(3, queuedCount)
        assertEquals(3, mgr.transfersFlow.value.size)

        // Only first item offered sequentially
        assertEquals(1, mgr.transfersFlow.value.count { it.state == FileTransferState.Offered })
        assertEquals(2, mgr.transfersFlow.value.count { it.state == FileTransferState.Queued })

        // Aggregate batch summary reflects 3 files, 300 bytes
        assertEquals(3, mgr.batchProgressFlow.value.totalFiles)
        assertEquals(300L, mgr.batchProgressFlow.value.totalBytes)

        // Remove second queued item
        val second = mgr.transfersFlow.value.first { it.fileName == "two.bin" }
        assertTrue(mgr.removeQueuedTransfer(second.transferId))
        assertEquals(2, mgr.transfersFlow.value.size)

        // Reject first item -> queue advances automatically to "three.bin"
        val first = mgr.transfersFlow.value.first { it.fileName == "one.bin" }
        mgr.handleControlMessage(
            MessageTypes.FILE_REJECT,
            ProtocolJson.json.encodeToJsonElement(com.nexus.android.protocol.FileRejectPayload(first.transferId, "Declined"))
        )
        assertEquals(FileTransferState.Rejected, mgr.transfersFlow.value.first { it.transferId == first.transferId }.state)
        assertEquals(FileTransferState.Offered, mgr.transfersFlow.value.first { it.fileName == "three.bin" }.state)

        // Retry rejected first item -> enters Queued
        assertTrue(mgr.retryTransfer(first.transferId))
        assertEquals(1, mgr.transfersFlow.value.count { it.state == FileTransferState.Queued })

        // CancelAll cancels both active and queued items
        mgr.cancelAllTransfers()
        assertTrue(
            mgr.transfersFlow.value.none {
                it.state == FileTransferState.Queued || it.state == FileTransferState.Offered
            }
        )
    }

    @Test
    fun phase5bBatchAcceptRejectAutoAcceptStorageAndDisconnect() {
        val sent = mutableListOf<Pair<String, JsonElement?>>()
        var autoAccept = false
        val env = FakeEnv()
        val mgr = FileTransferManager(
            localDeviceId = { "android-1" },
            activeConnectionInfo = { Triple("wss://192.168.1.50:5443/ws", "00".repeat(32), "host-1") },
            sendControlJson = { type, payload ->
                sent.add(type to payload)
                true
            },
            environment = env,
            autoAcceptTrustedFiles = { autoAccept },
            scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        )

        // Batch reject rejects current offer and auto-rejects subsequent offer in same batch
        mgr.handleControlMessage(
            MessageTypes.FILE_OFFER,
            ProtocolJson.json.encodeToJsonElement(
                FileOfferPayload("b1-1", "a.txt", 100L, batchId = "b1", batchIndex = 1, batchTotalFiles = 2, batchTotalBytes = 200L)
            )
        )
        assertEquals(FileTransferState.Offered, mgr.transfersFlow.value.first { it.transferId == "b1-1" }.state)
        mgr.rejectBatch("b1")
        assertEquals(FileTransferState.Rejected, mgr.transfersFlow.value.first { it.transferId == "b1-1" }.state)
        mgr.handleControlMessage(
            MessageTypes.FILE_OFFER,
            ProtocolJson.json.encodeToJsonElement(
                FileOfferPayload("b1-2", "b.txt", 100L, batchId = "b1", batchIndex = 2, batchTotalFiles = 2, batchTotalBytes = 200L)
            )
        )
        assertEquals(FileTransferState.Rejected, mgr.transfersFlow.value.first { it.transferId == "b1-2" }.state)

        // Batch accept accepts current and subsequent offer in same batch
        mgr.handleControlMessage(
            MessageTypes.FILE_OFFER,
            ProtocolJson.json.encodeToJsonElement(
                FileOfferPayload("b2-1", "c.txt", 100L, batchId = "b2", batchIndex = 1, batchTotalFiles = 2, batchTotalBytes = 200L)
            )
        )
        mgr.acceptBatch("b2")
        assertEquals(FileTransferState.Accepted, mgr.transfersFlow.value.first { it.transferId == "b2-1" }.state)
        mgr.cancelAllActive("network_lost")
        assertEquals(FileTransferState.Cancelled, mgr.transfersFlow.value.first { it.transferId == "b2-1" }.state)

        // Auto-accept enabled still enforces insufficient_storage
        autoAccept = true
        env.availBytes = 50L
        mgr.handleControlMessage(
            MessageTypes.FILE_OFFER,
            ProtocolJson.json.encodeToJsonElement(FileOfferPayload("auto-big", "huge.bin", 50_000L))
        )
        assertEquals(FileTransferState.Failed, mgr.transfersFlow.value.first { it.transferId == "auto-big" }.state)
    }

    @Test
    fun phase5bHistoryStorePersistsAndMarksIncompleteInterruptedOnRestart() {
        val tempDir = Files.createTempDirectory("nexus-android-hist").toFile()
        try {
            val file = File(tempDir, "history.json")
            val store1 = AndroidTransferHistoryStore(file)
            store1.recordOrUpdate(
                TransferHistoryEntry(
                    transferId = "tx-done",
                    fileName = "ok.png",
                    fileSizeBytes = 100L,
                    direction = FileTransferDirection.WindowsToAndroid,
                    peerDeviceId = "host-1",
                    peerDeviceName = "Desktop",
                    timestampUtc = "2026-11-29T12:00:00Z",
                    finalStatus = FileTransferState.Completed
                )
            )
            store1.recordOrUpdate(
                TransferHistoryEntry(
                    transferId = "tx-mid",
                    fileName = "mid.bin",
                    fileSizeBytes = 500L,
                    direction = FileTransferDirection.AndroidToWindows,
                    peerDeviceId = "host-1",
                    peerDeviceName = "Desktop",
                    timestampUtc = "2026-11-29T12:00:01Z",
                    finalStatus = FileTransferState.Transferring
                )
            )

            val store2 = AndroidTransferHistoryStore(file)
            val entries = store2.getEntries()
            assertEquals(2, entries.size)
            assertEquals(FileTransferState.Completed, entries.first { it.transferId == "tx-done" }.finalStatus)
            assertEquals(FileTransferState.Interrupted, entries.first { it.transferId == "tx-mid" }.finalStatus)

            store2.clear()
            assertTrue(store2.getEntries().isEmpty())
        } finally {
            tempDir.deleteRecursively()
        }
    }
}
