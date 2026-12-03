package com.nexus.android.transfers

import android.content.ContentValues
import com.nexus.android.sharing.ShareStaging
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.StatFs
import android.provider.MediaStore
import android.provider.OpenableColumns
import com.nexus.android.protocol.FileAcceptPayload
import com.nexus.android.protocol.FileCancelPayload
import com.nexus.android.protocol.FileCompletePayload
import com.nexus.android.protocol.FileFailedPayload
import com.nexus.android.protocol.FileNameSanitizer
import com.nexus.android.protocol.FileOfferPayload
import com.nexus.android.protocol.FileProgressPayload
import com.nexus.android.protocol.FileRejectPayload
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import com.nexus.android.security.PinnedTlsFactory
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.Call
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody
import okio.BufferedSink
import java.io.File
import java.io.FileOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.URI
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

data class LocalFileMetadata(
    val fileName: String,
    val sizeBytes: Long,
    val mimeType: String?
)

interface PendingReceiveTarget {
    val displayLocation: String
    val contentUriString: String?
        get() = null
    fun openOutputStream(): OutputStream
}

interface FileTransferEnvironment {
    fun releaseTemporarySource(source: String) {}
    fun queryFileMetadata(uriString: String): LocalFileMetadata?
    fun openInputStream(uriString: String): InputStream?
    fun createPendingDestination(sanitizedFileName: String, mimeType: String?): PendingReceiveTarget?
    fun finalizeDestination(target: PendingReceiveTarget)
    fun deletePendingDestination(target: PendingReceiveTarget)
    fun availableDownloadBytes(): Long?
    fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient
}

class AndroidFileTransferEnvironment(context: Context) : FileTransferEnvironment {
    private val appContext = context.applicationContext

    private class MediaStoreTarget(
        val uri: Uri,
        override val displayLocation: String,
        private val context: Context
    ) : PendingReceiveTarget {
        override val contentUriString: String = uri.toString()
        override fun openOutputStream(): OutputStream =
            context.contentResolver.openOutputStream(uri)
                ?: throw IllegalStateException("Unable to open MediaStore output stream.")
    }

    private class LegacyFileTarget(
        val file: File,
        override val displayLocation: String
    ) : PendingReceiveTarget {
        override fun openOutputStream(): OutputStream = FileOutputStream(file, false)
    }

    override fun releaseTemporarySource(source: String) = ShareStaging.release(appContext, source)

    override fun queryFileMetadata(uriString: String): LocalFileMetadata? {
        if (ShareStaging.isStaged(uriString)) {
            val file = ShareStaging.resolve(appContext, uriString) ?: return null
            return LocalFileMetadata(file.name, file.length(), java.net.URLConnection.guessContentTypeFromName(file.name))
        }
        val uri = runCatching { Uri.parse(uriString) }.getOrNull() ?: return null
        runCatching {
            appContext.contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        val mime = runCatching { appContext.contentResolver.getType(uri) }.getOrNull()
        var name: String? = null
        var size: Long = -1L
        runCatching {
            appContext.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)
                ?.use { cursor ->
                    if (cursor.moveToFirst()) {
                        val nameIdx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                        val sizeIdx = cursor.getColumnIndex(OpenableColumns.SIZE)
                        if (nameIdx >= 0) name = cursor.getString(nameIdx)
                        if (sizeIdx >= 0 && !cursor.isNull(sizeIdx)) size = cursor.getLong(sizeIdx)
                    }
                }
        }
        val finalName = FileNameSanitizer.SanitizeFallback(name ?: uri.lastPathSegment)
        if (size < 0L) {
            size = runCatching {
                appContext.contentResolver.openAssetFileDescriptor(uri, "r")?.use { it.length } ?: -1L
            }.getOrDefault(-1L)
        }
        if (size < 0L) return null
        return LocalFileMetadata(finalName, size, mime)
    }

    override fun openInputStream(uriString: String): InputStream? {
        if (ShareStaging.isStaged(uriString)) return ShareStaging.resolve(appContext, uriString)?.inputStream()
        val uri = runCatching { Uri.parse(uriString) }.getOrNull() ?: return null
        return runCatching { appContext.contentResolver.openInputStream(uri) }.getOrNull()
    }

    override fun createPendingDestination(sanitizedFileName: String, mimeType: String?): PendingReceiveTarget? {
        val safeName = FileNameSanitizer.sanitize(sanitizedFileName)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                put(MediaStore.Downloads.MIME_TYPE, mimeType ?: "application/octet-stream")
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/Nexus")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = appContext.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: return null
            return MediaStoreTarget(uri, "Downloads/Nexus/$safeName", appContext)
        }

