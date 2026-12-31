package com.nexus.android.pcstorage

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PhoneStorageDownloadRequestPayload
import com.nexus.android.protocol.PhoneStorageDownloadResponsePayload
import com.nexus.android.protocol.PhoneStorageEntryPayload
import com.nexus.android.protocol.PhoneStorageListRequestPayload
import com.nexus.android.protocol.PhoneStorageListResponsePayload
import com.nexus.android.protocol.PhoneStorageProtocolBounds
import com.nexus.android.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.util.UUID

data class PcStorageUiState(
    val peerId: String? = null,
    val currentPath: String = "",
    val parentPath: String? = null,
    val entries: List<PhoneStorageEntryPayload> = emptyList(),
    val isLoading: Boolean = false,
    val errorMessage: String? = null,
    val statusMessage: String? = null,
    val requestId: String? = null,
    val totalChunks: Int = 0,
    val receivedChunks: Map<Int, List<PhoneStorageEntryPayload>> = emptyMap(),
    val canGoBack: Boolean = false,
    val canGoForward: Boolean = false
)

class PcStorageBrowserManager(
    private val sendControlJson: (peerId: String, type: String, payload: JsonElement?) -> Boolean,
    private val markBatchForAutoAccept: (String) -> Unit,
    private val clearBatchAutoAccept: (String) -> Unit,
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    private val _uiState = MutableStateFlow(PcStorageUiState())
    val uiState: StateFlow<PcStorageUiState> = _uiState.asStateFlow()
    private val batches = linkedSetOf<String>()
    private fun clearBatches() {
        batches.forEach(clearBatchAutoAccept)
        batches.clear()
    }

    private val backStack = ArrayDeque<String>()
    private val forwardStack = ArrayDeque<String>()

    @Synchronized
    fun disconnect() {
        clearBatches()
        backStack.clear()
        forwardStack.clear()
        _uiState.value = PcStorageUiState()
    }

    @Synchronized
    fun ensureLoaded(peerId: String) {
        if (_uiState.value.peerId == peerId && _uiState.value.isLoading) return
        if (_uiState.value.peerId != peerId) {
            clearBatches()
            backStack.clear()
            forwardStack.clear()
            _uiState.value = PcStorageUiState(peerId = peerId)
        }
        requestDirectory(peerId, _uiState.value.currentPath, updateHistory = false)
    }

    @Synchronized
    fun navigateTo(path: String) {
        val peerId = _uiState.value.peerId ?: return
        if (path == _uiState.value.currentPath && !_uiState.value.isLoading) {
            refresh()
            return
        }
        requestDirectory(peerId, path, updateHistory = true)
    }

    @Synchronized
    fun refresh() {
        val state = _uiState.value
        val peerId = state.peerId ?: return
        requestDirectory(peerId, state.currentPath, updateHistory = false)
    }

    @Synchronized
    fun navigateBack() {
        val peerId = _uiState.value.peerId ?: return
        if (backStack.isEmpty()) return
        forwardStack.addLast(_uiState.value.currentPath)
        requestDirectory(peerId, backStack.removeLast(), updateHistory = false)
        updateNavigationFlags()
    }

    @Synchronized
    fun navigateForward() {
        val peerId = _uiState.value.peerId ?: return
        if (forwardStack.isEmpty()) return
        backStack.addLast(_uiState.value.currentPath)
        requestDirectory(peerId, forwardStack.removeLast(), updateHistory = false)
        updateNavigationFlags()
    }

    @Synchronized
    fun navigateUp() {
        _uiState.value.parentPath?.let(::navigateTo)
    }

    @Synchronized
    fun download(paths: List<String>): Boolean {
        val state = _uiState.value
        val peerId = state.peerId ?: return false
        val requestedPaths = paths.distinct()
        if (requestedPaths.isEmpty() ||
            requestedPaths.size > PhoneStorageProtocolBounds.MAX_DOWNLOAD_PATHS_PER_REQUEST ||
            requestedPaths.any { !isValidPcPath(it) }
        ) {
            _uiState.value = state.copy(errorMessage = "Select up to ${PhoneStorageProtocolBounds.MAX_DOWNLOAD_PATHS_PER_REQUEST} valid files or folders.")
            return false
        }

        val batchId = UUID.randomUUID().toString().replace("-", "")
        if (batches.size >= 256) {
            val oldest = batches.first()
            clearBatchAutoAccept(oldest)
            batches.remove(oldest)
        }
        batches.add(batchId)
        markBatchForAutoAccept(batchId)
        val payload = ProtocolJson.json.encodeToJsonElement(
            PhoneStorageDownloadRequestPayload(
                path = requestedPaths.first(),
                paths = requestedPaths,
                batchId = batchId
            )
        )
        if (!sendControlJson(peerId, MessageTypes.PC_STORAGE_DOWNLOAD_REQUEST, payload)) {
            batches.remove(batchId)
            clearBatchAutoAccept(batchId)
            _uiState.value = state.copy(errorMessage = "Could not send the download request. Check that the PC is connected.")
            return false
        }
        _uiState.value = state.copy(
            errorMessage = null,
            statusMessage = "Download requested. Incoming files will appear in Transfers."
        )
        return true
    }

    @Synchronized
    fun handleIncomingMessage(peerId: String, messageType: String, payload: JsonElement?) {
        if (payload == null) {
            onDiagnosticLog("[PcStorage] Ignored $messageType from $peerId without a payload.")
            return
        }
        when (messageType) {
            MessageTypes.PC_STORAGE_LIST_RESPONSE -> {
                val response = runCatching {
                    ProtocolJson.json.decodeFromJsonElement<PhoneStorageListResponsePayload>(payload)
                }.getOrElse { error ->
                    failCurrentRequest(peerId, "The PC sent an invalid folder listing.")
                    onDiagnosticLog("[PcStorage] Could not decode folder listing from $peerId: ${error.javaClass.simpleName}")
                    return
                }
                handleListResponse(peerId, response)
            }
            MessageTypes.PC_STORAGE_DOWNLOAD_RESPONSE -> {
                val response = runCatching {
                    ProtocolJson.json.decodeFromJsonElement<PhoneStorageDownloadResponsePayload>(payload)
                }.getOrElse { error ->
                    failCurrentRequest(peerId, "The PC sent an invalid download response.")
                    onDiagnosticLog("[PcStorage] Could not decode download response from $peerId: ${error.javaClass.simpleName}")
                    return
                }
                handleDownloadResponse(peerId, response)
            }
        }
    }

    private fun requestDirectory(peerId: String, path: String, updateHistory: Boolean) {
        if (path.isNotEmpty() && !isValidPcPath(path)) {
            _uiState.value = _uiState.value.copy(errorMessage = "The selected PC folder path is invalid.")
            return
        }
        val previous = _uiState.value
        if (updateHistory && path != previous.currentPath) {
            backStack.addLast(previous.currentPath)
            forwardStack.clear()
        }
        val requestId = UUID.randomUUID().toString()
        _uiState.value = previous.copy(
            peerId = peerId,
            currentPath = path,
            parentPath = null,
            entries = emptyList(),
            isLoading = true,
            errorMessage = null,
            statusMessage = null,
            requestId = requestId,
            totalChunks = 0,
            receivedChunks = emptyMap(),
            canGoBack = backStack.isNotEmpty(),
            canGoForward = forwardStack.isNotEmpty()
        )
        val payload = ProtocolJson.json.encodeToJsonElement(PhoneStorageListRequestPayload(path, requestId))
        if (!sendControlJson(peerId, MessageTypes.PC_STORAGE_LIST_REQUEST, payload)) {
            _uiState.value = _uiState.value.copy(
                isLoading = false,
                requestId = null,
                errorMessage = "Could not send the folder request. Check that the PC is connected."
            )
        }
    }

    private fun handleListResponse(peerId: String, response: PhoneStorageListResponsePayload) {
        val state = _uiState.value
        if (state.peerId != peerId) return
        if (response.errorCode == "storage_changed" || response.errorCode == "storage_revoked") {
            clearBatches()
            backStack.clear()
            forwardStack.clear()
            _uiState.value = PcStorageUiState(peerId = peerId,
                errorMessage = if (response.errorCode == "storage_revoked")
                    "Storage access has been removed by your computer." else null)
            if (response.errorCode == "storage_changed") requestDirectory(peerId, "", updateHistory = false)
            return
        }
        if (!state.isLoading ||
            response.requestId != state.requestId || (response.success && response.path != state.currentPath)
        ) return
        if (response.errorCode == "storage_disabled" || response.errorCode == "permission_denied") {
            clearBatches()
            backStack.clear()
            forwardStack.clear()
            _uiState.value = PcStorageUiState(peerId = peerId, errorMessage =
                if (response.errorCode == "storage_disabled")
                    "PC storage access is disabled.\nEnable PC Storage Access in Nexus settings on your computer to browse shared folders."
                else "Storage access has been removed by your computer.")
            return
        }
        if (!response.success) {
            _uiState.value = state.copy(
                isLoading = false,
                requestId = null,
                receivedChunks = emptyMap(),
                errorMessage = response.error ?: "The PC could not read this folder."
            )
            return
        }
        if (response.totalChunks !in 1..PhoneStorageProtocolBounds.MAX_DIRECTORY_CHUNKS ||
            response.chunkIndex !in 0 until response.totalChunks ||
            response.entries.size > PhoneStorageProtocolBounds.MAX_ENTRIES_PER_CHUNK ||
            (state.totalChunks != 0 && state.totalChunks != response.totalChunks) ||
            response.parentPath?.let { !isValidPcPath(it) } == true ||
            response.entries.any { !isValidEntry(response.path, it) }
        ) {
            _uiState.value = state.copy(
                isLoading = false,
                requestId = null,
                receivedChunks = emptyMap(),
                errorMessage = "The PC sent an invalid or oversized folder listing."
            )
            onDiagnosticLog("[PcStorage] Rejected malformed folder listing from $peerId.")
            return
        }

        val chunks = state.receivedChunks + (response.chunkIndex to response.entries)
        val totalChunks = response.totalChunks
        if (chunks.size < totalChunks) {
            _uiState.value = state.copy(
                parentPath = response.parentPath,
                totalChunks = totalChunks,
                receivedChunks = chunks
            )
            return
        }

        val entries = (0 until totalChunks).flatMap { chunks[it].orEmpty() }
            .sortedWith(compareBy<PhoneStorageEntryPayload> { !it.isDirectory }.thenBy { it.name.lowercase() })
        _uiState.value = state.copy(
            parentPath = response.parentPath,
            entries = entries,
            isLoading = false,
            requestId = null,
            totalChunks = totalChunks,
            receivedChunks = emptyMap(),
            errorMessage = null,
            statusMessage = "${entries.size} item${if (entries.size == 1) "" else "s"}"
        )
    }

    private fun handleDownloadResponse(peerId: String, response: PhoneStorageDownloadResponsePayload) {
        if (_uiState.value.peerId != peerId) return
        val batchId = response.batchId
        if (batchId == null) {
            _uiState.value = _uiState.value.copy(errorMessage = "The PC response did not include a transfer ID.")
            return
        }
        if (batchId !in batches) return
        if (!response.accepted) {
            batches.remove(batchId)
            clearBatchAutoAccept(batchId)
        }
        if (response.errorCode == "storage_disabled" || response.errorCode == "permission_denied") {
            disconnect()
            _uiState.value = PcStorageUiState(peerId = peerId, errorMessage =
                if (response.errorCode == "storage_disabled")
                    "PC storage access is disabled.\nEnable PC Storage Access in Nexus settings on your computer to browse shared folders."
                else "Storage access has been removed by your computer.")
            return
        }
        _uiState.value = _uiState.value.copy(
            errorMessage = if (response.accepted) null else response.message ?: "The PC rejected this download.",
            statusMessage = if (response.accepted) {
                response.message ?: "Download queued. Incoming files will appear in Transfers."
            } else null
        )
    }

    private fun failCurrentRequest(peerId: String, message: String) {
        if (_uiState.value.peerId == peerId && _uiState.value.isLoading) {
            _uiState.value = _uiState.value.copy(isLoading = false, requestId = null, errorMessage = message)
        }
    }

    private fun isValidEntry(directoryPath: String, entry: PhoneStorageEntryPayload): Boolean {
        if (entry.name.isBlank() || entry.name.length > PhoneStorageProtocolBounds.MAX_PATH_LENGTH ||
            entry.name == "." || entry.name == ".." || entry.name.any { it == '\\' || it == '/' || it.code < 32 } ||
            entry.sizeBytes < 0 || !isValidPcPath(entry.path)
        ) return false
        if (directoryPath.isEmpty()) return entry.isDirectory
        val expectedPath = if (directoryPath.endsWith('\\')) {
            directoryPath + entry.name
        } else {
            "$directoryPath\\${entry.name}"
        }
        return entry.path.equals(expectedPath, ignoreCase = true)
    }

    private fun isValidPcPath(path: String): Boolean {
        if (path.length !in 3..PhoneStorageProtocolBounds.MAX_PATH_LENGTH ||
            path[0].lowercaseChar() !in 'a'..'z' || path[1] != ':' || path[2] != '\\'
        ) return false
        if (path.withIndex().any { (index, char) ->
                char == '/' || char == '<' || char == '>' || char == '"' || char == '|' ||
                    char == '?' || char == '*' || char.code < 32 || (index > 1 && char == ':')
            }
        ) {
            return false
        }
        val segments = path.substring(3).split('\\')
        return segments.dropLastWhile { it.isEmpty() }.all { it.isNotEmpty() && it != "." && it != ".." }
    }

    private fun updateNavigationFlags() {
        _uiState.value = _uiState.value.copy(
            canGoBack = backStack.isNotEmpty(),
            canGoForward = forwardStack.isNotEmpty()
        )
    }
}
