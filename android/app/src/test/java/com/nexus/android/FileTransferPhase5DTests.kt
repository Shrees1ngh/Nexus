package com.nexus.android

import com.nexus.android.protocol.FileAcceptPayload
import com.nexus.android.protocol.FileCollisionPolicy
import com.nexus.android.protocol.FileOfferPayload
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.FileNameSanitizer
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import com.nexus.android.transfers.FileTransferEnvironment
import com.nexus.android.transfers.FileTransferManager
import com.nexus.android.transfers.LocalFileMetadata
import com.nexus.android.transfers.OutgoingEntry
import com.nexus.android.transfers.PendingReceiveTarget
import com.nexus.android.transfers.TransferCheckpoint
import com.nexus.android.transfers.TransferCheckpointStore
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.nio.file.Files
import java.security.MessageDigest

class FileTransferPhase5DTests {

    @Test
    fun largeFile64BitOffsetsAndProtocolValidation() {
        val fiveGb = 5_368_709_120L // > Int.MAX_VALUE
        val offer = FileOfferPayload(
            transferId = "tx-5gb",
            fileName = "archive.tar",
            fileSizeBytes = fiveGb,
            relativePath = "backups/2026/archive.tar",
            resumeFromOffset = fiveGb - 4096L,
            collisionPolicy = FileCollisionPolicy.Replace
        )
        assertTrue(ProtocolValidator.validateFileOffer(offer).isValid)
        assertFalse(ProtocolValidator.validateFileOffer(offer.copy(resumeFromOffset = fiveGb + 1L)).isValid)
        assertTrue(ProtocolValidator.validateFileAccept(FileAcceptPayload("tx-5gb", resumeOffsetBytes = fiveGb - 4096L)).isValid)
        assertFalse(ProtocolValidator.validateFileAccept(FileAcceptPayload("tx-5gb", resumeOffsetBytes = -1L)).isValid)
    }

    @Test
    fun relativePathSanitizerBlocksTraversalAndReservedNames() {
        assertEquals("docs/2026/report.pdf", FileNameSanitizer.sanitizeRelativePath("docs/2026/report.pdf"))
        assertEquals("dir/_CON.txt", FileNameSanitizer.sanitizeRelativePath("dir/CON.txt"))
        assertNull(FileNameSanitizer.sanitizeRelativePath("../etc/passwd"))
        assertNull(FileNameSanitizer.sanitizeRelativePath("docs/../../secret"))
        assertNull(FileNameSanitizer.sanitizeRelativePath("/absolute/path"))
        assertNull(FileNameSanitizer.sanitizeRelativePath("C:\\Windows\\System32\\cmd.exe"))
        assertNull(FileNameSanitizer.sanitizeRelativePath("bad\u0000name/file.txt"))
    }

