package com.nexus.android.transfers

import android.content.Context
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import java.io.File

@Serializable
data class TransferHistoryEntry(
    val transferId: String,
    val fileName: String,
    val fileSizeBytes: Long,
    val direction: FileTransferDirection,
    val peerDeviceId: String,
    val peerDeviceName: String,
    val timestampUtc: String,
    val finalStatus: FileTransferState,
    val savedLocation: String? = null,
    val savedContentUri: String? = null,
    val sourceUri: String? = null,
    val mimeType: String? = null,
    val errorMessage: String? = null
)

interface TransferHistoryStorage {
    fun getEntries(): List<TransferHistoryEntry>
    fun recordOrUpdate(entry: TransferHistoryEntry)
    fun clear()
}

/**
 * Lightweight, atomic persistent JSON store for local transfer history on Android.
 * Never stores authorization tokens or file contents. Clearing history never deletes received files.
 * Incomplete entries from a previous process are marked Interrupted on load.
 */
class AndroidTransferHistoryStore(
    private val file: File
) : TransferHistoryStorage {
    constructor(
        context: Context,
        fileName: String = "transfer_history.json"
    ) : this(File(context.applicationContext.filesDir, fileName))

    companion object {
        const val MAX_ENTRIES = 200
    }

    private val entries = mutableListOf<TransferHistoryEntry>()

    init {
        loadInternal()
    }

    @Synchronized
    override fun getEntries(): List<TransferHistoryEntry> = entries.toList()

    @Synchronized
    override fun recordOrUpdate(entry: TransferHistoryEntry) {
        val idx = entries.indexOfFirst { it.transferId == entry.transferId }
        if (idx >= 0) {
            entries[idx] = entry
        } else {
            entries.add(0, entry)
            while (entries.size > MAX_ENTRIES) {
                entries.removeAt(entries.size - 1)
            }
        }
        saveLocked()
    }

    @Synchronized
    override fun clear() {
        entries.clear()
        saveLocked()
    }

    private fun loadInternal() {
        runCatching {
            if (!file.exists()) return
            val raw = file.readText(Charsets.UTF_8)
            val loaded = ProtocolJson.json.decodeFromString<List<TransferHistoryEntry>>(raw)
            var migrated = false
            val normalized = loaded.take(MAX_ENTRIES).map { item ->
                if (item.finalStatus == FileTransferState.Queued ||
                    item.finalStatus == FileTransferState.Offered ||
                    item.finalStatus == FileTransferState.Accepted ||
                    item.finalStatus == FileTransferState.Transferring ||
                    item.finalStatus == FileTransferState.Verifying
                ) {
                    migrated = true
                    item.copy(
                        finalStatus = FileTransferState.Interrupted,
                        errorMessage = item.errorMessage ?: "Interrupted by application restart."
                    )
                } else {
                    item
                }
            }
            entries.clear()
            entries.addAll(normalized)
            if (migrated) saveLocked()
        }
    }

    private fun saveLocked() {
        runCatching {
            file.parentFile?.mkdirs()
            val tmp = File(file.parentFile, "${file.name}.tmp")
            tmp.writeText(ProtocolJson.json.encodeToString(entries), Charsets.UTF_8)
            if (!tmp.renameTo(file)) {
                tmp.copyTo(file, overwrite = true)
                tmp.delete()
            }
        }
    }
}
