package com.nexus.android.transfers

import android.content.ContentValues
import android.content.Context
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
    fun openOutputStream(): OutputStream
}

interface FileTransferEnvironment {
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

    override fun queryFileMetadata(uriString: String): LocalFileMetadata? {
        val uri = runCatching { Uri.parse(uriString) }.getOrNull() ?: return null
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
    val errorMessage: String? = null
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
        val sourceUri: String? = null,
        var state: FileTransferState = FileTransferState.Offered,
        var bytesTransferred: Long = 0L,
        var speedBytesPerSec: Long = 0L,
        var etaSeconds: Long? = null,
        var expectedSha256Hex: String? = null,
        var savedLocation: String? = null,
        var errorCode: String? = null,
        var errorMessage: String? = null,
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
            errorMessage = errorMessage
        )
    }

    private val lock = Any()
    private val transfers = LinkedHashMap<String, InternalTransfer>()
    private val _transfersFlow = MutableStateFlow<List<FileTransferSnapshot>>(emptyList())
    val transfersFlow: StateFlow<List<FileTransferSnapshot>> = _transfersFlow.asStateFlow()

    private fun hasActiveTransferLocked(): Boolean =
        transfers.values.any { !isTerminal(it.state) }

    private fun isTerminal(state: FileTransferState): Boolean =
        state == FileTransferState.Completed ||
            state == FileTransferState.Rejected ||
            state == FileTransferState.Cancelled ||
            state == FileTransferState.Failed

    private fun publishLocked() {
        _transfersFlow.value = transfers.values.map { it.toSnapshot() }.reversed()
    }

    fun offerFile(uriString: String): Boolean {
        if (activeConnectionInfo() == null) {
            onStatusLog("Connect to a Windows PC before sending files.")
            return false
        }
        val meta = environment.queryFileMetadata(uriString)
        if (meta == null) {
            onStatusLog("Unable to read selected file metadata.")
            return false
        }
        val transferId = UUID.randomUUID().toString().replace("-", "")
        val item = InternalTransfer(
            transferId = transferId,
            direction = FileTransferDirection.AndroidToWindows,
            fileName = meta.fileName,
            totalBytes = meta.sizeBytes,
            mimeType = meta.mimeType,
            sourceUri = uriString,
            state = FileTransferState.Offered
        )

        synchronized(lock) {
            if (hasActiveTransferLocked()) {
                onStatusLog("Another file transfer is already active.")
                return false
            }
            transfers[transferId] = item
            publishLocked()
        }

        val offer = FileOfferPayload(
            transferId = transferId,
            fileName = meta.fileName,
            fileSizeBytes = meta.sizeBytes,
            mimeType = meta.mimeType,
            sha256Hex = null
        )
        val sent = sendControlJson(MessageTypes.FILE_OFFER, ProtocolJson.json.encodeToJsonElement(offer))
        if (!sent) {
            failTransfer(transferId, "transport_unavailable", "Failed to send file offer.", notifyPeer = false)
            return false
        }
        onStatusLog("Offered '${meta.fileName}' (${meta.sizeBytes} bytes) to Windows.")
        return true
    }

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
        val shouldNotify = synchronized(lock) {
            val t = transfers[transferId] ?: return
            if (isTerminal(t.state)) return
            t.cancelled.set(true)
            t.state = FileTransferState.Cancelled
            t.errorCode = "cancelled"
            t.errorMessage = reason ?: "Cancelled."
            callToCancel = t.activeCall
            t.remoteCompleteDeferred?.cancel()
            publishLocked()
            true
        }
        callToCancel?.cancel()
        if (shouldNotify) {
            sendControlJson(
                MessageTypes.FILE_CANCEL,
                ProtocolJson.json.encodeToJsonElement(FileCancelPayload(transferId, reason ?: "cancelled"))
            )
        }
    }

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
            state = FileTransferState.Offered
        )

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
            if (hasActiveTransferLocked()) {
                sendControlJson(
                    MessageTypes.FILE_REJECT,
                    ProtocolJson.json.encodeToJsonElement(FileRejectPayload(offer.transferId, "transfer_busy"))
                )
                return
            }
            transfers[offer.transferId] = item
            publishLocked()
            item.toSnapshot()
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
            publishLocked()
        }
    }

    private fun handleRemoteProgress(payload: JsonElement?) {
        val progress = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<FileProgressPayload>(it) }.getOrNull() }
            ?: return
        synchronized(lock) {
            val t = transfers[progress.transferId] ?: return
            if (isTerminal(t.state) || t.direction == FileTransferDirection.WindowsToAndroid) return
            t.bytesTransferred = progress.bytesTransferred.coerceIn(0L, maxOf(0L, t.totalBytes))
            t.speedBytesPerSec = maxOf(0L, progress.speedBytesPerSec)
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
            publishLocked()
        }
        callToCancel?.cancel()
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
                publishLocked()
                completedSnap = t.toSnapshot()
            }
        }
        if (completedSnap != null) {
            onStatusLog("Sent '${completedSnap!!.fileName}' successfully.")
            onTransferCompleted(completedSnap!!)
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
            publishLocked()
        }
        callToCancel?.cancel()
    }

    private fun executeUpload(item: InternalTransfer, token: String) {
        val conn = activeConnectionInfo()
        val uriStr = item.sourceUri
        if (conn == null || uriStr == null) {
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
                item.etaSeconds = 0L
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
        val speed = (transferred / secs).toLong()
        val eta = if (speed > 0L && item.totalBytes > transferred) {
            (item.totalBytes - transferred) / speed
        } else 0L

        synchronized(lock) {
            if (isTerminal(item.state)) return
            item.bytesTransferred = transferred
            item.speedBytesPerSec = speed
            item.etaSeconds = eta
            publishLocked()
        }

        if (notifyPeer) {
            sendControlJson(
                MessageTypes.FILE_PROGRESS,
                ProtocolJson.json.encodeToJsonElement(
                    FileProgressPayload(item.transferId, transferred, item.totalBytes, speed, eta)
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
            publishLocked()
        }
        if (notifyPeer) {
            sendControlJson(
                MessageTypes.FILE_FAILED,
                ProtocolJson.json.encodeToJsonElement(FileFailedPayload(transferId, code, message))
            )
        }
    }
}

private fun com.nexus.android.protocol.ValidationResult.IsValidOrCompat(): Boolean = isValid
