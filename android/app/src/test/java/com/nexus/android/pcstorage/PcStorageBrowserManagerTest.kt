package com.nexus.android.pcstorage

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PhoneStorageDownloadRequestPayload
import com.nexus.android.protocol.PhoneStorageEntryPayload
import com.nexus.android.protocol.PhoneStorageListRequestPayload
import com.nexus.android.protocol.PhoneStorageListResponsePayload
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PcStorageBrowserManagerTest {
    @Test
    fun permissionChangesInvalidateOldRequests() {
        val sent = mutableListOf<JsonElement?>()
        val manager = PcStorageBrowserManager({ _, _, payload -> sent.add(payload) }, {}, {})
        manager.ensureLoaded("host")
        val id = ProtocolJson.json.decodeFromJsonElement<PhoneStorageListRequestPayload>(sent.single()!!).requestId
        fun respond(code: String) = manager.handleIncomingMessage("host", MessageTypes.PC_STORAGE_LIST_RESPONSE,
            ProtocolJson.json.encodeToJsonElement(PhoneStorageListResponsePayload(
                path = "", entries = emptyList(), requestId = id, success = false, errorCode = code)))
        respond("storage_disabled")
        assertTrue(manager.uiState.value.errorMessage!!.startsWith("PC storage access is disabled."))
        assertEquals(1, sent.size)
        respond("storage_changed")
        assertEquals(2, sent.size)
        respond("storage_revoked")
        respond("storage_disabled")
        assertFalse(manager.uiState.value.isLoading)
        assertEquals("Storage access has been removed by your computer.", manager.uiState.value.errorMessage)
        manager.disconnect()
        assertEquals(PcStorageUiState(), manager.uiState.value)
    }

    @Test
    fun `listing responses populate the browser and requested downloads use preapproved batch IDs`() {
        val sent = mutableListOf<Pair<String, JsonElement?>>()
        val preapproved = mutableSetOf<String>()
        val manager = PcStorageBrowserManager(
            sendControlJson = { _, type, payload ->
                if (type == MessageTypes.PC_STORAGE_DOWNLOAD_REQUEST) {
                    val request = ProtocolJson.json.decodeFromJsonElement<PhoneStorageDownloadRequestPayload>(payload!!)
                    assertTrue(request.batchId != null && request.batchId in preapproved)
                }
                sent += type to payload
                true
            },
            markBatchForAutoAccept = { preapproved += it },
            clearBatchAutoAccept = { preapproved -= it }
        )

        manager.ensureLoaded("host-1")
        val listRequest = ProtocolJson.json.decodeFromJsonElement<PhoneStorageListRequestPayload>(
            sent.last().second!!
        )
        assertEquals(MessageTypes.PC_STORAGE_LIST_REQUEST, sent.last().first)
        manager.handleIncomingMessage(
            "host-1",
            MessageTypes.PC_STORAGE_LIST_RESPONSE,
            ProtocolJson.json.encodeToJsonElement(
                PhoneStorageListResponsePayload(
                    path = "",
                    parentPath = null,
                    entries = listOf(PhoneStorageEntryPayload("Local Disk (C:)", "C:\\", true)),
                    requestId = listRequest.requestId
                )
            )
        )

        assertFalse(manager.uiState.value.isLoading)
        assertEquals("C:\\", manager.uiState.value.entries.single().path)
        assertTrue(manager.download(listOf("C:\\Users\\me\\report.pdf")))
        val downloadRequest = ProtocolJson.json.decodeFromJsonElement<PhoneStorageDownloadRequestPayload>(
            sent.last().second!!
        )
        assertEquals(MessageTypes.PC_STORAGE_DOWNLOAD_REQUEST, sent.last().first)
        assertEquals(listOf("C:\\Users\\me\\report.pdf"), downloadRequest.paths)
        assertTrue(downloadRequest.batchId != null && downloadRequest.batchId in preapproved)
    }

    @Test
    fun `malformed listing entries are rejected without exposing them`() {
        val sent = mutableListOf<Pair<String, JsonElement?>>()
        val manager = PcStorageBrowserManager(
            sendControlJson = { _, type, payload ->
                sent += type to payload
                true
            },
            markBatchForAutoAccept = {},
            clearBatchAutoAccept = {}
        )
        manager.ensureLoaded("host-1")
        val request = ProtocolJson.json.decodeFromJsonElement<PhoneStorageListRequestPayload>(sent.last().second!!)

        manager.handleIncomingMessage(
            "host-1",
            MessageTypes.PC_STORAGE_LIST_RESPONSE,
            ProtocolJson.json.encodeToJsonElement(
                PhoneStorageListResponsePayload(
                    path = "",
                    parentPath = null,
                    entries = listOf(PhoneStorageEntryPayload("bad", "C:\\Users\\..\\secret", true)),
                    requestId = request.requestId
                )
            )
        )

        assertTrue(manager.uiState.value.entries.isEmpty())
        assertTrue(manager.uiState.value.errorMessage?.contains("invalid", ignoreCase = true) == true)
    }
}
