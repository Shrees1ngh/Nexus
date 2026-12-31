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
import com.nexus.android.protocol.FileCollisionPolicy
import com.nexus.android.protocol.FileCompletePayload
import com.nexus.android.protocol.FileFailedPayload
import com.nexus.android.protocol.FileNameSanitizer
import com.nexus.android.protocol.FileOfferPayload
import com.nexus.android.protocol.FilePausePayload
import com.nexus.android.protocol.FileProgressPayload
import com.nexus.android.protocol.FileRejectPayload
import com.nexus.android.protocol.FileResumePayload
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolValidator
import com.nexus.android.security.PinnedTlsFactory
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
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
    val mimeType: String?,
    val lastModifiedMs: Long? = null
)

interface PendingReceiveTarget {
    val displayLocation: String
    val contentUriString: String?
        get() = null
    fun openOutputStream(): OutputStream
    fun openAppendOutputStream(): OutputStream = openOutputStream()
    fun openReadInputStream(): InputStream? = null
    fun currentLength(): Long = 0L
}

interface FileTransferEnvironment {
    fun releaseTemporarySource(source: String) {}
    fun queryFileMetadata(uriString: String): LocalFileMetadata?
    fun openInputStream(uriString: String): InputStream?
    fun createPendingDestination(sanitizedFileName: String, mimeType: String?): PendingReceiveTarget?
    fun createPendingDestination(
        sanitizedFileName: String,
        mimeType: String?,
        relativePath: String?,
        collisionPolicy: FileCollisionPolicy
    ): PendingReceiveTarget? = createPendingDestination(sanitizedFileName, mimeType)
    fun createClipboardImageDestination(
        transferId: String,
        sanitizedFileName: String,
        mimeType: String?
    ): PendingReceiveTarget? = null
    fun ensureDirectory(relativePath: String): Boolean = FileNameSanitizer.sanitizeRelativePath(relativePath) != null
    fun finalizeDestination(target: PendingReceiveTarget)
    fun deletePendingDestination(target: PendingReceiveTarget)
    fun availableDownloadBytes(): Long?
    fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient
}