        @Suppress("DEPRECATION")
        val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Nexus")
        if (!dir.exists() && !dir.mkdirs()) return null
        var candidate = File(dir, safeName)
        if (candidate.exists()) {
            val dot = safeName.lastIndexOf('.')
            val stem = if (dot > 0) safeName.substring(0, dot) else safeName
            val ext = if (dot > 0) safeName.substring(dot) else ""
            for (i in 1..10_000) {
                val next = File(dir, "$stem ($i)$ext")
                if (!next.exists()) {
                    candidate = next
                    break
                }
            }
        }
        return LegacyFileTarget(candidate, candidate.absolutePath)
    }

    override fun finalizeDestination(target: PendingReceiveTarget) {
        if (target is MediaStoreTarget && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.IS_PENDING, 0)
            }
            appContext.contentResolver.update(target.uri, values, null, null)
        }
    }

    override fun deletePendingDestination(target: PendingReceiveTarget) {
        when (target) {
            is MediaStoreTarget -> runCatching { appContext.contentResolver.delete(target.uri, null, null) }
            is LegacyFileTarget -> runCatching { if (target.file.exists()) target.file.delete() }
        }
    }

    override fun availableDownloadBytes(): Long? = runCatching {
        @Suppress("DEPRECATION")
        val dir = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS)
        val targetPath = if (dir.exists()) dir.absolutePath else appContext.filesDir.absolutePath
        StatFs(targetPath).availableBytes
    }.getOrNull()

    override fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient =
        PinnedTlsFactory.createPinnedOkHttpClient(tlsPinSha256).newBuilder()
            .callTimeout(0, TimeUnit.MILLISECONDS)
            .readTimeout(60, TimeUnit.SECONDS)
            .writeTimeout(60, TimeUnit.SECONDS)
            .build()
}

private fun FileNameSanitizer.SanitizeFallback(raw: String?): String = sanitize(raw)

data class FileTransferSnapshot(
    val transferId: String,
    val direction: FileTransferDirection,
    val fileName: String,
    val totalBytes: Long,
    val bytesTransferred: Long = 0L,
    val speedBytesPerSec: Long = 0L,
    val etaSeconds: Long? = null,
    val state: FileTransferState = FileTransferState.Offered,
    val savedLocation: String? = null,
    val errorCode: String? = null,
    val errorMessage: String? = null,
    val batchId: String? = null,
    val queuePosition: Int = 1,
    val totalInBatch: Int = 1,
    val mimeType: String? = null,
    val sourceUri: String? = null,
    val savedContentUri: String? = null
)

data class BatchProgressSnapshot(
    val totalFiles: Int = 0,
    val completedFiles: Int = 0,
    val activeOrQueuedFiles: Int = 0,
    val bytesTransferred: Long = 0L,
    val totalBytes: Long = 0L,
    val percent: Float = 0f,
    val smoothedSpeedBytesPerSec: Long = 0L,
    val etaSeconds: Long? = null,
    val currentBatchId: String? = null
)