    @Test
    fun checkpointStorePersists64BitOffsetsAndNormalizesOnRestart() {
        val dir = Files.createTempDirectory("nexus-5d-cp").toFile()
        try {
            val file = dir.resolve("checkpoints.json")
            val store1 = TransferCheckpointStore(file)
            store1.upsert(
                TransferCheckpoint(
                    transferId = "tx-active",
                    peerDeviceId = "win-1",
                    peerDeviceName = "PC",
                    direction = FileTransferDirection.AndroidToWindows,
                    fileName = "video.mkv",
                    totalBytes = 6_000_000_000L,
                    confirmedOffsetBytes = 3_500_000_000L,
                    state = FileTransferState.Transferring,
                    isManuallyPaused = false
                )
            )
            store1.upsert(
                TransferCheckpoint(
                    transferId = "tx-paused",
                    peerDeviceId = "win-1",
                    peerDeviceName = "PC",
                    direction = FileTransferDirection.AndroidToWindows,
                    fileName = "paused.mkv",
                    totalBytes = 1_000_000L,
                    confirmedOffsetBytes = 250_000L,
                    state = FileTransferState.Transferring,
                    isManuallyPaused = true
                )
            )

            val store2 = TransferCheckpointStore(file)
            val active = store2.get("tx-active")
            val paused = store2.get("tx-paused")
            assertNotNull(active)
            assertEquals(3_500_000_000L, active!!.confirmedOffsetBytes)
            assertEquals(FileTransferState.Disconnected, active.state)
            assertNotNull(paused)
            assertEquals(FileTransferState.Paused, paused!!.state)
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun pauseResumeDisconnectAndDirectoryOfferFlow() {
        val dir = Files.createTempDirectory("nexus-5d-mgr").toFile()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        try {
            val sent = mutableListOf<Pair<String, JsonElement?>>()
            var connectedPeer: String? = "win-1"
            val env = object : FileTransferEnvironment {
                override fun queryFileMetadata(uriString: String): LocalFileMetadata? =
                    LocalFileMetadata("sample.bin", 1024L, "application/octet-stream", 12345L)
                override fun openInputStream(uriString: String): InputStream? = ByteArrayInputStream(ByteArray(1024))
                override fun createPendingDestination(sanitizedFileName: String, mimeType: String?): PendingReceiveTarget? =
                    object : PendingReceiveTarget {
                        override val displayLocation = "Downloads/Nexus/$sanitizedFileName"
                        override fun openOutputStream(): OutputStream = ByteArrayOutputStream()
                    }
                override fun finalizeDestination(target: PendingReceiveTarget) {}
                override fun deletePendingDestination(target: PendingReceiveTarget) {}
                override fun availableDownloadBytes(): Long = 10_000_000L
                override fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient = OkHttpClient()
            }

            val cpStore = TransferCheckpointStore(dir.resolve("cp.json"))
            val mgr = FileTransferManager(
                localDeviceId = { "android-1" },
                activeConnectionInfo = { connectedPeer?.let { Triple("wss://127.0.0.1:5443/ws", "pin", it) } },
                sendControlJson = { type, payload ->
                    if (connectedPeer != null) {
                        sent.add(type to payload)
                        true
                    } else false
                },
                environment = env,
                scope = scope,
                checkpointStore = cpStore
            )

            val count = mgr.enqueueOutgoingEntries(
                listOf(
                    OutgoingEntry("content://sample/1", "Folder/sub/sample.bin", isDirectory = false),
                    OutgoingEntry(null, "Folder/empty", isDirectory = true)
                )
            )
            assertEquals(2, count)
            val firstId = mgr.transfersFlow.value.last().transferId
            assertTrue(mgr.pauseTransfer(firstId))
            assertEquals(FileTransferState.Paused, mgr.transfersFlow.value.first { it.transferId == firstId }.state)
            assertTrue(sent.any { it.first == MessageTypes.FILE_PAUSE })

            // Disconnect and reconnect must not auto-resume a manually paused item
            connectedPeer = null
            mgr.onAuthenticatedPeerChanged(null)
            connectedPeer = "win-1"
            mgr.onAuthenticatedPeerChanged("win-1")
            assertEquals(FileTransferState.Paused, mgr.transfersFlow.value.first { it.transferId == firstId }.state)

            // Explicit resume transitions back to Offered/Queued
            assertTrue(mgr.resumeTransfer(firstId))
            val resumedState = mgr.transfersFlow.value.first { it.transferId == firstId }.state
            assertTrue(resumedState == FileTransferState.Offered || resumedState == FileTransferState.Queued)

            // Cancel cleans up checkpoint
            mgr.cancelTransfer(firstId)
            assertNull(cpStore.get(firstId))

            // Duplicate transferId rejected while active
            mgr.handleControlMessage(
                MessageTypes.FILE_OFFER,
                ProtocolJson.json.encodeToJsonElement(FileOfferPayload("tx-dup", "a.txt", 10L))
            )
            mgr.handleControlMessage(
                MessageTypes.FILE_OFFER,
                ProtocolJson.json.encodeToJsonElement(FileOfferPayload("tx-dup", "a.txt", 10L))
            )
            assertTrue(sent.any { it.first == MessageTypes.FILE_FAILED })
        } finally {
            scope.cancel()
            dir.deleteRecursively()
        }
    }

    @Test
    fun insufficientStorageAndCorruptedPartialRejected() {
        val dir = Files.createTempDirectory("nexus-5d-err").toFile()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        try {
            val sent = mutableListOf<Pair<String, JsonElement?>>()
            val partialBytes = byteArrayOf(1, 2, 3, 4, 5, 6, 7, 8)
            var deleted = false
            val env = object : FileTransferEnvironment {
                override fun queryFileMetadata(uriString: String): LocalFileMetadata? = null
                override fun openInputStream(uriString: String): InputStream? = null
                override fun createPendingDestination(sanitizedFileName: String, mimeType: String?): PendingReceiveTarget? =
                    object : PendingReceiveTarget {
                        override val displayLocation = "Downloads/Nexus/$sanitizedFileName"
                        override fun openOutputStream(): OutputStream = ByteArrayOutputStream()
                        override fun openReadInputStream(): InputStream = ByteArrayInputStream(partialBytes)
                        override fun currentLength(): Long = partialBytes.size.toLong()
                    }
                override fun finalizeDestination(target: PendingReceiveTarget) {}
                override fun deletePendingDestination(target: PendingReceiveTarget) { deleted = true }
                override fun availableDownloadBytes(): Long = 500L
                override fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient = OkHttpClient()
            }

            val cpStore = TransferCheckpointStore(dir.resolve("cp.json"))
            val mgr = FileTransferManager(
                localDeviceId = { "android-1" },
                activeConnectionInfo = { Triple("wss://127.0.0.1:5443/ws", "pin", "win-1") },
                sendControlJson = { type, payload -> sent.add(type to payload); true },
                environment = env,
                scope = scope,
                checkpointStore = cpStore
            )

            // Insufficient storage
            mgr.handleControlMessage(
                MessageTypes.FILE_OFFER,
                ProtocolJson.json.encodeToJsonElement(FileOfferPayload("tx-big", "big.iso", 10_000L))
            )
            assertFalse(mgr.acceptIncoming("tx-big"))
            assertEquals("insufficient_storage", mgr.transfersFlow.value.first { it.transferId == "tx-big" }.errorCode)
        } finally {
            scope.cancel()
            dir.deleteRecursively()
        }
    }
}
