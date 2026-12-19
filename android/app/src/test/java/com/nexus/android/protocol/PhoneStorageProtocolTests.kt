package com.nexus.android.protocol

import kotlinx.serialization.decodeFromString
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.decodeFromJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

class PhoneStorageProtocolTests {
    @Test
    fun parsesSharedDirectoryListingFixture() {
        val raw = File(fixturesDir(), "phone-storage-list-response-v1.json").readText()
        val envelope = ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw)

        assertEquals(MessageTypes.PHONE_STORAGE_LIST_RESPONSE, envelope.type)
        val response = ProtocolJson.json.decodeFromJsonElement<PhoneStorageListResponsePayload>(envelope.payload!!)
        assertEquals("DCIM", response.path)
        assertEquals("", response.parentPath)
        assertEquals("list-1", response.requestId)
        assertEquals(2, response.entries.size)
        assertTrue(response.entries[0].isDirectory)
        assertEquals("image/jpeg", response.entries[1].mimeType)
        assertEquals(123456L, response.entries[1].sizeBytes)
    }

    @Test
    fun storageControlNamesAndJsonUseTheSharedCamelCaseContract() {
        assertEquals("phone.storage.access.request", MessageTypes.PHONE_STORAGE_ACCESS_REQUEST)
        assertEquals("phone.storage.access.status", MessageTypes.PHONE_STORAGE_ACCESS_STATUS)
        assertEquals("phone.storage.list.request", MessageTypes.PHONE_STORAGE_LIST_REQUEST)
        assertEquals("phone.storage.list.cancel", MessageTypes.PHONE_STORAGE_LIST_CANCEL)
        assertEquals("phone.storage.list.response", MessageTypes.PHONE_STORAGE_LIST_RESPONSE)
        assertEquals("phone.storage.download.request", MessageTypes.PHONE_STORAGE_DOWNLOAD_REQUEST)
        assertEquals("phone.storage.download.response", MessageTypes.PHONE_STORAGE_DOWNLOAD_RESPONSE)
        assertEquals("phone.gallery.list.request", MessageTypes.PHONE_GALLERY_LIST_REQUEST)
        assertEquals("phone.gallery.thumbnail.response", MessageTypes.PHONE_GALLERY_THUMBNAIL_RESPONSE)
        assertEquals("phone.gallery.transfer.request", MessageTypes.PHONE_GALLERY_TRANSFER_REQUEST)
        assertEquals("phone.gallery.v1", Capabilities.PHONE_GALLERY_V1)

        val requestJson = ProtocolJson.json.encodeToString(PhoneStorageListRequestPayload("DCIM", "req-1"))
        assertEquals("""{"path":"DCIM","requestId":"req-1"}""", requestJson)
        assertEquals(
            """{"requestId":"req-1"}""",
            ProtocolJson.json.encodeToString(PhoneStorageListCancelPayload("req-1"))
        )

        val responseJson = ProtocolJson.json.encodeToString(
            PhoneStorageDownloadResponsePayload("DCIM/photo.jpg", true, "Queued 1 item.", "batch-1", 1)
        )
        assertEquals(
            """{"path":"DCIM/photo.jpg","accepted":true,"message":"Queued 1 item.","batchId":"batch-1","queuedCount":1}""",
            responseJson
        )
    }

    @Test
    fun protocolBoundsMatchWindowsEnvelopeAndChunkLimits() {
        assertEquals(16 * 1024, PhoneStorageProtocolBounds.MAX_ENVELOPE_BYTES)
        assertEquals(512, PhoneStorageProtocolBounds.MAX_PATH_LENGTH)
        assertEquals(30, PhoneStorageProtocolBounds.MAX_ENTRIES_PER_CHUNK)
        assertEquals(12 * 1024, PhoneStorageProtocolBounds.MAX_LIST_RESPONSE_PAYLOAD_BYTES)
        assertEquals(1024, PhoneStorageProtocolBounds.MAX_DIRECTORY_CHUNKS)
        assertEquals(128, PhoneStorageProtocolBounds.MAX_DOWNLOAD_PATHS_PER_REQUEST)
        assertEquals(256, PhoneStorageProtocolBounds.MAX_RECURSIVE_ITEMS)
        assertEquals(20, PhoneGalleryProtocolBounds.MAX_PAGE_SIZE)
        assertEquals(40, PhoneGalleryProtocolBounds.MAX_ALBUMS)
        assertEquals(8 * 1024, PhoneGalleryProtocolBounds.MAX_THUMBNAIL_BYTES)
        assertEquals(20, PhoneGalleryProtocolBounds.MAX_TRANSFER_ITEMS)
        assertFalse(PhoneStorageProtocolBounds.MAX_LIST_RESPONSE_PAYLOAD_BYTES >= PhoneStorageProtocolBounds.MAX_ENVELOPE_BYTES)

        assertEquals("pc.storage.list.request", MessageTypes.PC_STORAGE_LIST_REQUEST)
        assertEquals("pc.storage.list.response", MessageTypes.PC_STORAGE_LIST_RESPONSE)
        assertEquals("pc.storage.download.request", MessageTypes.PC_STORAGE_DOWNLOAD_REQUEST)
        assertEquals("pc.storage.download.response", MessageTypes.PC_STORAGE_DOWNLOAD_RESPONSE)
        assertEquals("pc.storage.v1", Capabilities.PC_STORAGE_V1)

        assertEquals(
            """{"path":"C:\\","requestId":"pc-req-1"}""",
            ProtocolJson.json.encodeToString(PhoneStorageListRequestPayload("C:\\", "pc-req-1"))
        )
        assertEquals(
            """{"path":"C:\\Users\\report.pdf","paths":["C:\\Users\\report.pdf"],"batchId":"pc-batch-1"}""",
            ProtocolJson.json.encodeToString(
                PhoneStorageDownloadRequestPayload(
                    """C:\Users\report.pdf""",
                    listOf("""C:\Users\report.pdf"""),
                    "pc-batch-1"
                )
            )
        )
    }

    private fun fixturesDir(): File {
        val candidates = listOf(
            File("../protocol/fixtures"),
            File("../../protocol/fixtures"),
            File("protocol/fixtures")
        )
        return candidates.firstOrNull { it.exists() && it.isDirectory }
            ?: error("Could not locate protocol/fixtures from ${File(".").absolutePath}")
    }
}