class FileTransferManager(
    private val localDeviceId: () -> String,
    private val activeConnectionInfo: () -> Triple<String, String, String>?, // wssUrl, tlsPin, hostDeviceId
    private val sendControlJson: (type: String, payload: JsonElement?) -> Boolean,
    private val environment: FileTransferEnvironment,
    private val bufferSizeBytes: Int = 64 * 1024,
    private val progressIntervalMs: Long = 250L,
    private val onStatusLog: (String) -> Unit = {},
    private val onTransferCompleted: (FileTransferSnapshot) -> Unit = {},
    private val onIncomingOffer: (FileTransferSnapshot) -> Unit = {},
    private val autoAcceptTrustedFiles: () -> Boolean = { false },
    private val historyStore: TransferHistoryStorage? = null,
    private val peerDisplayName: (String) -> String = { it },
    private val sendOfferToPeer: ((String, JsonElement) -> Boolean)? = null,
    private val scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
) {
    companion object {
        const val HEADER_DEVICE_ID = "X-Nexus-Device-Id"
        const val HEADER_TRANSFER_TOKEN = "X-Nexus-Transfer-Token"

        fun toHttpsBaseUrl(wssUrl: String): String {
            val uri = URI(wssUrl)
            val port = if (uri.port > 0) uri.port else 5443
            return "https://${uri.host}:$port"
        }

        fun bytesToHexLower(bytes: ByteArray): String =
            bytes.joinToString("") { "%02x".format(it) }
    }

    private data class InternalTransfer(
        val transferId: String,
        val direction: FileTransferDirection,
        val fileName: String,
        val totalBytes: Long,
        val mimeType: String? = null,
        var sourceUri: String? = null,
        val destinationId: String? = null,
        var state: FileTransferState = FileTransferState.Offered,
        var bytesTransferred: Long = 0L,
        var smoothedSpeed: Double = 0.0,
        var speedBytesPerSec: Long = 0L,
        var etaSeconds: Long? = null,
        var expectedSha256Hex: String? = null,
        var savedLocation: String? = null,
        var savedContentUri: String? = null,
        var errorCode: String? = null,
        var errorMessage: String? = null,
        val batchId: String? = null,
        val queuePosition: Int = 1,
        val totalInBatch: Int = 1,
        val batchTotalBytes: Long = totalBytes,
        val cancelled: AtomicBoolean = AtomicBoolean(false),
        var activeCall: Call? = null,
        var remoteCompleteDeferred: CompletableDeferred<FileCompletePayload>? = null
    ) {
        fun toSnapshot() = FileTransferSnapshot(
            transferId = transferId,
            direction = direction,
            fileName = fileName,
            totalBytes = totalBytes,
            bytesTransferred = bytesTransferred,
            speedBytesPerSec = speedBytesPerSec,
            etaSeconds = etaSeconds,
            state = state,
            savedLocation = savedLocation,
            errorCode = errorCode,
            errorMessage = errorMessage,
            batchId = batchId,
            queuePosition = queuePosition,
            totalInBatch = totalInBatch,
            mimeType = mimeType,
            sourceUri = sourceUri,
            savedContentUri = savedContentUri
        )
    }

    private val lock = Any()
    private val transfers = LinkedHashMap<String, InternalTransfer>()
    private val rejectedBatchIds = HashSet<String>()
    private val _transfersFlow = MutableStateFlow<List<FileTransferSnapshot>>(emptyList())
    val transfersFlow: StateFlow<List<FileTransferSnapshot>> = _transfersFlow.asStateFlow()

    private val _batchProgressFlow = MutableStateFlow(BatchProgressSnapshot())
    val batchProgressFlow: StateFlow<BatchProgressSnapshot> = _batchProgressFlow.asStateFlow()

    private val _historyFlow = MutableStateFlow(historyStore?.getEntries().orEmpty())
    val historyFlow: StateFlow<List<TransferHistoryEntry>> = _historyFlow.asStateFlow()

    private fun hasActiveNonQueuedTransferLocked(): Boolean =
        transfers.values.any { it.state != FileTransferState.Queued && !isTerminal(it.state) }

    private fun hasActiveTransferLocked(): Boolean =
        transfers.values.any { !isTerminal(it.state) }

    private fun isTerminal(state: FileTransferState): Boolean =
        state == FileTransferState.Completed ||
            state == FileTransferState.Rejected ||
            state == FileTransferState.Cancelled ||
            state == FileTransferState.Failed ||
            state == FileTransferState.Interrupted

    private fun publishLocked() {
        val list = transfers.values.map { it.toSnapshot() }.reversed()
        _transfersFlow.value = list

        val activeOrQueued = transfers.values.filter { !isTerminal(it.state) }
        val targetBatchId = activeOrQueued.firstOrNull()?.batchId ?: transfers.values.lastOrNull()?.batchId
        val scopeItems = if (targetBatchId != null) {
            transfers.values.filter { it.batchId == targetBatchId }
        } else {
            transfers.values.toList()
        }
        if (scopeItems.isEmpty()) {
            _batchProgressFlow.value = BatchProgressSnapshot()
        } else {
            val totalFiles = scopeItems.size
            val completedFiles = scopeItems.count { it.state == FileTransferState.Completed }
            val activeCount = scopeItems.count { !isTerminal(it.state) }
            val totalBytes = scopeItems.sumOf { it.totalBytes }
            val bytesTransferred = scopeItems.sumOf {
                if (it.state == FileTransferState.Completed) it.totalBytes else it.bytesTransferred
            }
            val currentActive = scopeItems.firstOrNull {
                it.state == FileTransferState.Transferring || it.state == FileTransferState.Verifying
            }
            val speed = currentActive?.speedBytesPerSec ?: 0L
            val eta = if (speed > 0L && totalBytes > bytesTransferred) (totalBytes - bytesTransferred) / speed else null
            val pct = if (totalBytes > 0L) (bytesTransferred.toFloat() / totalBytes.toFloat()).coerceIn(0f, 1f)
            else if (completedFiles == totalFiles && totalFiles > 0) 1f else 0f
            _batchProgressFlow.value = BatchProgressSnapshot(
                totalFiles = totalFiles,
                completedFiles = completedFiles,
                activeOrQueuedFiles = activeCount,
                bytesTransferred = bytesTransferred,
                totalBytes = totalBytes,
                percent = pct,
                smoothedSpeedBytesPerSec = speed,
                etaSeconds = eta,
                currentBatchId = targetBatchId
            )
        }
    }

    private fun recordHistoryLocked(item: InternalTransfer) {
        item.sourceUri?.takeIf(ShareStaging::isStaged)?.let {
            environment.releaseTemporarySource(it)
            item.sourceUri = null
        }
        val store = historyStore ?: return
        val hostId = item.destinationId ?: activeConnectionInfo()?.third ?: "windows"
        store.recordOrUpdate(
            TransferHistoryEntry(
                transferId = item.transferId,
                fileName = item.fileName,
                fileSizeBytes = item.totalBytes,
                direction = item.direction,
                peerDeviceId = hostId,
                peerDeviceName = peerDisplayName(hostId),
                timestampUtc = java.time.Instant.now().toString(),
                finalStatus = item.state,
                savedLocation = item.savedContentUri ?: item.savedLocation,
                sourceUri = item.sourceUri,
                mimeType = item.mimeType,
                errorMessage = item.errorMessage
            )
        )
        _historyFlow.value = store.getEntries()
    }

    fun onAuthenticatedPeerChanged(peer: String?) {
        val stale = synchronized(lock) {
            transfers.values.filter { !isTerminal(it.state) && it.destinationId != null && it.destinationId != peer }
                .map { it.transferId }
        }
        stale.forEach { failTransfer(it, "disconnected", "The selected PC disconnected.", notifyPeer = false) }
    }

    fun clearHistory() {
        historyStore?.clear()
        _historyFlow.value = emptyList()
    }

    fun enqueueOutgoingFiles(uriStrings: List<String>, expectedPeer: String? = null): Int {
        val peer = activeConnectionInfo()?.third
        if (peer == null || (expectedPeer != null && peer != expectedPeer)) {
            onStatusLog("Connect to a Windows PC before sending files.")
            return 0
        }
        val metas = mutableListOf<Pair<String, LocalFileMetadata>>()
        for (uri in uriStrings) {
            val meta = environment.queryFileMetadata(uri)
            if (meta == null) {
                onStatusLog("Skipped unreadable file URI.")
                continue
            }
            metas.add(uri to meta)
        }
        if (metas.isEmpty() || (expectedPeer != null && metas.size != uriStrings.size)) return 0

        val batchId = UUID.randomUUID().toString().replace("-", "").take(12)
        val batchTotalBytes = metas.sumOf { it.second.sizeBytes }
        synchronized(lock) {
            if (expectedPeer != null && (activeConnectionInfo()?.third != expectedPeer ||
                transfers.values.count { !isTerminal(it.state) } + metas.size > 256)) return 0
            metas.forEachIndexed { idx, (uri, meta) ->
                val transferId = UUID.randomUUID().toString().replace("-", "")
                transfers[transferId] = InternalTransfer(
                    transferId = transferId,
                    direction = FileTransferDirection.AndroidToWindows,
                    fileName = meta.fileName,
                    totalBytes = meta.sizeBytes,
                    mimeType = meta.mimeType,
                    sourceUri = uri,
                    destinationId = peer,
                    state = FileTransferState.Queued,
                    batchId = batchId,
                    queuePosition = idx + 1,
                    totalInBatch = metas.size,
                    batchTotalBytes = batchTotalBytes
                )
            }
            publishLocked()
        }
        pumpNextOutgoing()
        return metas.size
    }

    fun removeQueuedTransfer(transferId: String): Boolean {
        val removed = synchronized(lock) {
            val t = transfers[transferId] ?: return false
            if (t.state != FileTransferState.Queued && !isTerminal(t.state)) return false
            t.sourceUri?.takeIf(ShareStaging::isStaged)?.let(environment::releaseTemporarySource)
            transfers.remove(transferId)
            publishLocked()
            true
        }
        return removed
    }

    fun retryTransfer(transferId: String): Boolean {
        val uri = synchronized(lock) {
            val t = transfers[transferId]
            if (t != null && t.direction == FileTransferDirection.AndroidToWindows &&
                (t.state == FileTransferState.Failed || t.state == FileTransferState.Cancelled ||
                    t.state == FileTransferState.Rejected || t.state == FileTransferState.Interrupted)
            ) {
                t.sourceUri
            } else {
                historyStore?.getEntries()?.firstOrNull {
                    it.transferId == transferId && it.direction == FileTransferDirection.AndroidToWindows
                }?.sourceUri
            }
        } ?: return false
        return enqueueOutgoingFiles(listOf(uri)) > 0
    }

    fun acceptBatch(batchId: String) {
        val ids = synchronized(lock) {
            transfers.values
                .filter {
                    it.batchId == batchId &&
                        it.direction == FileTransferDirection.WindowsToAndroid &&
                        it.state == FileTransferState.Offered
                }
                .map { it.transferId }
        }
        ids.forEach { acceptIncoming(it) }
    }

    fun rejectBatch(batchId: String) {
        val ids = synchronized(lock) {
            rejectedBatchIds.add(batchId)
            transfers.values
                .filter {
                    it.batchId == batchId &&
                        it.direction == FileTransferDirection.WindowsToAndroid &&
                        it.state == FileTransferState.Offered
                }
                .map { it.transferId }
        }
        ids.forEach { rejectIncoming(it, "batch_rejected_by_user") }
    }

    private fun pumpNextOutgoing() {
        val next = synchronized(lock) {
            if (hasActiveNonQueuedTransferLocked()) return
            val candidate = transfers.values.firstOrNull {
                it.direction == FileTransferDirection.AndroidToWindows && it.state == FileTransferState.Queued
            } ?: return
            candidate.state = FileTransferState.Offered
            publishLocked()
            candidate
        }

        val offer = FileOfferPayload(
            transferId = next.transferId,
            fileName = next.fileName,
            fileSizeBytes = next.totalBytes,
            mimeType = next.mimeType,
            sha256Hex = null,
            batchId = next.batchId,
            batchIndex = next.queuePosition,
            batchTotalFiles = next.totalInBatch,
            batchTotalBytes = next.batchTotalBytes
        )
        val payload = ProtocolJson.json.encodeToJsonElement(offer)
        val sent = next.destinationId == activeConnectionInfo()?.third &&
            (sendOfferToPeer?.invoke(next.destinationId!!, payload) ?: sendControlJson(MessageTypes.FILE_OFFER, payload))
        if (!sent) {
            failTransfer(next.transferId, "transport_unavailable", "Failed to send file offer.", notifyPeer = false)
            pumpNextOutgoing()
        } else {
            onStatusLog("Offered '${next.fileName}' (${next.totalBytes} bytes) to Windows.")
        }
    }

    fun offerFile(uriString: String): Boolean = enqueueOutgoingFiles(listOf(uriString)) > 0

    fun acceptIncoming(transferId: String): Boolean {
        val item = synchronized(lock) {
            val t = transfers[transferId] ?: return false
            if (t.direction != FileTransferDirection.WindowsToAndroid || t.state != FileTransferState.Offered) {
                return false
            }
            val avail = environment.availableDownloadBytes()
            if (avail != null && t.totalBytes > 0 && avail < t.totalBytes) {
                t.state = FileTransferState.Failed
                t.errorCode = "insufficient_storage"
                t.errorMessage = "Insufficient storage space on device."
                publishLocked()
                sendControlJson(
                    MessageTypes.FILE_FAILED,
                    ProtocolJson.json.encodeToJsonElement(
                        FileFailedPayload(transferId, "insufficient_storage", t.errorMessage!!)
                    )
                )
                return false
            }
            t.state = FileTransferState.Accepted
            t.remoteCompleteDeferred = CompletableDeferred()
            publishLocked()
            t
        }

        val ok = sendControlJson(
            MessageTypes.FILE_ACCEPT,
            ProtocolJson.json.encodeToJsonElement(FileAcceptPayload(transferId))
        )
        if (!ok) {
            failTransfer(item.transferId, "transport_unavailable", "Failed to accept file transfer.", notifyPeer = false)
            return false
        }
        return true
    }

    fun rejectIncoming(transferId: String, reason: String? = null): Boolean {
        synchronized(lock) {
            val t = transfers[transferId] ?: return false
            if (t.state != FileTransferState.Offered) return false
            t.state = FileTransferState.Rejected
            t.errorMessage = reason ?: "Rejected by user."
            publishLocked()
        }
        sendControlJson(
            MessageTypes.FILE_REJECT,
            ProtocolJson.json.encodeToJsonElement(FileRejectPayload(transferId, reason ?: "rejected_by_user"))
        )
        return true
    }

    fun cancelTransfer(transferId: String, reason: String? = null) {
        val callToCancel: Call?
        val wasActiveOfferedOrRunning: Boolean
        val shouldNotify = synchronized(lock) {
            val t = transfers[transferId] ?: return
            if (isTerminal(t.state)) return
            wasActiveOfferedOrRunning = t.state != FileTransferState.Queued
            t.cancelled.set(true)
            t.state = FileTransferState.Cancelled
            t.errorCode = "cancelled"
            t.errorMessage = reason ?: "Cancelled."
            callToCancel = t.activeCall
            t.remoteCompleteDeferred?.cancel()
            recordHistoryLocked(t)
            publishLocked()
            wasActiveOfferedOrRunning
        }
        callToCancel?.cancel()
        if (shouldNotify) {
            sendControlJson(
                MessageTypes.FILE_CANCEL,
                ProtocolJson.json.encodeToJsonElement(FileCancelPayload(transferId, reason ?: "cancelled"))
            )
        }
        pumpNextOutgoing()
    }

    fun cancelAllTransfers() = cancelAllActive("cancelled_by_user")

    fun cancelAllActive(reason: String = "disconnected") {
        val ids = synchronized(lock) {
            transfers.values.filter { !isTerminal(it.state) }.map { it.transferId }
        }
        ids.forEach { cancelTransfer(it, reason) }
    }

    fun handleControlMessage(type: String, payload: JsonElement?) {
        when (type) {
            MessageTypes.FILE_OFFER -> handleRemoteOffer(payload)
            MessageTypes.FILE_ACCEPT -> handleRemoteAccept(payload)
            MessageTypes.FILE_REJECT -> handleRemoteReject(payload)
            MessageTypes.FILE_PROGRESS -> handleRemoteProgress(payload)
            MessageTypes.FILE_CANCEL -> handleRemoteCancel(payload)
            MessageTypes.FILE_COMPLETE -> handleRemoteComplete(payload)
            MessageTypes.FILE_FAILED -> handleRemoteFailed(payload)
        }
    }

    private fun handleRemoteOffer(payload: JsonElement?) {
        val offer = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileOfferPayload>(it) }.getOrNull() }
            ?: return
        val check = ProtocolValidator.validateFileOffer(offer)
        if (!check.IsValidOrCompat()) {
            sendControlJson(
                MessageTypes.FILE_FAILED,
                ProtocolJson.json.encodeToJsonElement(
                    FileFailedPayload(offer.transferId, "invalid_request", check.errorMessage ?: "Invalid file offer.")
                )
            )
            return
        }

        val sanitized = FileNameSanitizer.sanitize(offer.fileName)
        val item = InternalTransfer(
            transferId = offer.transferId,
            direction = FileTransferDirection.WindowsToAndroid,
            fileName = sanitized,
            totalBytes = offer.fileSizeBytes,
            mimeType = offer.mimeType,
            expectedSha256Hex = offer.sha256Hex?.lowercase(),
            state = FileTransferState.Offered,
            batchId = offer.batchId,
            queuePosition = offer.batchIndex ?: 1,
            totalInBatch = offer.batchTotalFiles ?: 1,
            batchTotalBytes = offer.batchTotalBytes ?: offer.fileSizeBytes
        )

        var shouldRejectBatch = false
        val snap = synchronized(lock) {
            if (transfers.containsKey(offer.transferId)) {
                sendControlJson(
                    MessageTypes.FILE_FAILED,
                    ProtocolJson.json.encodeToJsonElement(
                        FileFailedPayload(offer.transferId, "duplicate_transfer", "Duplicate transferId.")
                    )
                )
                return
            }
            if (hasActiveNonQueuedTransferLocked()) {
                sendControlJson(
                    MessageTypes.FILE_REJECT,
                    ProtocolJson.json.encodeToJsonElement(FileRejectPayload(offer.transferId, "transfer_busy"))
                )
                return
            }
            if (offer.batchId != null && offer.batchId in rejectedBatchIds) {
                shouldRejectBatch = true
            }
            transfers[offer.transferId] = item
            publishLocked()
            item.toSnapshot()
        }
        if (shouldRejectBatch) {
            rejectIncoming(offer.transferId, "batch_rejected_by_user")
            return
        }
        onStatusLog("Incoming file offer: '$sanitized' (${offer.fileSizeBytes} bytes).")
        onIncomingOffer(snap)
        if (autoAcceptTrustedFiles()) {
            acceptIncoming(offer.transferId)
        }
    }

    private fun handleRemoteAccept(payload: JsonElement?) {
        val accept = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileAcceptPayload>(it) }.getOrNull() }
            ?: return
        val token = accept.transferToken ?: return
        val item = synchronized(lock) {
            val t = transfers[accept.transferId] ?: return
            if (isTerminal(t.state)) return
            t.state = FileTransferState.Accepted
            publishLocked()
            t
        }

        when (item.direction) {
            FileTransferDirection.AndroidToWindows -> scope.launch { executeUpload(item, token) }
            FileTransferDirection.WindowsToAndroid -> scope.launch { executeDownload(item, token) }
        }
    }

    private fun handleRemoteReject(payload: JsonElement?) {
        val reject = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileRejectPayload>(it) }.getOrNull() }
            ?: return
        synchronized(lock) {
            val t = transfers[reject.transferId] ?: return
            if (isTerminal(t.state)) return
            t.state = FileTransferState.Rejected
            t.errorMessage = reject.reason ?: "Rejected by Windows."
            recordHistoryLocked(t)
            publishLocked()
        }
        pumpNextOutgoing()
    }

    private fun handleRemoteProgress(payload: JsonElement?) {
        val progress = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileProgressPayload>(it) }.getOrNull() }
            ?: return
        synchronized(lock) {
            val t = transfers[progress.transferId] ?: return
            if (isTerminal(t.state) || t.direction == FileTransferDirection.WindowsToAndroid) return
            t.bytesTransferred = progress.bytesTransferred.coerceIn(0L, maxOf(0L, t.totalBytes))
            val inst = maxOf(0L, progress.speedBytesPerSec).toDouble()
            if (inst > 0.0) {
                t.smoothedSpeed = if (t.smoothedSpeed <= 0.0) inst else (0.3 * inst + 0.7 * t.smoothedSpeed)
            }
            t.speedBytesPerSec = t.smoothedSpeed.toLong()
            t.etaSeconds = progress.etaSeconds
            publishLocked()
        }
    }

    private fun handleRemoteCancel(payload: JsonElement?) {
        val cancel = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileCancelPayload>(it) }.getOrNull() }
            ?: return
        val callToCancel: Call?
        synchronized(lock) {
            val t = transfers[cancel.transferId] ?: return
            if (isTerminal(t.state)) return
            t.cancelled.set(true)
            t.state = FileTransferState.Cancelled
            t.errorCode = "cancelled"
            t.errorMessage = cancel.reason ?: "Cancelled by peer."
            callToCancel = t.activeCall
            t.remoteCompleteDeferred?.cancel()
            recordHistoryLocked(t)
            publishLocked()
        }
        callToCancel?.cancel()
        pumpNextOutgoing()
    }

    private fun handleRemoteComplete(payload: JsonElement?) {
        val complete = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileCompletePayload>(it) }.getOrNull() }
            ?: return
        if (!ProtocolValidator.validateFileComplete(complete).isValid) return

        var completedSnap: FileTransferSnapshot? = null
        synchronized(lock) {
            val t = transfers[complete.transferId] ?: return
            if (t.direction == FileTransferDirection.WindowsToAndroid) {
                t.expectedSha256Hex = complete.sha256Hex.lowercase()
                t.remoteCompleteDeferred?.complete(complete)
                return
            }
            if (t.direction == FileTransferDirection.AndroidToWindows && complete.verified && !isTerminal(t.state)) {
                t.state = FileTransferState.Completed
                t.bytesTransferred = t.totalBytes
                t.etaSeconds = 0L
                recordHistoryLocked(t)
                publishLocked()
                completedSnap = t.toSnapshot()
            }
        }
        if (completedSnap != null) {
            onStatusLog("Sent '${completedSnap!!.fileName}' successfully.")
            onTransferCompleted(completedSnap!!)
            pumpNextOutgoing()
        }
    }

    private fun handleRemoteFailed(payload: JsonElement?) {
        val failed = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileFailedPayload>(it) }.getOrNull() }
            ?: return
        val callToCancel: Call?
        synchronized(lock) {
            val t = transfers[failed.transferId] ?: return
            if (isTerminal(t.state)) return
            t.cancelled.set(true)
            t.state = FileTransferState.Failed
            t.errorCode = failed.code
            t.errorMessage = failed.message
            callToCancel = t.activeCall
            t.remoteCompleteDeferred?.completeExceptionally(IllegalStateException(failed.message))
            recordHistoryLocked(t)
            publishLocked()
        }
        callToCancel?.cancel()
        pumpNextOutgoing()
    }

    private fun executeUpload(item: InternalTransfer, token: String) {
        val conn = activeConnectionInfo()
        val uriStr = item.sourceUri
        if (conn == null || uriStr == null || conn.third != item.destinationId) {
            failTransfer(item.transferId, "transport_unavailable", "Connection unavailable for upload.", notifyPeer = true)
            return
        }
        val (wssUrl, tlsPin, _) = conn
        val uploadUrl = "${toHttpsBaseUrl(wssUrl)}/api/files/upload/${item.transferId}"
        val client = environment.createPinnedHttpClient(tlsPin)
        val digest = MessageDigest.getInstance("SHA-256")
        val startNs = System.nanoTime()
        var uploadedBytes = 0L

        synchronized(lock) {
            if (item.cancelled.get() || isTerminal(item.state)) return
            item.state = FileTransferState.Transferring
            publishLocked()
        }

        val checksumSent = AtomicBoolean(false)

        val streamingBody = object : RequestBody() {
            override fun contentType() = (item.mimeType ?: "application/octet-stream").toMediaType()
            override fun contentLength(): Long = item.totalBytes

            override fun writeTo(sink: BufferedSink) {
                val input = environment.openInputStream(uriStr)
                    ?: throw IllegalStateException("Cannot open selected file.")
                input.use { stream ->
                    val buf = ByteArray(bufferSizeBytes)
                    var lastProgressMs = 0L
                    while (true) {
                        if (item.cancelled.get()) {
                            throw InterruptedException("Upload cancelled.")
                        }
                        val read = stream.read(buf)
                        if (read <= 0) break
                        digest.update(buf, 0, read)
                        sink.write(buf, 0, read)
                        uploadedBytes += read

                        val elapsedMs = (System.nanoTime() - startNs) / 1_000_000L
                        if (elapsedMs - lastProgressMs >= progressIntervalMs || uploadedBytes == item.totalBytes) {
                            lastProgressMs = elapsedMs
                            updateProgress(item, uploadedBytes, elapsedMs, notifyPeer = false)
                        }
                    }
                    sink.flush()
                }
                if (checksumSent.compareAndSet(false, true)) {
                    val sha256Hex = bytesToHexLower(digest.digest())
                    synchronized(lock) {
                        if (!item.cancelled.get() && !isTerminal(item.state)) {
                            item.state = FileTransferState.Verifying
                            item.bytesTransferred = uploadedBytes
                            publishLocked()
                        }
                    }
                    sendControlJson(
                        MessageTypes.FILE_COMPLETE,
                        ProtocolJson.json.encodeToJsonElement(
                            FileCompletePayload(item.transferId, uploadedBytes, sha256Hex, verified = false)
                        )
                    )
                }
            }
        }

        val req = Request.Builder()
            .url(uploadUrl)
            .header(HEADER_DEVICE_ID, localDeviceId())
            .header(HEADER_TRANSFER_TOKEN, token)
            .put(streamingBody)
            .build()

        val call = client.newCall(req)
        synchronized(lock) { item.activeCall = call }

        try {
            call.execute().use { resp ->
                if (!resp.isSuccessful) {
                    if (!item.cancelled.get()) {
                        failTransfer(item.transferId, "http_${resp.code}", "Upload rejected (HTTP ${resp.code}).", notifyPeer = false)
                    }
                    return
                }
            }
        } catch (ex: Exception) {
            if (!item.cancelled.get()) {
                failTransfer(item.transferId, "io_error", "Upload failed: ${ex.message ?: "stream error"}", notifyPeer = true)
            }
        }
    }

    private suspend fun executeDownload(item: InternalTransfer, token: String) {
        val conn = activeConnectionInfo()
        if (conn == null) {
            failTransfer(item.transferId, "transport_unavailable", "Connection unavailable for download.", notifyPeer = true)
            return
        }
        val (wssUrl, tlsPin, _) = conn
        val downloadUrl = "${toHttpsBaseUrl(wssUrl)}/api/files/download/${item.transferId}"
        val client = environment.createPinnedHttpClient(tlsPin)

        val pendingTarget = environment.createPendingDestination(item.fileName, item.mimeType)
        if (pendingTarget == null) {
            failTransfer(item.transferId, "io_error", "Unable to create destination file.", notifyPeer = true)
            return
        }

        val req = Request.Builder()
            .url(downloadUrl)
            .header(HEADER_DEVICE_ID, localDeviceId())
            .header(HEADER_TRANSFER_TOKEN, token)
            .get()
            .build()

        val call = client.newCall(req)
        synchronized(lock) {
            if (item.cancelled.get() || isTerminal(item.state)) {
                environment.deletePendingDestination(pendingTarget)
                return
            }
            item.activeCall = call
            item.state = FileTransferState.Transferring
            publishLocked()
        }

        val digest = MessageDigest.getInstance("SHA-256")
        val startNs = System.nanoTime()
        var received = 0L

        try {
            call.execute().use { resp ->
                if (!resp.isSuccessful || resp.body == null) {
                    environment.deletePendingDestination(pendingTarget)
                    if (!item.cancelled.get()) {
                        failTransfer(item.transferId, "http_${resp.code}", "Download failed (HTTP ${resp.code}).", notifyPeer = true)
                    }
                    return
                }

                pendingTarget.openOutputStream().use { out ->
                    resp.body!!.byteStream().use { input ->
                        val buf = ByteArray(bufferSizeBytes)
                        var lastProgressMs = 0L
                        while (true) {
                            if (item.cancelled.get()) {
                                throw InterruptedException("Download cancelled.")
                            }
                            val read = input.read(buf)
                            if (read <= 0) break
                            received += read
                            if (received > item.totalBytes) {
                                throw IllegalStateException("Received bytes exceed declared file size.")
                            }
                            digest.update(buf, 0, read)
                            out.write(buf, 0, read)

                            val elapsedMs = (System.nanoTime() - startNs) / 1_000_000L
                            if (elapsedMs - lastProgressMs >= progressIntervalMs || received == item.totalBytes) {
                                lastProgressMs = elapsedMs
                                updateProgress(item, received, elapsedMs, notifyPeer = true)
                            }
                        }
                        out.flush()
                    }
                }
            }

            if (received != item.totalBytes) {
                environment.deletePendingDestination(pendingTarget)
                failTransfer(item.transferId, "size_mismatch", "Incomplete download ($received/${item.totalBytes} bytes).", notifyPeer = true)
                return
            }

            val actualSha256 = bytesToHexLower(digest.digest())
            synchronized(lock) {
                if (item.cancelled.get() || isTerminal(item.state)) {
                    environment.deletePendingDestination(pendingTarget)
                    return
                }
                item.state = FileTransferState.Verifying
                item.bytesTransferred = received
                publishLocked()
            }

            var expectedSha = item.expectedSha256Hex
            if (expectedSha == null) {
                val deferred = item.remoteCompleteDeferred
                val remote = if (deferred != null) withTimeoutOrNull(15_000L) { deferred.await() } else null
                expectedSha = remote?.sha256Hex?.lowercase()
            }

            if (expectedSha == null || !expectedSha.equals(actualSha256, ignoreCase = true)) {
                environment.deletePendingDestination(pendingTarget)
                failTransfer(item.transferId, "sha256_mismatch", "SHA-256 verification failed; partial file deleted.", notifyPeer = true)
                return
            }

            environment.finalizeDestination(pendingTarget)
            val completedSnap = synchronized(lock) {
                item.state = FileTransferState.Completed
                item.savedLocation = pendingTarget.displayLocation
                item.savedContentUri = pendingTarget.contentUriString
                item.etaSeconds = 0L
                recordHistoryLocked(item)
                publishLocked()
                item.toSnapshot()
            }

            sendControlJson(
                MessageTypes.FILE_COMPLETE,
                ProtocolJson.json.encodeToJsonElement(
                    FileCompletePayload(item.transferId, received, actualSha256, verified = true)
                )
            )
            onStatusLog("Saved '${item.fileName}' to ${pendingTarget.displayLocation}.")
            onTransferCompleted(completedSnap)
        } catch (ex: Exception) {
            environment.deletePendingDestination(pendingTarget)
            if (!item.cancelled.get()) {
                failTransfer(item.transferId, "io_error", "Download failed: ${ex.message ?: "stream error"}", notifyPeer = true)
            }
        }
    }

    private fun updateProgress(item: InternalTransfer, transferred: Long, elapsedMs: Long, notifyPeer: Boolean) {
        val secs = maxOf(0.001, elapsedMs / 1000.0)
        val instSpeed = (transferred / secs).toDouble()

        val smoothed: Long
        val eta: Long
        synchronized(lock) {
            if (isTerminal(item.state)) return
            item.smoothedSpeed = if (item.smoothedSpeed <= 0.0) instSpeed else (0.3 * instSpeed + 0.7 * item.smoothedSpeed)
            smoothed = item.smoothedSpeed.toLong()
            eta = if (smoothed > 0L && item.totalBytes > transferred) {
                (item.totalBytes - transferred) / smoothed
            } else 0L
            item.bytesTransferred = transferred
            item.speedBytesPerSec = smoothed
            item.etaSeconds = eta
            publishLocked()
        }

        if (notifyPeer) {
            sendControlJson(
                MessageTypes.FILE_PROGRESS,
                ProtocolJson.json.encodeToJsonElement(
                    FileProgressPayload(item.transferId, transferred, item.totalBytes, smoothed, eta)
                )
            )
        }
    }

    private fun failTransfer(transferId: String, code: String, message: String, notifyPeer: Boolean) {
        synchronized(lock) {
            val t = transfers[transferId] ?: return
            if (isTerminal(t.state)) return
            t.cancelled.set(true)
            t.state = FileTransferState.Failed
            t.errorCode = code
            t.errorMessage = message
            t.remoteCompleteDeferred?.completeExceptionally(IllegalStateException(message))
            recordHistoryLocked(t)
            publishLocked()
        }
        if (notifyPeer) {
            sendControlJson(
                MessageTypes.FILE_FAILED,
                ProtocolJson.json.encodeToJsonElement(FileFailedPayload(transferId, code, message))
            )
        }
        pumpNextOutgoing()
    }
}

private fun com.nexus.android.protocol.ValidationResult.IsValidOrCompat(): Boolean = isValid
