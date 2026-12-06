package com.nexus.android.transfers

import com.nexus.android.protocol.FileCollisionPolicy
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import java.io.File
import java.time.Instant

@Serializable
data class TransferCheckpoint(
    val transferId: String,
    val peerDeviceId: String,
    val peerDeviceName: String,
    val direction: FileTransferDirection,
    val fileName: String,
    val totalBytes: Long,
    val confirmedOffsetBytes: Long,
    val state: FileTransferState,
    val isManuallyPaused: Boolean = false,
    val relativePath: String? = null,
    val isDirectory: Boolean = false,
    val sourceUri: String? = null,
    val sourceFingerprint: String? = null,
    val destinationTempPath: String? = null,
    val partialSha256Hex: String? = null,
    val collisionPolicy: FileCollisionPolicy = FileCollisionPolicy.Rename,
    val batchId: String? = null,
    val batchIndex: Int? = null,
    val batchTotalFiles: Int? = null,
    val batchTotalBytes: Long? = null,
    val retryCount: Int = 0,
    val updatedAtUtc: String = Instant.now().toString()
)

class TransferCheckpointStore(private val storageFile: File) {
    companion object {
        const val MAX_CHECKPOINTS = 256
    }

    private val lock = Any()
    private val checkpoints = mutableListOf<TransferCheckpoint>()

    init {
        loadInternal()
    }

    fun getAll(): List<TransferCheckpoint> = synchronized(lock) { checkpoints.toList() }

    fun get(transferId: String): TransferCheckpoint? = synchronized(lock) {
        checkpoints.firstOrNull { it.transferId == transferId }
    }

    fun upsert(checkpoint: TransferCheckpoint) {
        synchronized(lock) {
            val idx = checkpoints.indexOfFirst { it.transferId == checkpoint.transferId }
            if (idx >= 0) {
                checkpoints[idx] = checkpoint
            } else {
                checkpoints.add(checkpoint)
                if (checkpoints.size > MAX_CHECKPOINTS) {
                    checkpoints.removeAt(0)
                }
            }
            saveLocked()
        }
    }

    fun remove(transferId: String) {
        synchronized(lock) {
            if (checkpoints.removeAll { it.transferId == transferId }) {
                saveLocked()
            }
        }
    }

    fun clear() {
        synchronized(lock) {
            checkpoints.clear()
            saveLocked()
        }
    }

    private fun loadInternal() {
        synchronized(lock) {
            try {
                if (!storageFile.exists()) return
                val raw = storageFile.readText()
                val loaded = ProtocolJson.json.decodeFromString<List<TransferCheckpoint>>(raw)
                var migrated = false
                for (item in loaded) {
                    when (item.state) {
                        FileTransferState.Completed,
                        FileTransferState.Cancelled,
                        FileTransferState.Rejected,
                        FileTransferState.Failed -> migrated = true
                        FileTransferState.Offered,
                        FileTransferState.Accepted,
                        FileTransferState.Transferring,
                        FileTransferState.Verifying,
                        FileTransferState.Recovering -> {
                            checkpoints.add(
                                item.copy(
                                    state = if (item.isManuallyPaused) FileTransferState.Paused else FileTransferState.Disconnected
                                )
                            )
                            migrated = true
                        }
                        else -> checkpoints.add(item)
                    }
                }
                while (checkpoints.size > MAX_CHECKPOINTS) {
                    checkpoints.removeAt(0)
                }
                if (migrated) saveLocked()
            } catch (_: Exception) {
                checkpoints.clear()
            }
        }
    }

    private fun saveLocked() {
        try {
            storageFile.parentFile?.mkdirs()
            val tmp = File(storageFile.parentFile, "${storageFile.name}.tmp")
            tmp.writeText(ProtocolJson.json.encodeToString(checkpoints))
            if (!tmp.renameTo(storageFile)) {
                tmp.copyTo(storageFile, overwrite = true)
                tmp.delete()
            }
        } catch (_: Exception) {
            // Checkpoint persistence must never crash active transfers.
        }
    }
}
