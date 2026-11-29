package com.nexus.android

import com.nexus.android.protocol.FileAcceptPayload
import com.nexus.android.protocol.FileCompletePayload
import com.nexus.android.protocol.FileNameSanitizer
import com.nexus.android.protocol.FileOfferPayload
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.transfers.FileTransferEnvironment
import com.nexus.android.transfers.FileTransferManager
import com.nexus.android.transfers.LocalFileMetadata
import com.nexus.android.transfers.PendingReceiveTarget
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
import java.io.InputStream
import java.io.OutputStream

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

        // Second concurrent offer blocked (1 active per peer)
        assertFalse(mgr.offerFile("content://sample/2"))

        mgr.handleControlMessage(
            MessageTypes.FILE_REJECT,
            ProtocolJson.json.encodeToJsonElement(com.nexus.android.protocol.FileRejectPayload(offerId, "declined"))
        )
        assertEquals(FileTransferState.Rejected, mgr.transfersFlow.value.first().state)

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
}
