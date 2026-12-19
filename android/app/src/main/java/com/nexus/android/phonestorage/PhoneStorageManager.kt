package com.nexus.android.phonestorage

import com.nexus.android.protocol.FileNameSanitizer
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PhoneStorageAccessStatusPayload
import com.nexus.android.protocol.PhoneStorageDownloadRequestPayload
import com.nexus.android.protocol.PhoneStorageDownloadResponsePayload
import com.nexus.android.protocol.PhoneStorageEntryPayload
import com.nexus.android.protocol.PhoneStorageListCancelPayload
import com.nexus.android.protocol.PhoneStorageListRequestPayload
import com.nexus.android.protocol.PhoneStorageListResponsePayload
import com.nexus.android.protocol.PhoneStorageProtocolBounds
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.transfers.OutgoingEntry
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.io.File
import java.io.IOException
import java.net.URLConnection
import java.nio.file.Files
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.Future

data class PhoneStorageUiState(
    val granted: Boolean = false,
    val rootName: String? = null,
    val statusMessage: String = "Allow Nexus to access shared phone storage."
)

/**
 * Exposes user-accessible shared storage to the paired Windows host for read-only
 * browsing and downloads through Nexus's authenticated transfer pipeline.
 */
class PhoneStorageManager(
    private val storageRoot: () -> File,
    private val hasStorageAccess: () -> Boolean,
    private val sendControlJson: (peerId: String, type: String, payload: JsonElement?) -> Boolean,
    private val enqueueDownloadEntries: (peerId: String, entries: List<OutgoingEntry>, batchId: String) -> Int = { _, _, _ -> 0 },
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    companion object {
        private const val MAX_PATH_LENGTH = PhoneStorageProtocolBounds.MAX_PATH_LENGTH
        private const val MAX_ENTRIES_PER_CHUNK = PhoneStorageProtocolBounds.MAX_ENTRIES_PER_CHUNK
        private const val MAX_LIST_RESPONSE_PAYLOAD_BYTES = PhoneStorageProtocolBounds.MAX_LIST_RESPONSE_PAYLOAD_BYTES
        private const val MAX_DIRECTORY_CHUNKS = PhoneStorageProtocolBounds.MAX_DIRECTORY_CHUNKS
        private const val MAX_DOWNLOAD_PATHS_PER_REQUEST = PhoneStorageProtocolBounds.MAX_DOWNLOAD_PATHS_PER_REQUEST
        private const val MAX_RECURSIVE_ITEMS = PhoneStorageProtocolBounds.MAX_RECURSIVE_ITEMS
        private const val ROOT_NAME = "Internal shared storage"
    }

    private val executor = Executors.newSingleThreadExecutor { runnable ->
        Thread(runnable, "nexus-phone-storage").apply { isDaemon = true }
    }
    private val listingExecutor = Executors.newFixedThreadPool(2) { runnable ->
        Thread(runnable, "nexus-phone-storage-list").apply { isDaemon = true }
    }
    private val listingLock = Any()
    private val activeListingIds = HashMap<String, String>()
    private val listingFutures = HashMap<String, Future<*>>()

    private val _uiState = MutableStateFlow(buildUiState())
    val uiState: StateFlow<PhoneStorageUiState> = _uiState.asStateFlow()

    fun refreshAccessStatus() {
        _uiState.value = buildUiState()
    }

    fun hasAccess(): Boolean = hasStorageAccessSafely() && storageRootOrNull() != null

    fun pushAccessStatus(peerId: String) {
        executor.execute { sendAccessStatus(peerId) }
    }

    fun handleMessage(peerId: String, type: String, payload: JsonElement?) {
        if (type == MessageTypes.PHONE_STORAGE_LIST_REQUEST) {
            val request = payload?.let {
                runCatching {
                    ProtocolJson.json.decodeFromJsonElement<PhoneStorageListRequestPayload>(it)
                }.getOrNull()
            }
            if (request == null) {
                executor.execute {
                    sendListError(peerId, "", "Invalid directory listing request.", null)
                }
            } else {
                startDirectoryListing(peerId, request)
            }
            return
        }
        if (type == MessageTypes.PHONE_STORAGE_LIST_CANCEL) {
            val request = payload?.let {
                runCatching {
                    ProtocolJson.json.decodeFromJsonElement<PhoneStorageListCancelPayload>(it)
                }.getOrNull()
            }
            if (request != null) cancelDirectoryListing(peerId, request.requestId)
            return
        }

        executor.execute {
            when (type) {
                MessageTypes.PHONE_STORAGE_ACCESS_REQUEST -> sendAccessStatus(peerId)
                MessageTypes.PHONE_STORAGE_DOWNLOAD_REQUEST -> {
                    val request = payload?.let {
                        runCatching {
                            ProtocolJson.json.decodeFromJsonElement<PhoneStorageDownloadRequestPayload>(it)
                        }.getOrNull()
                    }
                    if (request == null) {
                        sendDownloadResponse(peerId, "", false, "Invalid download request.", null, 0)
                    } else {
                        handleDownloadRequest(peerId, request)
                    }
                }
            }
        }
    }

    private fun startDirectoryListing(peerId: String, request: PhoneStorageListRequestPayload) {
        val cancellationId = request.requestId ?: UUID.randomUUID().toString()
        synchronized(listingLock) {
            listingFutures.remove(peerId)?.cancel(true)
            activeListingIds[peerId] = cancellationId
            listingFutures[peerId] = listingExecutor.submit {
                try {
                    listDirectory(peerId, request.path, request.requestId, cancellationId)
                } finally {
                    synchronized(listingLock) {
                        if (activeListingIds[peerId] == cancellationId) {
                            activeListingIds.remove(peerId)
                            listingFutures.remove(peerId)
                        }
                    }
                }
            }
        }
    }

    private fun cancelDirectoryListing(peerId: String, requestId: String) {
        synchronized(listingLock) {
            if (activeListingIds[peerId] != requestId) return
            activeListingIds.remove(peerId)
            listingFutures.remove(peerId)?.cancel(true)
        }
    }

    private fun isListingCurrent(peerId: String, cancellationId: String): Boolean =
        synchronized(listingLock) {
            activeListingIds[peerId] == cancellationId
        }

    private fun sendAccessStatus(peerId: String) {
        val state = buildUiState()
        _uiState.value = state
        val payload = PhoneStorageAccessStatusPayload(
            granted = state.granted,
            rootName = state.rootName,
            message = state.statusMessage
        )
        sendControlJson(
            peerId,
            MessageTypes.PHONE_STORAGE_ACCESS_STATUS,
            ProtocolJson.json.encodeToJsonElement(payload)
        )
    }

    private fun listDirectory(
        peerId: String,
        rawPath: String,
        requestId: String?,
        cancellationId: String
    ) {
        if (!isListingCurrent(peerId, cancellationId)) return
        if (!hasStorageAccessSafely()) {
            if (isListingCurrent(peerId, cancellationId)) {
                sendListError(peerId, rawPath, "All-files access has not been granted on Android.", requestId)
            }
            return
        }
        val root = storageRootOrNull()
        if (root == null) {
            if (isListingCurrent(peerId, cancellationId)) {
                sendListError(peerId, rawPath, "Shared phone storage is unavailable.", requestId)
            }
            return
        }
        val normalizedPath = normalizeRelativePath(rawPath)
        if (normalizedPath == null) {
            if (isListingCurrent(peerId, cancellationId)) {
                sendListError(peerId, rawPath, "Invalid folder path.", requestId)
            }
            return
        }

        try {
            val directory = resolveStoragePath(root, normalizedPath)
                ?: throw IllegalArgumentException("The requested folder is unavailable.")
            if (!directory.exists() || !directory.isDirectory) {
                throw IllegalArgumentException("The requested path is not a folder.")
            }
            val children = directory.listFiles()
                ?: throw IllegalStateException("Android could not list this folder.")
            val entries = children.mapNotNull { child ->
                val name = child.name
                if (!isRepresentableName(name)) {
                    onDiagnosticLog("[PhoneStorage] Skipped an unsupported shared-storage name.")
                    return@mapNotNull null
                }
                val childPath = if (normalizedPath.isEmpty()) name else "$normalizedPath/$name"
                if (childPath.length > MAX_PATH_LENGTH) {
                    throw IllegalArgumentException("A phone storage path exceeds the supported length.")
                }
                val safeChild = resolveStoragePath(root, childPath) ?: run {
                    onDiagnosticLog("[PhoneStorage] Skipped an unsafe or symbolic-link entry.")
                    return@mapNotNull null
                }
                if (!safeChild.exists() || (!safeChild.isDirectory && !safeChild.isFile)) {
                    return@mapNotNull null
                }
                PhoneStorageEntryPayload(
                    name = name,
                    path = childPath,
                    isDirectory = safeChild.isDirectory,
                    sizeBytes = if (safeChild.isDirectory) 0L else safeChild.length(),
                    lastModified = safeChild.lastModified(),
                    mimeType = if (safeChild.isDirectory) null else URLConnection.guessContentTypeFromName(name),
                    canRead = safeChild.canRead(),
                    canWrite = false
                )
            }.sortedWith(
                compareByDescending<PhoneStorageEntryPayload> { it.isDirectory }
                    .thenBy(String.CASE_INSENSITIVE_ORDER) { it.name }
            )

            val parentPath = if (normalizedPath.isEmpty()) null else normalizedPath.substringBeforeLast('/', "")
            val chunks = chunkDirectoryEntries(normalizedPath, parentPath, requestId, entries)
            for ((index, chunk) in chunks.withIndex()) {
                if (!isListingCurrent(peerId, cancellationId)) return
                val response = PhoneStorageListResponsePayload(
                    path = normalizedPath,
                    parentPath = parentPath,
                    entries = chunk,
                    requestId = requestId,
                    chunkIndex = index,
                    totalChunks = chunks.size
                )
                val payload = ProtocolJson.json.encodeToJsonElement(response)
                if (payload.toString().toByteArray(Charsets.UTF_8).size > MAX_LIST_RESPONSE_PAYLOAD_BYTES) {
                    throw IllegalStateException("Directory metadata could not be split into safe message sizes.")
                }
                if (!sendControlJson(peerId, MessageTypes.PHONE_STORAGE_LIST_RESPONSE, payload)) {
                    onDiagnosticLog("[PhoneStorage] Could not send directory response for '$normalizedPath'.")
                    return
                }
            }
        } catch (error: IOException) {
            if (!isListingCurrent(peerId, cancellationId)) return
            onDiagnosticLog("[PhoneStorage] List failed for '$normalizedPath': ${error.message}")
            sendListError(peerId, normalizedPath, "Unable to read this folder.", requestId)
        } catch (error: SecurityException) {
            if (!isListingCurrent(peerId, cancellationId)) return
            onDiagnosticLog("[PhoneStorage] List access denied for '$normalizedPath': ${error.message}")
            sendListError(peerId, normalizedPath, "Android denied access to this folder.", requestId)
        } catch (error: IllegalArgumentException) {
            if (!isListingCurrent(peerId, cancellationId)) return
            onDiagnosticLog("[PhoneStorage] List failed for '$normalizedPath': ${error.message}")
            sendListError(peerId, normalizedPath, error.message ?: "Unable to read this folder.", requestId)
        } catch (error: IllegalStateException) {
            if (!isListingCurrent(peerId, cancellationId)) return
            onDiagnosticLog("[PhoneStorage] List failed for '$normalizedPath': ${error.message}")
            sendListError(peerId, normalizedPath, error.message ?: "Unable to read this folder.", requestId)
        }
    }

    private fun handleDownloadRequest(peerId: String, request: PhoneStorageDownloadRequestPayload) {
        if (!hasAccess()) {
            sendDownloadResponse(peerId, request.path, false, "All-files access is not granted on Android.", request.batchId, 0)
            return
        }

        val rawPaths = request.paths?.takeIf { it.isNotEmpty() } ?: listOf(request.path)
        if (rawPaths.size > MAX_DOWNLOAD_PATHS_PER_REQUEST) {
            sendDownloadResponse(
                peerId,
                request.path,
                false,
                "Select no more than $MAX_DOWNLOAD_PATHS_PER_REQUEST items.",
                request.batchId,
                0
            )
            return
        }

        val requestedPaths = rawPaths.map(::normalizeRelativePath)
        if (requestedPaths.any { it == null || it.isEmpty() }) {
            sendDownloadResponse(peerId, request.path, false, "The request contains an invalid storage path.", request.batchId, 0)
            return
        }
        val cleanPaths = requestedPaths.filterNotNull().distinct()
        if (cleanPaths.isEmpty()) {
            sendDownloadResponse(peerId, request.path, false, "No valid file or folder paths requested.", request.batchId, 0)
            return
        }

        val batchId = request.batchId?.takeIf {
            it.length in 1..64 && it.all { char -> char.isLetterOrDigit() || char == '-' || char == '_' }
        } ?: if (request.batchId == null) UUID.randomUUID().toString().replace("-", "").take(12) else null
        if (batchId == null) {
            sendDownloadResponse(peerId, request.path, false, "Invalid download batch identifier.", request.batchId, 0)
            return
        }

        val root = storageRootOrNull()
        if (root == null) {
            sendDownloadResponse(peerId, request.path, false, "Shared phone storage is unavailable.", batchId, 0)
            return
        }
        val entries = mutableListOf<OutgoingEntry>()
        val isMultiOrFolder = cleanPaths.size > 1

        try {
            for (relativePath in cleanPaths) {
                if (entries.size >= MAX_RECURSIVE_ITEMS) {
                    throw IllegalArgumentException("The selected items exceed the $MAX_RECURSIVE_ITEMS-item transfer limit.")
                }
                val file = resolveStoragePath(root, relativePath)
                    ?: throw IllegalArgumentException("The selected phone storage item is no longer available.")
                if (!file.exists() || !file.canRead()) {
                    throw IllegalArgumentException("Android cannot read the selected phone storage item.")
                }
                when {
                    file.isDirectory -> collectDirectoryEntries(root, file, file.name, entries)
                    file.isFile -> {
                        val targetRelativePath = if (isMultiOrFolder) FileNameSanitizer.sanitize(file.name) else null
                        entries.add(OutgoingEntry(file.toURI().toString(), targetRelativePath, isDirectory = false))
                    }
                    else -> throw IllegalArgumentException("The selected phone storage item is not a regular file or folder.")
                }
            }
        } catch (error: IOException) {
            onDiagnosticLog("[PhoneStorage] Download preparation failed: ${error.message}")
            sendDownloadResponse(peerId, request.path, false, "Android could not read the selected items.", batchId, 0)
            return
        } catch (error: SecurityException) {
            onDiagnosticLog("[PhoneStorage] Download access denied: ${error.message}")
            sendDownloadResponse(peerId, request.path, false, "Android denied access to the selected items.", batchId, 0)
            return
        } catch (error: IllegalArgumentException) {
            onDiagnosticLog("[PhoneStorage] Download preparation failed: ${error.message}")
            sendDownloadResponse(peerId, request.path, false, error.message ?: "Failed to prepare download.", batchId, 0)
            return
        } catch (error: IllegalStateException) {
            onDiagnosticLog("[PhoneStorage] Download preparation failed: ${error.message}")
            sendDownloadResponse(peerId, request.path, false, error.message ?: "Failed to prepare download.", batchId, 0)
            return
        }

        if (entries.isEmpty()) {
            sendDownloadResponse(peerId, request.path, false, "Selected items contained no readable files.", batchId, 0)
            return
        }
        val queued = enqueueDownloadEntries(peerId, entries, batchId)
        if (queued <= 0) {
            sendDownloadResponse(peerId, request.path, false, "Could not queue file transfer on Android.", batchId, 0)
            return
        }
        sendDownloadResponse(peerId, cleanPaths.first(), true, "Queued $queued item(s).", batchId, queued)
    }

    private fun collectDirectoryEntries(
        root: File,
        directory: File,
        relativePrefix: String,
        output: MutableList<OutgoingEntry>
    ) {
        val safePrefix = FileNameSanitizer.sanitizeRelativePath(relativePrefix)
            ?: throw IllegalArgumentException("The selected folder name is not supported.")
        val stack = ArrayDeque<Pair<File, String>>()
        stack.addLast(directory to safePrefix)

        while (stack.isNotEmpty()) {
            val (currentDirectory, prefix) = stack.removeFirst()
            val children = currentDirectory.listFiles()
                ?: throw IllegalStateException("Android could not read a folder in the selected transfer.")
            if (children.isEmpty()) {
                if (output.size >= MAX_RECURSIVE_ITEMS) {
                    throw IllegalArgumentException("The selected folder exceeds the $MAX_RECURSIVE_ITEMS-item transfer limit.")
                }
                output.add(OutgoingEntry(null, prefix, isDirectory = true))
                continue
            }

            for (child in children) {
                if (output.size >= MAX_RECURSIVE_ITEMS) {
                    throw IllegalArgumentException("The selected folder exceeds the $MAX_RECURSIVE_ITEMS-item transfer limit.")
                }
                if (!isRepresentableName(child.name)) continue
                val childRelativePath = "$prefix/${FileNameSanitizer.sanitize(child.name)}"
                val safeRelativePath = FileNameSanitizer.sanitizeRelativePath(childRelativePath) ?: continue
                val storageRelativePath = relativePathFromRoot(root, child)
                    ?: throw IllegalArgumentException("A selected folder contains an invalid path.")
                val safeChild = resolveStoragePath(root, storageRelativePath) ?: continue
                if (!safeChild.exists() || !safeChild.canRead()) continue
                when {
                    safeChild.isDirectory -> stack.addLast(safeChild to safeRelativePath)
                    safeChild.isFile -> output.add(
                        OutgoingEntry(safeChild.toURI().toString(), safeRelativePath, isDirectory = false)
                    )
                }
            }
        }
    }

    private fun chunkDirectoryEntries(
        path: String,
        parentPath: String?,
        requestId: String?,
        entries: List<PhoneStorageEntryPayload>
    ): List<List<PhoneStorageEntryPayload>> {
        if (entries.isEmpty()) return listOf(emptyList())

        fun encodedSize(chunk: List<PhoneStorageEntryPayload>): Int {
            val payload = ProtocolJson.json.encodeToJsonElement(
                PhoneStorageListResponsePayload(path, parentPath, chunk, requestId = requestId)
            )
            return payload.toString().toByteArray(Charsets.UTF_8).size
        }

        val chunks = mutableListOf<List<PhoneStorageEntryPayload>>()
        val current = mutableListOf<PhoneStorageEntryPayload>()
        for (entry in entries) {
            val candidate = current + entry
            if (candidate.size <= MAX_ENTRIES_PER_CHUNK &&
                encodedSize(candidate) <= MAX_LIST_RESPONSE_PAYLOAD_BYTES
            ) {
                current.add(entry)
                continue
            }
            if (current.isEmpty() || encodedSize(listOf(entry)) > MAX_LIST_RESPONSE_PAYLOAD_BYTES) {
                throw IllegalArgumentException("A phone storage entry is too large to send safely.")
            }
            chunks.add(current.toList())
            current.clear()
            current.add(entry)
        }
        if (current.isNotEmpty()) chunks.add(current.toList())
        if (chunks.size > MAX_DIRECTORY_CHUNKS) {
            throw IllegalArgumentException("This folder contains too many entries to display.")
        }
        return chunks
    }

    private fun normalizeRelativePath(raw: String): String? {
        val trimmed = raw.trim('/')
        if (trimmed.length > MAX_PATH_LENGTH) return null
        if (trimmed.isEmpty()) return ""
        if (trimmed.contains('\\') || trimmed.any(Char::isISOControl)) return null
        val segments = trimmed.split('/')
        if (segments.any { it.isEmpty() || it == "." || it == ".." }) return null
        return segments.joinToString("/")
    }

    private fun resolveStoragePath(root: File, rawPath: String): File? {
        val normalizedPath = normalizeRelativePath(rawPath) ?: return null
        return try {
            var candidate = root
            if (normalizedPath.isNotEmpty()) {
                for (segment in normalizedPath.split('/')) {
                    candidate = File(candidate, segment)
                    if (Files.isSymbolicLink(candidate.toPath())) return null
                }
            }
            val canonicalRoot = root.canonicalFile
            val canonicalCandidate = candidate.canonicalFile
            val rootPath = canonicalRoot.path.trimEnd(File.separatorChar)
            val candidatePath = canonicalCandidate.path
            val withinRoot = candidatePath == rootPath ||
                candidatePath.startsWith(
                    rootPath + File.separator,
                    ignoreCase = File.separatorChar == '\\'
                )
            canonicalCandidate.takeIf { withinRoot }
        } catch (_: IOException) {
            null
        } catch (_: SecurityException) {
            null
        }
    }

    private fun relativePathFromRoot(root: File, child: File): String? {
        return try {
            root.toPath().relativize(child.canonicalFile.toPath())
                .toString()
                .replace(File.separatorChar, '/')
                .takeIf { it.isNotEmpty() }
        } catch (_: IllegalArgumentException) {
            null
        } catch (_: IOException) {
            null
        }
    }

    private fun isRepresentableName(name: String): Boolean =
        name.isNotBlank() && name != "." && name != ".." &&
            '/' !in name && '\\' !in name && name.none(Char::isISOControl)

    private fun hasStorageAccessSafely(): Boolean {
        return try {
            hasStorageAccess()
        } catch (error: SecurityException) {
            onDiagnosticLog("[PhoneStorage] Could not verify Android storage access: ${error.message}")
            false
        }
    }

    private fun storageRootOrNull(): File? {
        return try {
            storageRoot().canonicalFile.takeIf { it.isDirectory && it.canRead() }
        } catch (error: IOException) {
            onDiagnosticLog("[PhoneStorage] Could not resolve shared storage root: ${error.message}")
            null
        } catch (error: SecurityException) {
            onDiagnosticLog("[PhoneStorage] Could not access shared storage root: ${error.message}")
            null
        }
    }

    private fun buildUiState(): PhoneStorageUiState {
        val granted = hasStorageAccessSafely() && storageRootOrNull() != null
        return PhoneStorageUiState(
            granted = granted,
            rootName = if (granted) ROOT_NAME else null,
            statusMessage = if (granted) {
                "Windows can browse user-accessible files in shared storage."
            } else {
                "Allow Nexus to manage all files so Windows can browse shared storage."
            }
        )
    }

    private fun sendListError(peerId: String, path: String, error: String, requestId: String?) {
        val response = PhoneStorageListResponsePayload(
            path = path,
            parentPath = null,
            entries = emptyList(),
            success = false,
            error = error,
            requestId = requestId
        )
        sendControlJson(
            peerId,
            MessageTypes.PHONE_STORAGE_LIST_RESPONSE,
            ProtocolJson.json.encodeToJsonElement(response)
        )
    }

    private fun sendDownloadResponse(
        peerId: String,
        path: String,
        accepted: Boolean,
        message: String?,
        batchId: String?,
        queuedCount: Int
    ) {
        val response = PhoneStorageDownloadResponsePayload(path, accepted, message, batchId, queuedCount)
        sendControlJson(
            peerId,
            MessageTypes.PHONE_STORAGE_DOWNLOAD_RESPONSE,
            ProtocolJson.json.encodeToJsonElement(response)
        )
    }
}
