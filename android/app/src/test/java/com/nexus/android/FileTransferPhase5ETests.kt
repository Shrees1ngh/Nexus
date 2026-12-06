package com.nexus.android

import com.nexus.android.protocol.FileAcceptPayload
import com.nexus.android.protocol.FileOfferPayload
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import com.nexus.android.transfers.FileTransferEnvironment
import com.nexus.android.transfers.FileTransferManager
import com.nexus.android.transfers.LocalFileMetadata
import com.nexus.android.transfers.PendingReceiveTarget
import com.nexus.android.transfers.TransferCheckpointStore
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.nio.file.Files

class FileTransferPhase5ETests {

    @Test
    fun v1ProtocolPayloadsDeserializeCleanlyForMixedVersionCompat() {
        val v1OfferJson = """{"transferId":"tx-v1","fileName":"legacy.pdf","fileSizeBytes":12345}"""
        val offer = ProtocolJson.json.decodeFromString<FileOfferPayload>(v1OfferJson)
        assertTrue(ProtocolValidator.validateFileOffer(offer).isValid)
        assertEquals(false, offer.isDirectory)
        assertNull(offer.resumeFromOffset)
        assertNull(offer.collisionPolicy)

        val v1AcceptJson = """{"transferId":"tx-v1","transferToken":"tok"}"""
        val accept = ProtocolJson.json.decodeFromString<FileAcceptPayload>(v1AcceptJson)
        assertTrue(ProtocolValidator.validateFileAccept(accept).isValid)
        assertNull(accept.resumeOffsetBytes)
    }

    @Test
    fun revokedUriPermissionFailsCleanlyWithoutRetryLoop() {
        val dir = Files.createTempDirectory("nexus-5e-sec").toFile()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        try {
            val sent = mutableListOf<Pair<String, JsonElement?>>()
            val env = object : FileTransferEnvironment {
                override fun queryFileMetadata(uriString: String): LocalFileMetadata? =
                    LocalFileMetadata("revoked.bin", 100L, "application/octet-stream", 1000L)
                override fun openInputStream(uriString: String): InputStream? =
                    throw SecurityException("Permission revoked")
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
                activeConnectionInfo = { Triple("wss://127.0.0.1:5443/ws", "pin", "win-1") },
                sendControlJson = { type, payload -> sent.add(type to payload); true },
                environment = env,
                scope = scope,
                checkpointStore = cpStore
            )

            assertEquals(1, mgr.enqueueOutgoingFiles(listOf("content://revoked/1")))
            val txId = mgr.transfersFlow.value.first().transferId
            mgr.handleControlMessage(
                MessageTypes.FILE_ACCEPT,
                ProtocolJson.json.encodeToJsonElement(FileAcceptPayload(txId, transferToken = "tok"))
            )
            val snap = mgr.transfersFlow.value.first { it.transferId == txId }
            assertEquals(FileTransferState.Failed, snap.state)
            assertEquals("permission_denied", snap.errorCode)
        } finally {
            scope.cancel()
            dir.deleteRecursively()
        }
    }

    @Test
    fun manySmallFilesPauseResumeAndCancelStress() {
        val dir = Files.createTempDirectory("nexus-5e-stress").toFile()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        try {
            val env = object : FileTransferEnvironment {
                override fun queryFileMetadata(uriString: String): LocalFileMetadata? =
                    LocalFileMetadata("small.txt", 16L, "text/plain", 1000L)
                override fun openInputStream(uriString: String): InputStream? = null
                override fun createPendingDestination(sanitizedFileName: String, mimeType: String?): PendingReceiveTarget? = null
                override fun finalizeDestination(target: PendingReceiveTarget) {}
                override fun deletePendingDestination(target: PendingReceiveTarget) {}
                override fun availableDownloadBytes(): Long = 10_000_000L
                override fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient = OkHttpClient()
            }
            val mgr = FileTransferManager(
                localDeviceId = { "android-1" },
                activeConnectionInfo = { Triple("wss://127.0.0.1:5443/ws", "pin", "win-1") },
                sendControlJson = { _, _ -> true },
                environment = env,
                scope = scope,
                checkpointStore = TransferCheckpointStore(dir.resolve("cp.json"))
            )
            val uris = (1..25).map { "content://test/$it" }
            assertEquals(25, mgr.enqueueOutgoingFiles(uris))
            val firstId = mgr.transfersFlow.value.last().transferId
            assertTrue(mgr.pauseTransfer(firstId))
            assertTrue(mgr.resumeTransfer(firstId))
            mgr.cancelAllTransfers()
            assertTrue(mgr.transfersFlow.value.all { it.state == FileTransferState.Cancelled })
        } finally {
            scope.cancel()
            dir.deleteRecursively()
        }
    }
}
