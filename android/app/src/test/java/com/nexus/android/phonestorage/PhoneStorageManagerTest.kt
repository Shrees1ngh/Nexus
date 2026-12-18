package com.nexus.android.phonestorage

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PhoneStorageDownloadRequestPayload
import com.nexus.android.protocol.PhoneStorageDownloadResponsePayload
import com.nexus.android.protocol.PhoneStorageEntryPayload
import com.nexus.android.protocol.PhoneStorageListRequestPayload
import com.nexus.android.protocol.PhoneStorageListResponsePayload
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.transfers.OutgoingEntry
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

class PhoneStorageManagerTest {
    @Test
    fun `browses shared storage and queues file and folder downloads`() {
        val root = Files.createTempDirectory("nexus-shared-storage").toFile()
        try {
            val documents = File(root, "Documents").apply { mkdir() }
            File(documents, "report.txt").writeText("Nexus file")
            val messages = LinkedBlockingQueue<Pair<String, JsonElement?>>()
            var queuedEntries: List<OutgoingEntry> = emptyList()
            val manager = PhoneStorageManager(
                storageRoot = { root },
                hasStorageAccess = { true },
                sendControlJson = { _, type, payload ->
                    messages.offer(type to payload)
                    true
                },
                enqueueDownloadEntries = { _, entries, _ ->
                    queuedEntries = entries
                    entries.size
                }
            )

            assertTrue(manager.uiState.value.granted)
            assertEquals("Internal shared storage", manager.uiState.value.rootName)

            manager.handleMessage(
                "windows-host",
                MessageTypes.PHONE_STORAGE_LIST_REQUEST,
                ProtocolJson.json.encodeToJsonElement(PhoneStorageListRequestPayload("", "root-list"))
            )
            val rootResponse = nextListResponse(messages)
            assertTrue(rootResponse.success)
            assertTrue(rootResponse.entries.any { it.name == "Documents" && it.isDirectory })

            manager.handleMessage(
                "windows-host",
                MessageTypes.PHONE_STORAGE_LIST_REQUEST,
                ProtocolJson.json.encodeToJsonElement(PhoneStorageListRequestPayload("Documents", "folder-list"))
            )
            val folderResponse = nextListResponse(messages)
            assertEquals("Documents", folderResponse.path)
            assertEquals(listOf("report.txt"), folderResponse.entries.map(PhoneStorageEntryPayload::name))

            manager.handleMessage(
                "windows-host",
                MessageTypes.PHONE_STORAGE_DOWNLOAD_REQUEST,
                ProtocolJson.json.encodeToJsonElement(
                    PhoneStorageDownloadRequestPayload(
                        path = "Documents",
                        paths = listOf("Documents"),
                        batchId = "batch-1"
                    )
                )
            )
            val downloadMessage = messages.poll(3, TimeUnit.SECONDS)
            assertNotNull(downloadMessage)
            assertEquals(MessageTypes.PHONE_STORAGE_DOWNLOAD_RESPONSE, downloadMessage!!.first)
            val downloadResponse = ProtocolJson.json.decodeFromJsonElement<PhoneStorageDownloadResponsePayload>(
                downloadMessage.second!!
            )
            assertTrue(downloadResponse.accepted)
            assertEquals("batch-1", downloadResponse.batchId)
            assertEquals(1, queuedEntries.size)
            assertTrue(queuedEntries.single().uriString!!.startsWith("file:"))
            assertEquals("Documents/report.txt", queuedEntries.single().relativePath)
        } finally {
            root.deleteRecursively()
        }
    }

    @Test
    fun `rejects traversal and does not list storage without permission`() {
        val root = Files.createTempDirectory("nexus-shared-storage-denied").toFile()
        try {
            val messages = LinkedBlockingQueue<Pair<String, JsonElement?>>()
            val manager = PhoneStorageManager(
                storageRoot = { root },
                hasStorageAccess = { false },
                sendControlJson = { _, type, payload ->
                    messages.offer(type to payload)
                    true
                }
            )

            assertFalse(manager.uiState.value.granted)
            manager.handleMessage(
                "windows-host",
                MessageTypes.PHONE_STORAGE_LIST_REQUEST,
                ProtocolJson.json.encodeToJsonElement(PhoneStorageListRequestPayload("", "denied-list"))
            )
            val denied = nextListResponse(messages)
            assertFalse(denied.success)
            assertTrue(denied.error.orEmpty().contains("access", ignoreCase = true))

            val allowedManager = PhoneStorageManager(
                storageRoot = { root },
                hasStorageAccess = { true },
                sendControlJson = { _, type, payload ->
                    messages.offer(type to payload)
                    true
                }
            )
            allowedManager.handleMessage(
                "windows-host",
                MessageTypes.PHONE_STORAGE_LIST_REQUEST,
                ProtocolJson.json.encodeToJsonElement(PhoneStorageListRequestPayload("../outside", "bad-path"))
            )
            val traversal = nextListResponse(messages)
            assertFalse(traversal.success)
            assertTrue(traversal.error.orEmpty().contains("Invalid", ignoreCase = true))
        } finally {
            root.deleteRecursively()
        }
    }

    private fun nextListResponse(
        messages: LinkedBlockingQueue<Pair<String, JsonElement?>>
    ): PhoneStorageListResponsePayload {
        val message = messages.poll(3, TimeUnit.SECONDS)
        assertNotNull(message)
        assertEquals(MessageTypes.PHONE_STORAGE_LIST_RESPONSE, message!!.first)
        return ProtocolJson.json.decodeFromJsonElement(message.second!!)
    }
}