class AndroidFileTransferEnvironment(
    context: Context,
    private val clipboardMediaCache: com.nexus.android.clipboard.ClipboardMediaCache? = null
) : FileTransferEnvironment {
    private val appContext = context.applicationContext
    @Volatile
    private var cachedHttpClient: Pair<String, OkHttpClient>? = null

    private class MediaStoreTarget(
        val uri: Uri,
        override val displayLocation: String,
        private val context: Context
    ) : PendingReceiveTarget {
        override val contentUriString: String = uri.toString()
        override fun openOutputStream(): OutputStream =
            context.contentResolver.openOutputStream(uri, "w")
                ?: throw IllegalStateException("Unable to open MediaStore output stream.")
        override fun openAppendOutputStream(): OutputStream =
            context.contentResolver.openOutputStream(uri, "wa")
                ?: openOutputStream()
        override fun openReadInputStream(): InputStream? =
            runCatching { context.contentResolver.openInputStream(uri) }.getOrNull()
        override fun currentLength(): Long = runCatching {
            context.contentResolver.openAssetFileDescriptor(uri, "r")?.use { it.length } ?: 0L
        }.getOrDefault(0L)
    }

    private class LegacyFileTarget(
        val file: File,
        override val displayLocation: String
    ) : PendingReceiveTarget {
        override fun openOutputStream(): OutputStream = FileOutputStream(file, false)
        override fun openAppendOutputStream(): OutputStream = FileOutputStream(file, true)
        override fun openReadInputStream(): InputStream? = runCatching { file.inputStream() }.getOrNull()
        override fun currentLength(): Long = if (file.exists()) file.length() else 0L
    }

    override fun releaseTemporarySource(source: String) = ShareStaging.release(appContext, source)

    override fun queryFileMetadata(uriString: String): LocalFileMetadata? {
        if (ShareStaging.isStaged(uriString)) {
            val file = ShareStaging.resolve(appContext, uriString) ?: return null
            return LocalFileMetadata(file.name, file.length(), java.net.URLConnection.guessContentTypeFromName(file.name))
        }
        val uri = runCatching { Uri.parse(uriString) }.getOrNull() ?: return null
        if (uri.scheme == "file") {
            val file = uri.path?.let(::File) ?: return null
            if (!file.isFile || !file.canRead()) return null
            return LocalFileMetadata(
                FileNameSanitizer.SanitizeFallback(file.name),
                file.length(),
                java.net.URLConnection.guessContentTypeFromName(file.name),
                file.lastModified().takeIf { it > 0L }
            )
        }
        runCatching {
            appContext.contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        val mime = runCatching { appContext.contentResolver.getType(uri) }.getOrNull()
        var name: String? = null
        var size: Long = -1L
        var lastModifiedMs: Long? = null
        runCatching {
            appContext.contentResolver.query(
                uri,
                arrayOf(
                    OpenableColumns.DISPLAY_NAME,
                    OpenableColumns.SIZE,
                    android.provider.DocumentsContract.Document.COLUMN_LAST_MODIFIED
                ),
                null,
                null,
                null
            )?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val nameIdx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    val sizeIdx = cursor.getColumnIndex(OpenableColumns.SIZE)
                    val modIdx = cursor.getColumnIndex(android.provider.DocumentsContract.Document.COLUMN_LAST_MODIFIED)
                    if (nameIdx >= 0) name = cursor.getString(nameIdx)
                    if (sizeIdx >= 0 && !cursor.isNull(sizeIdx)) size = cursor.getLong(sizeIdx)
                    if (modIdx >= 0 && !cursor.isNull(modIdx)) lastModifiedMs = cursor.getLong(modIdx).takeIf { it > 0L }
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
        return LocalFileMetadata(finalName, size, mime, lastModifiedMs)
    }

    override fun openInputStream(uriString: String): InputStream? {
        if (ShareStaging.isStaged(uriString)) return ShareStaging.resolve(appContext, uriString)?.inputStream()
        val uri = runCatching { Uri.parse(uriString) }.getOrNull() ?: return null
        if (uri.scheme == "file") {
            val file = uri.path?.let(::File) ?: return null
            return runCatching { file.takeIf { it.isFile && it.canRead() }?.inputStream() }.getOrNull()
        }
        return runCatching { appContext.contentResolver.openInputStream(uri) }.getOrNull()
    }

    override fun createPendingDestination(sanitizedFileName: String, mimeType: String?): PendingReceiveTarget? =
        createPendingDestination(sanitizedFileName, mimeType, null, FileCollisionPolicy.Rename)

    override fun createPendingDestination(
        sanitizedFileName: String,
        mimeType: String?,
        relativePath: String?,
        collisionPolicy: FileCollisionPolicy
    ): PendingReceiveTarget? {
        val safeRel = relativePath?.let { FileNameSanitizer.sanitizeRelativePath(it) }
        val parentRel = safeRel?.substringBeforeLast('/', missingDelimiterValue = "")?.takeIf { it.isNotEmpty() }
        val safeName = FileNameSanitizer.sanitize(safeRel?.substringAfterLast('/') ?: sanitizedFileName)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val relDir = if (parentRel != null) "${Environment.DIRECTORY_DOWNLOADS}/Nexus/$parentRel"
            else "${Environment.DIRECTORY_DOWNLOADS}/Nexus"
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                put(MediaStore.Downloads.MIME_TYPE, mimeType ?: "application/octet-stream")
                put(MediaStore.Downloads.RELATIVE_PATH, relDir)
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = appContext.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: return null
            val displayLoc = if (parentRel != null) "Downloads/Nexus/$parentRel/$safeName" else "Downloads/Nexus/$safeName"
            return MediaStoreTarget(uri, displayLoc, appContext)
        }

        @Suppress("DEPRECATION")
        val rootDir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Nexus")
        val dir = if (parentRel != null) File(rootDir, parentRel) else rootDir
        if (!dir.exists() && !dir.mkdirs()) return null
        var candidate = File(dir, safeName)
        if (candidate.exists() && collisionPolicy == FileCollisionPolicy.Rename) {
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

    override fun createClipboardImageDestination(
        transferId: String,
        sanitizedFileName: String,
        mimeType: String?
    ): PendingReceiveTarget? {
        val cache = clipboardMediaCache ?: return null
        val file = cache.createIncomingFile(transferId, sanitizedFileName, mimeType)
        return LegacyFileTarget(file, file.absolutePath)
    }

    override fun deletePendingDestination(target: PendingReceiveTarget) {
        when (target) {
            is MediaStoreTarget -> runCatching { appContext.contentResolver.delete(target.uri, null, null) }
            is LegacyFileTarget -> {
                clipboardMediaCache?.releaseInProgress(target.file)
                runCatching { if (target.file.exists()) target.file.delete() }
            }
        }
    }

    override fun availableDownloadBytes(): Long? = runCatching {
        @Suppress("DEPRECATION")
        val dir = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS)
        val targetPath = if (dir.exists()) dir.absolutePath else appContext.filesDir.absolutePath
        StatFs(targetPath).availableBytes
    }.getOrNull()

    override fun createPinnedHttpClient(tlsPinSha256: String): OkHttpClient {
        val existing = cachedHttpClient
        if (existing != null && existing.first == tlsPinSha256) {
            return existing.second
        }
        val created = PinnedTlsFactory.createPinnedOkHttpClient(tlsPinSha256).newBuilder()
            .callTimeout(0, TimeUnit.MILLISECONDS)
            .readTimeout(60, TimeUnit.SECONDS)
            .writeTimeout(60, TimeUnit.SECONDS)
            .build()
        cachedHttpClient = tlsPinSha256 to created
        return created
    }
}

private fun FileNameSanitizer.SanitizeFallback(raw: String?): String = sanitize(raw)

data class OutgoingEntry(
    val uriString: String?,
    val relativePath: String? = null,
    val isDirectory: Boolean = false
)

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
    val savedContentUri: String? = null,
    val relativePath: String? = null,
    val isDirectory: Boolean = false,
    val isManuallyPaused: Boolean = false,
    val recoveryAttempt: Int = 0,
    val clipboardAction: String? = null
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
    private val bufferSizeBytes: Int = 128 * 1024,
    private val progressIntervalMs: Long = 250L,
    private val onStatusLog: (String) -> Unit = {},
    private val onTransferCompleted: (FileTransferSnapshot) -> Unit = {},
    private val onIncomingOffer: (FileTransferSnapshot) -> Unit = {},
    private val autoAcceptTrustedFiles: () -> Boolean = { false },
    private val historyStore: TransferHistoryStorage? = null,
    private val peerDisplayName: (String) -> String = { it },
    private val sendOfferToPeer: ((String, JsonElement) -> Boolean)? = null,
    private val scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO),
    private val checkpointStore: TransferCheckpointStore? = null,
    private val isClipboardAutoReceiveEnabled: (String) -> Boolean = { false },
    private val onClipboardImageReceived: (FileTransferSnapshot) -> Unit = {}
) {
    companion object {
        const val HEADER_DEVICE_ID = "X-Nexus-Device-Id"
        const val HEADER_TRANSFER_TOKEN = "X-Nexus-Transfer-Token"
        const val HEADER_OFFSET = "X-Nexus-Offset"
        const val MAX_RECOVERY_ATTEMPTS = 5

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
        var expectedPartialSha256Hex: String? = null,
        var savedLocation: String? = null,
        var savedContentUri: String? = null,
        var errorCode: String? = null,
        var errorMessage: String? = null,
        val batchId: String? = null,
        val queuePosition: Int = 1,
        val totalInBatch: Int = 1,
        val batchTotalBytes: Long = totalBytes,
        val relativePath: String? = null,
        val isDirectory: Boolean = false,
        var sourceFingerprint: String? = null,
        val collisionPolicy: FileCollisionPolicy = FileCollisionPolicy.Rename,
        var resumeOffsetBytes: Long = 0L,
        var isManuallyPaused: Boolean = false,
        var wasAccepted: Boolean = false,
        var recoveryAttempt: Int = 0,
        val cancelled: AtomicBoolean = AtomicBoolean(false),
        val paused: AtomicBoolean = AtomicBoolean(false),
        var activeCall: Call? = null,
        var pendingTarget: PendingReceiveTarget? = null,
        var remoteCompleteDeferred: CompletableDeferred<FileCompletePayload>? = null,
        val clipboardAction: String? = null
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
            savedContentUri = savedContentUri,
            relativePath = relativePath,
            isDirectory = isDirectory,
            isManuallyPaused = isManuallyPaused,
            recoveryAttempt = recoveryAttempt,
            clipboardAction = clipboardAction
        )
    }

    private val lock = Any()
    private val transfers = LinkedHashMap<String, InternalTransfer>()
    private val rejectedBatchIds = HashSet<String>()
    private val preapprovedBatchIds = LinkedHashMap<String, Long>()
    private var recoveryJob: Job? = null
    private val _transfersFlow = MutableStateFlow<List<FileTransferSnapshot>>(emptyList())
    val transfersFlow: StateFlow<List<FileTransferSnapshot>> = _transfersFlow.asStateFlow()

    private val _batchProgressFlow = MutableStateFlow(BatchProgressSnapshot())
    val batchProgressFlow: StateFlow<BatchProgressSnapshot> = _batchProgressFlow.asStateFlow()

    private val _historyFlow = MutableStateFlow(historyStore?.getEntries().orEmpty())
    val historyFlow: StateFlow<List<TransferHistoryEntry>> = _historyFlow.asStateFlow()

    init {
        restoreCheckpoints()
    }

    private fun restoreCheckpoints() {
        val store = checkpointStore ?: return
        synchronized(lock) {
            for (cp in store.getAll()) {
                if (cp.direction != FileTransferDirection.AndroidToWindows) continue
                transfers[cp.transferId] = InternalTransfer(
                    transferId = cp.transferId,
                    direction = cp.direction,
                    fileName = cp.fileName,
                    totalBytes = cp.totalBytes,
                    sourceUri = cp.sourceUri,
                    destinationId = cp.peerDeviceId,
                    state = if (cp.isManuallyPaused) FileTransferState.Paused else FileTransferState.Disconnected,
                    bytesTransferred = cp.confirmedOffsetBytes,
                    batchId = cp.batchId,
                    queuePosition = cp.batchIndex ?: 1,
                    totalInBatch = cp.batchTotalFiles ?: 1,
                    batchTotalBytes = cp.batchTotalBytes ?: cp.totalBytes,
                    relativePath = cp.relativePath,
                    isDirectory = cp.isDirectory,
                    sourceFingerprint = cp.sourceFingerprint,
                    collisionPolicy = cp.collisionPolicy,
                    resumeOffsetBytes = cp.confirmedOffsetBytes,
                    isManuallyPaused = cp.isManuallyPaused,
                    recoveryAttempt = cp.retryCount,
                    errorMessage = if (cp.isManuallyPaused) "Paused." else "Interrupted; will resume when PC reconnects."
                )
            }
            if (transfers.isNotEmpty()) publishLocked()
        }
    }

    private fun hasActiveNonQueuedTransferLocked(): Boolean =
        transfers.values.any {
            it.state == FileTransferState.Offered ||
                it.state == FileTransferState.Accepted ||
                it.state == FileTransferState.Transferring ||
                it.state == FileTransferState.Verifying
        }

    private fun hasActiveTransferLocked(): Boolean =
        transfers.values.any { !isTerminal(it.state) }

    private fun isTerminal(state: FileTransferState): Boolean =
        state == FileTransferState.Completed ||
            state == FileTransferState.Rejected ||
            state == FileTransferState.Cancelled ||
            state == FileTransferState.Failed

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
        if (item.clipboardAction == com.nexus.android.protocol.ClipboardTransferActions.CLIPBOARD_IMAGE) {
            return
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
        val toDisconnect = mutableListOf<InternalTransfer>()
        val callsToCancel = mutableListOf<Call>()
        var shouldRecoverPeer: String? = null

        synchronized(lock) {
            for (t in transfers.values) {
                if (isTerminal(t.state)) continue
                if (peer == null || (t.destinationId != null && t.destinationId != peer)) {
                    if (t.state != FileTransferState.Paused && t.state != FileTransferState.Queued && t.state != FileTransferState.Disconnected) {
                        t.paused.set(true)
                        t.state = FileTransferState.Disconnected
                        t.errorCode = "disconnected"
                        t.errorMessage = "Connection lost. Waiting to recover."
                        t.speedBytesPerSec = 0L
                        t.activeCall?.let { callsToCancel.add(it) }
                        t.remoteCompleteDeferred?.cancel()
                        toDisconnect.add(t)
                    }
                }
            }
            if (toDisconnect.isNotEmpty()) {
                publishLocked()
            }
            if (peer != null) {
                val hasRecoverable = transfers.values.any {
                    it.direction == FileTransferDirection.AndroidToWindows &&
                        (it.destinationId == null || it.destinationId == peer) &&
                        !it.isManuallyPaused &&
                        (it.state == FileTransferState.Disconnected || it.state == FileTransferState.Interrupted || it.state == FileTransferState.Queued)
                }
                if (hasRecoverable) {
                    shouldRecoverPeer = peer
                }
            } else {
                recoveryJob?.cancel()
                recoveryJob = null
            }
        }

        callsToCancel.forEach { it.cancel() }
        toDisconnect.forEach { persistCheckpoint(it) }

        if (shouldRecoverPeer != null) {
            recoveryJob?.cancel()
            recoveryJob = scope.launch { recoverPeerTransfers(shouldRecoverPeer!!) }
        }
    }

    private suspend fun recoverPeerTransfers(peerId: String) {
        for (attempt in 1..MAX_RECOVERY_ATTEMPTS) {
            val recoverable = synchronized(lock) {
                val list = transfers.values.filter {
                    it.direction == FileTransferDirection.AndroidToWindows &&
                        (it.destinationId == null || it.destinationId == peerId) &&
                        !it.isManuallyPaused &&
                        (it.state == FileTransferState.Disconnected || it.state == FileTransferState.Interrupted)
                }
                list.forEach {
                    it.recoveryAttempt = attempt
                    it.state = FileTransferState.Recovering
                    it.errorMessage = "Recovering (attempt $attempt/$MAX_RECOVERY_ATTEMPTS)…"
                }
                if (list.isNotEmpty()) publishLocked()
                list
            }

            if (recoverable.isEmpty()) {
                pumpNextOutgoing()
                return
            }

            val delayMs = minOf(16_000L, 1_000L shl (attempt - 1))
            delay(delayMs)

            if (activeConnectionInfo()?.third != peerId) return

            synchronized(lock) {
                recoverable.forEach {
                    if (it.state == FileTransferState.Recovering && !it.isManuallyPaused) {
                        it.paused.set(false)
                        it.state = FileTransferState.Queued
                    }
                }
                publishLocked()
            }
            pumpNextOutgoing()
            delay(500L)

            val stillPending = synchronized(lock) {
                transfers.values.any {
                    it.direction == FileTransferDirection.AndroidToWindows &&
                        (it.destinationId == null || it.destinationId == peerId) &&
                        !it.isManuallyPaused &&
                        (it.state == FileTransferState.Disconnected || it.state == FileTransferState.Interrupted || it.state == FileTransferState.Recovering)
                }
            }
            if (!stillPending) return
        }
    }

    fun clearHistory() {
        historyStore?.clear()
        _historyFlow.value = emptyList()
    }

    fun enqueueOutgoingFiles(
        uriStrings: List<String>,
        expectedPeer: String? = null,
        collisionPolicy: FileCollisionPolicy = FileCollisionPolicy.Rename
    ): Int = enqueueOutgoingEntries(uriStrings.map { OutgoingEntry(it) }, expectedPeer, collisionPolicy)

    fun enqueueOutgoingEntries(
        entries: List<OutgoingEntry>,
        expectedPeer: String? = null,
        collisionPolicy: FileCollisionPolicy = FileCollisionPolicy.Rename,
        requestedBatchId: String? = null
    ): Int {
        if (requestedBatchId != null &&
            (requestedBatchId.length !in 1..64 ||
                requestedBatchId.any { !(it.isLetterOrDigit() || it == '-' || it == '_') })
        ) {
            onStatusLog("Rejected file batch with an invalid identifier.")
            return 0
        }
        val peer = activeConnectionInfo()?.third
        if (peer == null || (expectedPeer != null && peer != expectedPeer)) {
            onStatusLog("Connect to a Windows PC before sending files.")
            return 0
        }
        data class PreparedEntry(
            val uri: String?,
            val fileName: String,
            val sizeBytes: Long,
            val mimeType: String?,
            val relativePath: String?,
            val isDirectory: Boolean,
            val fingerprint: String?
        )
        val metas = mutableListOf<PreparedEntry>()
        for (entry in entries) {
            val safeRel = entry.relativePath?.let { FileNameSanitizer.sanitizeRelativePath(it) }
            if (entry.relativePath != null && safeRel == null) {
                onStatusLog("Skipped unsafe relative path.")
                continue
            }
            if (entry.isDirectory) {
                if (safeRel == null) continue
                val dirName = FileNameSanitizer.sanitize(safeRel.substringAfterLast('/'))
                metas.add(PreparedEntry(null, dirName, 0L, null, safeRel, true, null))
                continue
            }
            val uri = entry.uriString ?: continue
            val meta = environment.queryFileMetadata(uri)
            if (meta == null) {
                onStatusLog("Skipped unreadable file URI.")
                continue
            }
            val fp = "${meta.sizeBytes}:${meta.lastModifiedMs ?: 0L}"
            metas.add(PreparedEntry(uri, meta.fileName, meta.sizeBytes, meta.mimeType, safeRel, false, fp))
        }
        if (metas.isEmpty() || (expectedPeer != null && metas.size != entries.size)) return 0

        val batchId = requestedBatchId ?: UUID.randomUUID().toString().replace("-", "").take(12)
        val batchTotalBytes = metas.sumOf { it.sizeBytes }
        synchronized(lock) {
            if (expectedPeer != null && (activeConnectionInfo()?.third != expectedPeer ||
                transfers.values.count { !isTerminal(it.state) } + metas.size > 256)) return 0
            if (requestedBatchId != null && transfers.values.any {
                    it.batchId == requestedBatchId && !isTerminal(it.state)
                }
            ) {
                onStatusLog("Rejected duplicate active file batch.")
                return 0
            }
            metas.forEachIndexed { idx, entry ->
                val transferId = UUID.randomUUID().toString().replace("-", "")
                transfers[transferId] = InternalTransfer(
                    transferId = transferId,
                    direction = FileTransferDirection.AndroidToWindows,
                    fileName = entry.fileName,
                    totalBytes = entry.sizeBytes,
                    mimeType = entry.mimeType,
                    sourceUri = entry.uri,
                    destinationId = peer,
                    state = FileTransferState.Queued,
                    batchId = batchId,
                    queuePosition = idx + 1,
                    totalInBatch = metas.size,
                    batchTotalBytes = batchTotalBytes,
                    relativePath = entry.relativePath,
                    isDirectory = entry.isDirectory,
                    sourceFingerprint = entry.fingerprint,
                    collisionPolicy = collisionPolicy
                )
            }
            publishLocked()
        }
        pumpNextOutgoing()
        return metas.size
    }

    fun pauseTransfer(transferId: String, reason: String? = null): Boolean {
        val callToCancel: Call?
        val shouldNotify: Boolean
        val item = synchronized(lock) {
            val t = transfers[transferId] ?: return false
            if (isTerminal(t.state) || t.state == FileTransferState.Paused) return false
            shouldNotify = t.state != FileTransferState.Queued
            t.isManuallyPaused = true
            t.paused.set(true)
            t.state = FileTransferState.Paused
            t.errorCode = "paused"
            t.errorMessage = reason ?: "Paused by user."
            t.speedBytesPerSec = 0L
            callToCancel = t.activeCall
            t.remoteCompleteDeferred?.cancel()
            publishLocked()
            t
        }
        callToCancel?.cancel()
        persistCheckpoint(item)
        if (shouldNotify) {
            sendControlJson(
                MessageTypes.FILE_PAUSE,
                ProtocolJson.json.encodeToJsonElement(FilePausePayload(transferId, reason ?: "paused_by_user"))
            )
        }
        pumpNextOutgoing()
        return true
    }

    fun resumeTransfer(transferId: String): Boolean {
        val item = synchronized(lock) {
            val t = transfers[transferId] ?: return false
            if (t.direction != FileTransferDirection.AndroidToWindows) return false
            if (t.state != FileTransferState.Paused &&
                t.state != FileTransferState.Disconnected &&
                t.state != FileTransferState.Interrupted &&
                t.state != FileTransferState.Recovering
            ) {
                return false
            }
            t.isManuallyPaused = false
            t.paused.set(false)
            t.state = FileTransferState.Queued
            t.errorCode = null
            t.errorMessage = null
            publishLocked()
            t
        }
        persistCheckpoint(item)
        pumpNextOutgoing()
        return true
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

    fun preapproveBatch(batchId: String) {
        synchronized(lock) {
            val now = System.currentTimeMillis()
            preapprovedBatchIds.entries.removeAll { it.value <= now }
            if (preapprovedBatchIds.size >= 128) {
                preapprovedBatchIds.remove(preapprovedBatchIds.keys.first())
            }
            rejectedBatchIds.remove(batchId)
            preapprovedBatchIds[batchId] = now + 10 * 60 * 1000L
        }
    }

    fun clearBatchPreapproval(batchId: String) {
        synchronized(lock) { preapprovedBatchIds.remove(batchId) }
    }

    fun rejectBatch(batchId: String) {
        val ids = synchronized(lock) {
            preapprovedBatchIds.remove(batchId)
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
            batchTotalBytes = next.batchTotalBytes,
            relativePath = next.relativePath,
            isDirectory = next.isDirectory,
            sourceFingerprint = next.sourceFingerprint,
            resumeFromOffset = next.resumeOffsetBytes.takeIf { it > 0L },
            collisionPolicy = next.collisionPolicy.takeIf { it != FileCollisionPolicy.Rename },
            clipboardAction = next.clipboardAction
        )
        val payload = ProtocolJson.json.encodeToJsonElement(offer)
        val sent = next.destinationId == activeConnectionInfo()?.third &&
            (sendOfferToPeer?.invoke(next.destinationId!!, payload) ?: sendControlJson(MessageTypes.FILE_OFFER, payload))
        if (!sent) {
            synchronized(lock) {
                next.state = FileTransferState.Disconnected
                next.errorCode = "transport_unavailable"
                next.errorMessage = "Connection unavailable; will retry when connected."
                publishLocked()
            }
            persistCheckpoint(next)
        } else {
            persistCheckpoint(next)
            onStatusLog("Offered '${next.relativePath ?: next.fileName}' (${next.totalBytes} bytes) to Windows.")
        }
    }

    fun offerFile(uriString: String): Boolean = enqueueOutgoingFiles(listOf(uriString)) > 0

    fun acceptIncoming(transferId: String): Boolean {
        var resumeOffset = 0L
        var isDir = false
        val item = synchronized(lock) {
            val t = transfers[transferId] ?: return false
            if (t.direction != FileTransferDirection.WindowsToAndroid || t.state != FileTransferState.Offered) {
                return false
            }
            if (t.isDirectory) {
                val rel = t.relativePath
                if (rel != null && environment.ensureDirectory(rel)) {
                    t.state = FileTransferState.Completed
                    t.etaSeconds = 0L
                    recordHistoryLocked(t)
                    publishLocked()
                    isDir = true
                    t
                } else {
                    t.state = FileTransferState.Failed
                    t.errorCode = "invalid_path"
                    t.errorMessage = "Invalid directory path."
                    publishLocked()
                    sendControlJson(
                        MessageTypes.FILE_FAILED,
                        ProtocolJson.json.encodeToJsonElement(
                            FileFailedPayload(transferId, "invalid_path", t.errorMessage!!)
                        )
                    )
                    return false
                }
            } else {
                val cp = checkpointStore?.get(transferId)
                if (cp != null && t.pendingTarget != null && cp.confirmedOffsetBytes > 0L && cp.confirmedOffsetBytes <= t.totalBytes) {
                    val existingLen = t.pendingTarget!!.currentLength()
                    if (existingLen >= cp.confirmedOffsetBytes &&
                        verifyPendingPrefix(t.pendingTarget!!, cp.confirmedOffsetBytes, cp.partialSha256Hex)
                    ) {
                        resumeOffset = cp.confirmedOffsetBytes
                        t.expectedPartialSha256Hex = cp.partialSha256Hex
                    } else {
                        t.pendingTarget?.let(environment::deletePendingDestination)
                        t.pendingTarget = null
                        checkpointStore?.remove(transferId)
                        t.state = FileTransferState.Failed
                        t.errorCode = "partial_corrupted"
                        t.errorMessage = "Existing partial file was corrupted and removed."
                        publishLocked()
                        sendControlJson(
                            MessageTypes.FILE_FAILED,
                            ProtocolJson.json.encodeToJsonElement(
                                FileFailedPayload(transferId, "partial_corrupted", t.errorMessage!!)
                            )
                        )
                        return false
                    }
                }
                val remaining = maxOf(0L, t.totalBytes - resumeOffset)
                val avail = environment.availableDownloadBytes()
                if (avail != null && remaining > 0L && avail < remaining) {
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
                t.resumeOffsetBytes = resumeOffset
                t.bytesTransferred = resumeOffset
                t.wasAccepted = true
                t.state = FileTransferState.Accepted
                t.remoteCompleteDeferred = CompletableDeferred()
                publishLocked()
                t
            }
        }

        val ok = sendControlJson(
            MessageTypes.FILE_ACCEPT,
            ProtocolJson.json.encodeToJsonElement(
                FileAcceptPayload(
                    transferId = transferId,
                    resumeOffsetBytes = resumeOffset.takeIf { it > 0L }
                )
            )
        )
        if (!ok && !isDir) {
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
        val targetToDelete: PendingReceiveTarget?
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
            targetToDelete = t.pendingTarget
            t.pendingTarget = null
            t.remoteCompleteDeferred?.cancel()
            checkpointStore?.remove(transferId)
            recordHistoryLocked(t)
            publishLocked()
            wasActiveOfferedOrRunning
        }
        callToCancel?.cancel()
        targetToDelete?.let(environment::deletePendingDestination)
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
            MessageTypes.FILE_PAUSE -> handleRemotePause(payload)
            MessageTypes.FILE_RESUME -> handleRemoteResume(payload)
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
        val safeRel = offer.relativePath?.let { FileNameSanitizer.sanitizeRelativePath(it) }
        val item = synchronized(lock) {
            val existing = transfers[offer.transferId]
            if (existing != null &&
                (existing.state == FileTransferState.Paused ||
                    existing.state == FileTransferState.Disconnected ||
                    existing.state == FileTransferState.Interrupted ||
                    existing.state == FileTransferState.Recovering)
            ) {
                existing.paused.set(false)
                existing.state = FileTransferState.Offered
                existing.errorCode = null
                existing.errorMessage = null
                existing
            } else {
                InternalTransfer(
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
                    batchTotalBytes = offer.batchTotalBytes ?: offer.fileSizeBytes,
                    relativePath = safeRel,
                    isDirectory = offer.isDirectory,
                    sourceFingerprint = offer.sourceFingerprint,
                    collisionPolicy = offer.collisionPolicy ?: FileCollisionPolicy.Rename,
                    resumeOffsetBytes = offer.resumeFromOffset ?: 0L,
                    bytesTransferred = offer.resumeFromOffset ?: 0L,
                    clipboardAction = offer.clipboardAction
                )
            }
        }

        var shouldRejectBatch = false
        var shouldAutoAcceptBatch = false
        val snap = synchronized(lock) {
            val prev = transfers[offer.transferId]
            if (prev != null && prev !== item) {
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
            if (offer.batchId != null) {
                val now = System.currentTimeMillis()
                preapprovedBatchIds.entries.removeAll { it.value <= now }
                shouldAutoAcceptBatch = preapprovedBatchIds.containsKey(offer.batchId)
            }
            transfers[offer.transferId] = item
            publishLocked()
            item.toSnapshot()
        }
        if (shouldRejectBatch) {
            rejectIncoming(offer.transferId, "batch_rejected_by_user")
            return
        }
        if (offer.clipboardAction == com.nexus.android.protocol.ClipboardTransferActions.CLIPBOARD_IMAGE) {
            val peerId = activeConnectionInfo()?.third
            if (offer.fileSizeBytes > 25L * 1024 * 1024) {
                rejectIncoming(offer.transferId, "payload_too_large")
                return
            }
            if (peerId != null && isClipboardAutoReceiveEnabled(peerId)) {
                acceptIncoming(offer.transferId)
            } else {
                rejectIncoming(offer.transferId, "clipboard_receive_disabled")
            }
            return
        }
        onStatusLog("Incoming file offer: '$sanitized' (${offer.fileSizeBytes} bytes).")
        onIncomingOffer(snap)
        if (item.wasAccepted || shouldAutoAcceptBatch || autoAcceptTrustedFiles()) {
            acceptIncoming(offer.transferId)
        }
    }

    private fun handleRemoteAccept(payload: JsonElement?) {
        val accept = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileAcceptPayload>(it) }.getOrNull() }
            ?: return
        if (!ProtocolValidator.validateFileAccept(accept).isValid) return

        var completedImmediately = false
        val resumeOffset = accept.resumeOffsetBytes ?: 0L
        val item = synchronized(lock) {
            val t = transfers[accept.transferId] ?: return
            if (isTerminal(t.state)) return
            if (t.isDirectory || accept.skipped == true) {
                t.state = FileTransferState.Completed
                t.bytesTransferred = t.totalBytes
                t.etaSeconds = 0L
                checkpointStore?.remove(t.transferId)
                recordHistoryLocked(t)
                publishLocked()
                completedImmediately = true
                t
            } else {
                if (resumeOffset > t.totalBytes) {
                    failTransfer(t.transferId, "invalid_offset", "Invalid resume offset from receiver.", notifyPeer = true)
                    return
                }
                t.resumeOffsetBytes = resumeOffset
                t.bytesTransferred = resumeOffset
                t.paused.set(false)
                t.state = FileTransferState.Accepted
                publishLocked()
                t
            }
        }
        if (completedImmediately) {
            onTransferCompleted(item.toSnapshot())
            pumpNextOutgoing()
            return
        }
        val token = accept.transferToken ?: return

        when (item.direction) {
            FileTransferDirection.AndroidToWindows -> scope.launch { executeUpload(item, token, resumeOffset) }
            FileTransferDirection.WindowsToAndroid -> scope.launch { executeDownload(item, token, resumeOffset) }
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
                checkpointStore?.remove(t.transferId)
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
        val targetToDelete: PendingReceiveTarget?
        synchronized(lock) {
            val t = transfers[failed.transferId] ?: return
            if (isTerminal(t.state)) return
            t.cancelled.set(true)
            t.state = FileTransferState.Failed
            t.errorCode = failed.code
            t.errorMessage = failed.message
            callToCancel = t.activeCall
            targetToDelete = t.pendingTarget
            t.pendingTarget = null
            t.remoteCompleteDeferred?.completeExceptionally(IllegalStateException(failed.message))
            checkpointStore?.remove(failed.transferId)
            recordHistoryLocked(t)
            publishLocked()
        }
        callToCancel?.cancel()
        targetToDelete?.let(environment::deletePendingDestination)
        pumpNextOutgoing()
    }

    private fun handleRemotePause(payload: JsonElement?) {
        val pause = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FilePausePayload>(it) }.getOrNull() }
            ?: return
        if (!ProtocolValidator.validateFilePause(pause).isValid) return
        var callToCancel: Call? = null
        val item = synchronized(lock) {
            val t = transfers[pause.transferId] ?: return
            if (isTerminal(t.state)) return
            t.isManuallyPaused = true
            t.paused.set(true)
            t.state = FileTransferState.Paused
            t.errorCode = "paused"
            t.errorMessage = pause.reason ?: "Paused by peer."
            t.speedBytesPerSec = 0L
            callToCancel = t.activeCall
            t.remoteCompleteDeferred?.cancel()
            publishLocked()
            t
        }
        callToCancel?.cancel()
        persistCheckpoint(item)
        pumpNextOutgoing()
    }

    private fun handleRemoteResume(payload: JsonElement?) {
        val resume = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileResumePayload>(it) }.getOrNull() }
            ?: return
        if (!ProtocolValidator.validateFileResume(resume).isValid) return
        onStatusLog("Peer signaled resume for ${resume.transferId}.")
    }

    private fun executeUpload(item: InternalTransfer, token: String, resumeOffset: Long = 0L) {
        val conn = activeConnectionInfo()
        val uriStr = item.sourceUri
        if (conn == null || uriStr == null || conn.third != item.destinationId) {
            pauseOrDisconnect(item, isManualPause = false, "Connection unavailable for upload.")
            return
        }

        val currentMeta = environment.queryFileMetadata(uriStr)
        if (currentMeta == null) {
            failTransfer(item.transferId, "io_error", "Selected source file is no longer available.", notifyPeer = true)
            return
        }
        val currentFp = "${currentMeta.sizeBytes}:${currentMeta.lastModifiedMs ?: 0L}"
        if (item.sourceFingerprint != null && item.sourceFingerprint != currentFp) {
            failTransfer(item.transferId, "source_changed", "Source file was modified before transfer could resume.", notifyPeer = true)
            return
        }

        val (wssUrl, tlsPin, _) = conn
        val uploadUrl = "${toHttpsBaseUrl(wssUrl)}/api/files/upload/${item.transferId}"
        val client = environment.createPinnedHttpClient(tlsPin)
        val inputStream = try {
            environment.openInputStream(uriStr)
        } catch (_: SecurityException) {
            failTransfer(item.transferId, "permission_denied", "Read permission for the selected file was revoked.", notifyPeer = true)
            return
        }
        if (inputStream == null) {
            failTransfer(item.transferId, "io_error", "Cannot open selected file.", notifyPeer = true)
            return
        }
        val digest = MessageDigest.getInstance("SHA-256")
        val startNs = System.nanoTime()
        var uploadedBytes = resumeOffset
        val remainingLength = maxOf(0L, item.totalBytes - resumeOffset)

        synchronized(lock) {
            if (item.cancelled.get() || item.paused.get() || isTerminal(item.state)) {
                runCatching { inputStream.close() }
                return
            }
            item.state = FileTransferState.Transferring
            item.bytesTransferred = resumeOffset
            publishLocked()
        }

        val checksumSent = AtomicBoolean(false)

        val streamingBody = object : RequestBody() {
            override fun contentType() = (item.mimeType ?: "application/octet-stream").toMediaType()
            override fun contentLength(): Long = remainingLength

            override fun writeTo(sink: BufferedSink) {
                inputStream.use { stream ->
                    val buf = ByteArray(bufferSizeBytes)
                    if (resumeOffset > 0L) {
                        var hashed = 0L
                        while (hashed < resumeOffset) {
                            if (item.cancelled.get() || item.paused.get()) {
                                throw InterruptedException("Upload interrupted.")
                            }
                            val toRead = minOf(buf.size.toLong(), resumeOffset - hashed).toInt()
                            val n = stream.read(buf, 0, toRead)
                            if (n <= 0) throw IllegalStateException("Unexpected EOF before resume offset.")
                            digest.update(buf, 0, n)
                            hashed += n
                        }
                    }

                    var lastProgressMs = 0L
                    while (true) {
                        if (item.cancelled.get() || item.paused.get()) {
                            throw InterruptedException("Upload interrupted.")
                        }
                        val read = stream.read(buf)
                        if (read <= 0) break
                        digest.update(buf, 0, read)
                        sink.write(buf, 0, read)
                        uploadedBytes += read

                        val elapsedMs = (System.nanoTime() - startNs) / 1_000_000L
                        if (elapsedMs - lastProgressMs >= progressIntervalMs || uploadedBytes == item.totalBytes) {
                            lastProgressMs = elapsedMs
                            updateProgress(item, uploadedBytes, uploadedBytes - resumeOffset, elapsedMs, notifyPeer = false)
                        }
                    }
                    sink.flush()
                }
                if (checksumSent.compareAndSet(false, true)) {
                    val sha256Hex = bytesToHexLower(digest.digest())
                    synchronized(lock) {
                        if (!item.cancelled.get() && !item.paused.get() && !isTerminal(item.state)) {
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

        val reqBuilder = Request.Builder()
            .url(uploadUrl)
            .header(HEADER_DEVICE_ID, localDeviceId())
            .header(HEADER_TRANSFER_TOKEN, token)
            .put(streamingBody)
        if (resumeOffset > 0L) {
            reqBuilder.header(HEADER_OFFSET, resumeOffset.toString())
        }
        val call = client.newCall(reqBuilder.build())
        synchronized(lock) { item.activeCall = call }

        try {
            call.execute().use { resp ->
                if (!resp.isSuccessful) {
                    if (!item.cancelled.get() && !item.paused.get()) {
                        if (resp.code == 499) {
                            pauseOrDisconnect(item, isManualPause = false, "Upload interrupted; ready to resume.")
                        } else {
                            failTransfer(item.transferId, "http_${resp.code}", "Upload rejected (HTTP ${resp.code}).", notifyPeer = false)
                        }
                    }
                    return
                }
            }
        } catch (sec: SecurityException) {
            if (!item.cancelled.get()) {
                failTransfer(item.transferId, "permission_denied", "Read permission for the selected file was revoked.", notifyPeer = true)
            }
        } catch (ex: kotlinx.coroutines.CancellationException) {
            throw ex
        } catch (ex: Exception) {
            if (!item.cancelled.get() && !item.paused.get()) {
                pauseOrDisconnect(item, isManualPause = false, "Upload interrupted: ${ex.message ?: "stream error"}")
            }
        }
    }

    private suspend fun executeDownload(item: InternalTransfer, token: String, resumeOffset: Long = 0L) {
        val conn = activeConnectionInfo()
        if (conn == null) {
            pauseOrDisconnect(item, isManualPause = false, "Connection unavailable for download.")
            return
        }
        val (wssUrl, tlsPin, _) = conn
        val downloadUrl = "${toHttpsBaseUrl(wssUrl)}/api/files/download/${item.transferId}"
        val client = environment.createPinnedHttpClient(tlsPin)

        val pendingTarget = synchronized(lock) { item.pendingTarget }
            ?: if (item.clipboardAction == com.nexus.android.protocol.ClipboardTransferActions.CLIPBOARD_IMAGE) {
                environment.createClipboardImageDestination(item.transferId, item.fileName, item.mimeType)
            } else {
                environment.createPendingDestination(item.fileName, item.mimeType, item.relativePath, item.collisionPolicy)
            }
        if (pendingTarget == null) {
            failTransfer(item.transferId, "io_error", "Unable to create destination file.", notifyPeer = true)
            return
        }

        val reqBuilder = Request.Builder()
            .url(downloadUrl)
            .header(HEADER_DEVICE_ID, localDeviceId())
            .header(HEADER_TRANSFER_TOKEN, token)
            .get()
        if (resumeOffset > 0L) {
            reqBuilder.header(HEADER_OFFSET, resumeOffset.toString())
        }

        val call = client.newCall(reqBuilder.build())
        synchronized(lock) {
            if (item.cancelled.get() || item.paused.get() || isTerminal(item.state)) {
                if (item.cancelled.get()) environment.deletePendingDestination(pendingTarget)
                return
            }
            item.pendingTarget = pendingTarget
            item.activeCall = call
            item.state = FileTransferState.Transferring
            item.bytesTransferred = resumeOffset
            publishLocked()
        }

        val digest = MessageDigest.getInstance("SHA-256")
        val startNs = System.nanoTime()
        var received = resumeOffset
        var lastCheckpointBytes = resumeOffset

        try {
            if (resumeOffset > 0L) {
                val existingInput = pendingTarget.openReadInputStream()
                    ?: throw IllegalStateException("Partial file cannot be opened for resume verification.")
                val prefixDigest = MessageDigest.getInstance("SHA-256")
                val buf = ByteArray(bufferSizeBytes)
                existingInput.use { inp ->
                    var hashed = 0L
                    while (hashed < resumeOffset) {
                        val toRead = minOf(buf.size.toLong(), resumeOffset - hashed).toInt()
                        val n = inp.read(buf, 0, toRead)
                        if (n <= 0) throw IllegalStateException("Partial file is shorter than expected resume offset.")
                        digest.update(buf, 0, n)
                        prefixDigest.update(buf, 0, n)
                        hashed += n
                    }
                }
                val actualPrefix = bytesToHexLower(prefixDigest.digest())
                if (item.expectedPartialSha256Hex != null &&
                    !actualPrefix.equals(item.expectedPartialSha256Hex, ignoreCase = true)
                ) {
                    environment.deletePendingDestination(pendingTarget)
                    synchronized(lock) { item.pendingTarget = null }
                    checkpointStore?.remove(item.transferId)
                    failTransfer(item.transferId, "partial_corrupted", "Partial file checksum mismatch; partial file deleted.", notifyPeer = true)
                    return
                }
            }

            call.execute().use { resp ->
                if (!resp.isSuccessful || resp.body == null) {
                    if (!item.cancelled.get() && !item.paused.get()) {
                        if (resp.code == 409) {
                            environment.deletePendingDestination(pendingTarget)
                            synchronized(lock) { item.pendingTarget = null }
                            checkpointStore?.remove(item.transferId)
                            failTransfer(item.transferId, "source_changed", "Source file changed on host.", notifyPeer = true)
                        } else {
                            pauseOrDisconnect(item, isManualPause = false, "Download failed (HTTP ${resp.code}).")
                        }
                    }
                    return
                }

                val outStream = if (resumeOffset > 0L) pendingTarget.openAppendOutputStream() else pendingTarget.openOutputStream()
                outStream.use { out ->
                    resp.body!!.byteStream().use { input ->
                        val buf = ByteArray(bufferSizeBytes)
                        var lastProgressMs = 0L
                        while (true) {
                            if (item.cancelled.get() || item.paused.get()) {
                                throw InterruptedException("Download interrupted.")
                            }
                            val read = input.read(buf)
                            if (read <= 0) break
                            received += read
                            if (received > item.totalBytes) {
                                throw IllegalStateException("Received bytes exceed declared file size.")
                            }
                            digest.update(buf, 0, read)
                            out.write(buf, 0, read)

                            if (received - lastCheckpointBytes >= 32L * 1024L * 1024L) {
                                out.flush()
                                lastCheckpointBytes = received
                                persistCheckpoint(item, confirmedOffsetOverride = received)
                            }

                            val elapsedMs = (System.nanoTime() - startNs) / 1_000_000L
                            if (elapsedMs - lastProgressMs >= progressIntervalMs || received == item.totalBytes) {
                                lastProgressMs = elapsedMs
                                updateProgress(item, received, received - resumeOffset, elapsedMs, notifyPeer = true)
                            }
                        }
                        out.flush()
                    }
                }
            }

            if (received != item.totalBytes) {
                val partialSha = computePrefixSha256(pendingTarget, received)
                synchronized(lock) {
                    item.bytesTransferred = received
                    item.expectedPartialSha256Hex = partialSha
                }
                persistCheckpoint(item, confirmedOffsetOverride = received, partialShaOverride = partialSha)
                pauseOrDisconnect(item, isManualPause = false, "Download interrupted ($received/${item.totalBytes} bytes).")
                return
            }

            val actualSha256 = bytesToHexLower(digest.digest())
            synchronized(lock) {
                if (item.cancelled.get() || isTerminal(item.state)) {
                    environment.deletePendingDestination(pendingTarget)
                    item.pendingTarget = null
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
                synchronized(lock) { item.pendingTarget = null }
                checkpointStore?.remove(item.transferId)
                failTransfer(item.transferId, "sha256_mismatch", "SHA-256 verification failed; partial file deleted.", notifyPeer = true)
                return
            }

            environment.finalizeDestination(pendingTarget)
            val completedSnap = synchronized(lock) {
                item.pendingTarget = null
                item.state = FileTransferState.Completed
                item.savedLocation = pendingTarget.displayLocation
                item.savedContentUri = pendingTarget.contentUriString
                item.etaSeconds = 0L
                checkpointStore?.remove(item.transferId)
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
            if (completedSnap.clipboardAction == com.nexus.android.protocol.ClipboardTransferActions.CLIPBOARD_IMAGE) {
                onClipboardImageReceived(completedSnap)
            }
            onTransferCompleted(completedSnap)
        } catch (ex: kotlinx.coroutines.CancellationException) {
            if (item.cancelled.get()) {
                environment.deletePendingDestination(pendingTarget)
                synchronized(lock) { item.pendingTarget = null }
                checkpointStore?.remove(item.transferId)
            }
            throw ex
        } catch (ex: Exception) {
            if (item.cancelled.get()) {
                environment.deletePendingDestination(pendingTarget)
                synchronized(lock) { item.pendingTarget = null }
                checkpointStore?.remove(item.transferId)
            } else {
                val partialSha = computePrefixSha256(pendingTarget, received)
                synchronized(lock) {
                    item.bytesTransferred = received
                    item.expectedPartialSha256Hex = partialSha
                }
                persistCheckpoint(item, confirmedOffsetOverride = received, partialShaOverride = partialSha)
                if (!item.paused.get()) {
                    pauseOrDisconnect(item, isManualPause = false, "Download interrupted: ${ex.message ?: "stream error"}")
                }
            }
        }
    }

    private fun pauseOrDisconnect(item: InternalTransfer, isManualPause: Boolean, reason: String) {
        synchronized(lock) {
            if (isTerminal(item.state)) return
            item.isManuallyPaused = isManualPause
            item.paused.set(true)
            item.state = if (isManualPause) FileTransferState.Paused else FileTransferState.Disconnected
            item.errorCode = if (isManualPause) "paused" else "disconnected"
            item.errorMessage = reason
            item.speedBytesPerSec = 0L
            publishLocked()
        }
        persistCheckpoint(item)
    }

    private fun persistCheckpoint(
        item: InternalTransfer,
        confirmedOffsetOverride: Long? = null,
        partialShaOverride: String? = null
    ) {
        val store = checkpointStore ?: return
        val cp = synchronized(lock) {
            if (isTerminal(item.state)) return
            val hostId = item.destinationId ?: activeConnectionInfo()?.third ?: "windows"
            TransferCheckpoint(
                transferId = item.transferId,
                peerDeviceId = hostId,
                peerDeviceName = peerDisplayName(hostId),
                direction = item.direction,
                fileName = item.fileName,
                totalBytes = item.totalBytes,
                confirmedOffsetBytes = confirmedOffsetOverride ?: item.bytesTransferred,
                state = item.state,
                isManuallyPaused = item.isManuallyPaused,
                relativePath = item.relativePath,
                isDirectory = item.isDirectory,
                sourceUri = item.sourceUri,
                sourceFingerprint = item.sourceFingerprint,
                partialSha256Hex = partialShaOverride ?: item.expectedPartialSha256Hex,
                collisionPolicy = item.collisionPolicy,
                batchId = item.batchId,
                batchIndex = item.queuePosition,
                batchTotalFiles = item.totalInBatch,
                batchTotalBytes = item.batchTotalBytes,
                retryCount = item.recoveryAttempt
            )
        }
        store.upsert(cp)
    }

    private fun verifyPendingPrefix(target: PendingReceiveTarget, confirmedBytes: Long, expectedHex: String?): Boolean {
        if (confirmedBytes <= 0L) return true
        if (target.currentLength() < confirmedBytes) return false
        if (expectedHex.isNullOrEmpty()) return true
        val actual = computePrefixSha256(target, confirmedBytes) ?: return false
        return actual.equals(expectedHex, ignoreCase = true)
    }

    private fun computePrefixSha256(target: PendingReceiveTarget, bytesToHash: Long): String? {
        if (bytesToHash <= 0L) return null
        val inp = target.openReadInputStream() ?: return null
        return runCatching {
            val digest = MessageDigest.getInstance("SHA-256")
            val buf = ByteArray(bufferSizeBytes)
            inp.use { stream ->
                var remaining = bytesToHash
                while (remaining > 0L) {
                    val toRead = minOf(buf.size.toLong(), remaining).toInt()
                    val n = stream.read(buf, 0, toRead)
                    if (n <= 0) break
                    digest.update(buf, 0, n)
                    remaining -= n
                }
            }
            bytesToHexLower(digest.digest())
        }.getOrNull()
    }

    private fun updateProgress(
        item: InternalTransfer,
        totalTransferred: Long,
        deltaSinceResume: Long,
        elapsedMs: Long,
        notifyPeer: Boolean
    ) {
        val secs = maxOf(0.001, elapsedMs / 1000.0)
        val instSpeed = (maxOf(0L, deltaSinceResume) / secs).toDouble()

        val smoothed: Long
        val eta: Long
        synchronized(lock) {
            if (isTerminal(item.state)) return
            item.smoothedSpeed = if (item.smoothedSpeed <= 0.0) instSpeed else (0.3 * instSpeed + 0.7 * item.smoothedSpeed)
            smoothed = item.smoothedSpeed.toLong()
            eta = if (smoothed > 0L && item.totalBytes > totalTransferred) {
                (item.totalBytes - totalTransferred) / smoothed
            } else 0L
            item.bytesTransferred = totalTransferred
            item.speedBytesPerSec = smoothed
            item.etaSeconds = eta
            publishLocked()
        }

        if (notifyPeer) {
            sendControlJson(
                MessageTypes.FILE_PROGRESS,
                ProtocolJson.json.encodeToJsonElement(
                    FileProgressPayload(item.transferId, totalTransferred, item.totalBytes, smoothed, eta)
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
