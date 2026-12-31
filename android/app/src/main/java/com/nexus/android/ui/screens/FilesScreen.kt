package com.nexus.android.ui.screens

import android.content.Intent
import android.net.Uri
import android.provider.OpenableColumns
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.ArrowForward
import androidx.compose.material.icons.filled.KeyboardArrowUp
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.transfers.FileTransferSnapshot
import com.nexus.android.transfers.TransferHistoryEntry
import com.nexus.android.ui.components.NexusCapabilityBanner
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusConfirmDialog
import com.nexus.android.ui.components.NexusEmptyState
import com.nexus.android.ui.components.FoldSendButton
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusProgressBar
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusSecondaryCard
import com.nexus.android.ui.components.NexusSegmentedControl
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.SelectedAndroidFile
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

private enum class FilesSection {
    TRANSFERS,
    PC_FILES,
    FOLDER_SYNC
}

@Composable
fun FilesScreen(
    state: NexusUiState,
    onAddSelectedFiles: (List<SelectedAndroidFile>) -> Unit = {},
    onRemoveSelectedFile: (String) -> Unit = {},
    onClearSelectedFiles: () -> Unit = {},
    onSendSelectedFilesBatch: () -> Int = { 0 },
    onAcceptFileTransfer: (String) -> Boolean = { false },
    onRejectFileTransfer: (String) -> Boolean = { false },
    onCancelFileTransfer: (String) -> Unit = {},
    onRemoveQueuedTransfer: (String) -> Boolean = { false },
    onRetryTransfer: (String) -> Boolean = { false },
    onPauseTransfer: (String) -> Boolean = { false },
    onResumeTransfer: (String) -> Boolean = { false },
    onEnqueueFolder: (String) -> Int = { 0 },
    onCancelAllTransfers: () -> Unit = {},
    onAcceptIncomingBatch: (String) -> Unit = {},
    onRejectIncomingBatch: (String) -> Unit = {},
    onClearTransferHistory: () -> Unit = {},
    onEnsurePcStorageLoaded: () -> Unit = {},
    onNavigatePcStorageTo: (String) -> Unit = {},
    onNavigatePcStorageBack: () -> Unit = {},
    onNavigatePcStorageForward: () -> Unit = {},
    onNavigatePcStorageUp: () -> Unit = {},
    onRefreshPcStorage: () -> Unit = {},
    onDownloadPcStoragePaths: (List<String>) -> Boolean = { false },
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var section by rememberSaveable { mutableStateOf(FilesSection.TRANSFERS) }
    var showConfirmClearHistory by rememberSaveable { mutableStateOf(false) }
    var dismissedTransferIds by rememberSaveable { mutableStateOf(emptyList<String>()) }

    val isConnected = state.connectionState == ConnectionState.PairedReady
    LaunchedEffect(section, state.connectionState, state.activeHostDeviceId) {
        if (section == FilesSection.PC_FILES && isConnected && state.peerSupportsPcStorage) onEnsurePcStorageLoaded()
    }

    if (showConfirmClearHistory) {
        NexusConfirmDialog(
            title = "Clear transfer history?",
            message = "This removes the transfer log from Nexus. Files already saved on your phone will not be deleted.",
            confirmLabel = "Clear history",
            isDestructive = true,
            onConfirm = {
                showConfirmClearHistory = false
                onClearTransferHistory()
            },
            onDismiss = { showConfirmClearHistory = false }
        )
    }

    val folderPickerLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.OpenDocumentTree()
    ) { treeUri ->
        treeUri?.let { onEnqueueFolder(it.toString()) }
    }

    val filePickerLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isNotEmpty()) {
            val selected = uris.map { uri ->
                runCatching {
                    context.contentResolver.takePersistableUriPermission(
                        uri,
                        Intent.FLAG_GRANT_READ_URI_PERMISSION
                    )
                }
                var name = uri.lastPathSegment ?: "file"
                var size = 0L
                runCatching {
                    context.contentResolver.query(
                        uri,
                        arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE),
                        null,
                        null,
                        null
                    )?.use { cursor ->
                        if (cursor.moveToFirst()) {
                            val nameIdx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                            val sizeIdx = cursor.getColumnIndex(OpenableColumns.SIZE)
                            if (nameIdx >= 0 && !cursor.isNull(nameIdx)) name = cursor.getString(nameIdx)
                            if (sizeIdx >= 0 && !cursor.isNull(sizeIdx)) size = cursor.getLong(sizeIdx)
                        }
                    }
                }
                SelectedAndroidFile(uriString = uri.toString(), fileName = name, sizeBytes = size)
            }
            onAddSelectedFiles(selected)
        }
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = "Files",
                style = MaterialTheme.typography.headlineMedium,
                color = semantic.textPrimary,
                modifier = Modifier.semantics { heading() }
            )
            NexusStatusIndicator(
                label = if (isConnected) (state.activeHostName ?: "Connected") else "PC offline",
                color = if (isConnected) semantic.success else semantic.offline
            )
        }

        NexusSegmentedControl(
            options = listOf(
                FilesSection.TRANSFERS to "Transfers",
                FilesSection.PC_FILES to "PC files",
                FilesSection.FOLDER_SYNC to "Folder sync"
            ),
            selected = section,
            onSelected = { section = it }
        )

        when (section) {
            FilesSection.PC_FILES -> {
                PcFilesBrowser(
                    state = state.pcStorageState,
                    isConnected = isConnected,
                    supportsPcStorage = state.peerSupportsPcStorage,
                    onNavigateTo = onNavigatePcStorageTo,
                    onNavigateBack = onNavigatePcStorageBack,
                    onNavigateForward = onNavigatePcStorageForward,
                    onNavigateUp = onNavigatePcStorageUp,
                    onRefresh = onRefreshPcStorage,
                    onDownload = onDownloadPcStoragePaths
                )
            }
            FilesSection.FOLDER_SYNC -> {
                NexusCard {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        Box(
                            modifier = Modifier
                                .size(42.dp)
                                .clip(RoundedCornerShape(10.dp))
                                .background(semantic.secondarySurface),
                            contentAlignment = Alignment.Center
                        ) {
                            Icon(
                                imageVector = NexusIcons.Sync,
                                contentDescription = null,
                                tint = semantic.accent,
                                modifier = Modifier.size(20.dp)
                            )
                        }
                        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(
                                text = "Managed from Windows PC",
                                style = MaterialTheme.typography.titleMedium,
                                color = semantic.textPrimary
                            )
                            Text(
                                text = "Set up PC ↔ Phone pairs in Nexus Desktop → Files → Folder sync.",
                                style = MaterialTheme.typography.bodySmall,
                                color = semantic.textSecondary
                            )
                        }
                    }
                    NexusPrimaryButton(
                        text = if (isConnected) "Send a folder now" else "PC offline",
                        icon = NexusIcons.FolderOpen,
                        enabled = isConnected,
                        onClick = { folderPickerLauncher.launch(null) },
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            }
            FilesSection.TRANSFERS -> {
                LazyColumn(
                    modifier = Modifier.fillMaxSize(),
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    // Compact Send bar
                    item {
                        NexusCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                NexusPrimaryButton(
                                    text = "Send files",
                                    icon = NexusIcons.Upload,
                                    enabled = isConnected,
                                    onClick = { filePickerLauncher.launch(arrayOf("*/*")) },
                                    modifier = Modifier.weight(1f)
                                )
                                NexusSecondaryButton(
                                    text = "Folder",
                                    icon = NexusIcons.FolderOpen,
                                    enabled = isConnected,
                                    onClick = { folderPickerLauncher.launch(null) }
                                )
                            }
                            if (!isConnected) {
                                Text(
                                    text = "Connect to your PC to send or receive files.",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = semantic.textMuted
                                )
                            }
                        }
                    }

                    // Selected files staged for batch send
                    if (state.selectedFilesToSend.isNotEmpty()) {
                        item {
                            val totalSelectedBytes = state.selectedFilesToSend.sumOf { it.sizeBytes }
                            NexusCard {
                                Text(
                                    text = "Ready to send (${state.selectedFilesToSend.size} • ${formatBytesForUi(totalSelectedBytes)})",
                                    style = MaterialTheme.typography.titleSmall,
                                    color = semantic.textPrimary
                                )
                                state.selectedFilesToSend.forEachIndexed { index, file ->
                                    if (index > 0) {
                                        HorizontalDivider(color = semantic.cardBorder)
                                    }
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Row(
                                            modifier = Modifier.weight(1f),
                                            verticalAlignment = Alignment.CenterVertically,
                                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                                        ) {
                                            FileTypeIconBox(fileName = file.fileName)
                                            Column(modifier = Modifier.weight(1f)) {
                                                Text(
                                                    text = file.fileName,
                                                    style = MaterialTheme.typography.bodyMedium,
                                                    color = semantic.textPrimary,
                                                    maxLines = 1,
                                                    overflow = TextOverflow.Ellipsis
                                                )
                                                Text(
                                                    text = formatBytesForUi(file.sizeBytes),
                                                    style = MaterialTheme.typography.bodySmall,
                                                    color = semantic.textMuted
                                                )
                                            }
                                        }
                                        TextButton(onClick = { onRemoveSelectedFile(file.uriString) }) {
                                            Text("Remove", color = semantic.textSecondary)
                                        }
                                    }
                                }
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                                ) {
                                    FoldSendButton(
                                        label = "Send batch",
                                        enabled = isConnected,
                                        onSend = {
                                            if (!isConnected) throw IllegalStateException("Not connected")
                                        },
                                        onSuccess = { onSendSelectedFilesBatch() },
                                        modifier = Modifier.weight(1f)
                                    )
                                    NexusSecondaryButton(
                                        text = "Clear",
                                        onClick = onClearSelectedFiles
                                    )
                                }
                            }
                        }
                    }

                    // Pending incoming batch prompt
                    val pendingIncomingBatchId = state.fileTransfers
                        .firstOrNull {
                            it.direction == FileTransferDirection.WindowsToAndroid &&
                                it.state == FileTransferState.Offered &&
                                !it.batchId.isNullOrBlank()
                        }?.batchId
                    if (pendingIncomingBatchId != null) {
                        item {
                            NexusCard {
                                Text(
                                    text = "Incoming file batch",
                                    style = MaterialTheme.typography.titleSmall,
                                    color = semantic.accent
                                )
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                                ) {
                                    NexusPrimaryButton(
                                        text = "Accept all",
                                        onClick = { onAcceptIncomingBatch(pendingIncomingBatchId) },
                                        modifier = Modifier.weight(1f)
                                    )
                                    NexusSecondaryButton(
                                        text = "Reject all",
                                        onClick = { onRejectIncomingBatch(pendingIncomingBatchId) },
                                        isDanger = true
                                    )
                                }
                            }
                        }
                    }

                    // Aggregate batch progress
                    val hasActiveOrQueued = state.fileTransfers.any {
                        it.state == FileTransferState.Queued ||
                            it.state == FileTransferState.Offered ||
                            it.state == FileTransferState.Accepted ||
                            it.state == FileTransferState.Transferring ||
                            it.state == FileTransferState.Verifying
                    }
                    if (state.batchProgress.totalFiles > 0 && (state.batchProgress.totalFiles > 1 || hasActiveOrQueued)) {
                        item {
                            NexusSecondaryCard {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(
                                        text = "Batch ${state.batchProgress.completedFiles}/${state.batchProgress.totalFiles} · ${formatBytesForUi(state.batchProgress.bytesTransferred)} / ${formatBytesForUi(state.batchProgress.totalBytes)}",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = semantic.textSecondary
                                    )
                                    if (hasActiveOrQueued) {
                                        TextButton(onClick = onCancelAllTransfers) {
                                            Text("Cancel all", color = semantic.danger)
                                        }
                                    }
                                }
                                NexusProgressBar(progress = state.batchProgress.percent)
                            }
                        }
                    }

                    // Active & queued transfers
                    val terminalStates = setOf(
                        FileTransferState.Completed,
                        FileTransferState.Failed,
                        FileTransferState.Cancelled,
                        FileTransferState.Rejected
                    )
                    val visibleTransfers = state.fileTransfers.filterNot {
                        it.state in terminalStates && it.transferId in dismissedTransferIds
                    }
                    val clearableIds = visibleTransfers.filter { it.state in terminalStates }.map { it.transferId }
                    if (visibleTransfers.isNotEmpty()) {
                        item {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = "Active transfers",
                                    style = MaterialTheme.typography.titleMedium,
                                    color = semantic.textPrimary
                                )
                                if (clearableIds.isNotEmpty()) {
                                    TextButton(onClick = {
                                        dismissedTransferIds = (dismissedTransferIds + clearableIds).distinct()
                                    }) {
                                        Text("Clear", color = semantic.textSecondary)
                                    }
                                }
                            }
                        }
                        items(visibleTransfers, key = { it.transferId }) { tx ->
                            FileTransferItemCard(
                                transfer = tx,
                                onAccept = { onAcceptFileTransfer(tx.transferId) },
                                onReject = { onRejectFileTransfer(tx.transferId) },
                                onPause = { onPauseTransfer(tx.transferId) },
                                onResume = { onResumeTransfer(tx.transferId) },
                                onCancel = { onCancelFileTransfer(tx.transferId) },
                                onRemove = { onRemoveQueuedTransfer(tx.transferId) },
                                onRetry = { onRetryTransfer(tx.transferId) }
                            )
                        }
                    }

                    // Transfer history
                    item {
                        Row(
                            modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "Transfer history",
                                style = MaterialTheme.typography.titleMedium,
                                color = semantic.textPrimary
                            )
                            if (state.transferHistory.isNotEmpty()) {
                                TextButton(onClick = { showConfirmClearHistory = true }) {
                                    Text("Clear history", color = semantic.textSecondary)
                                }
                            }
                        }
                    }

                    if (state.transferHistory.isEmpty()) {
                        item {
                            NexusSecondaryCard {
                                Text(
                                    text = "No transfer history yet",
                                    style = MaterialTheme.typography.titleSmall,
                                    color = semantic.textPrimary
                                )
                                Text(
                                    text = "Files you send or receive will appear here.",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = semantic.textSecondary
                                )
                            }
                        }
                    } else {
                        items(state.transferHistory, key = { it.transferId }) { entry ->
                            TransferHistoryItemCard(
                                entry = entry,
                                onOpen = { uri ->
                                    runCatching {
                                        context.startActivity(Intent(Intent.ACTION_VIEW).apply {
                                            setDataAndType(Uri.parse(uri), entry.mimeType ?: "*/*")
                                            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                                        })
                                    }
                                },
                                onRetry = { onRetryTransfer(entry.transferId) }
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun PcFilesBrowser(
    state: com.nexus.android.pcstorage.PcStorageUiState,
    isConnected: Boolean,
    supportsPcStorage: Boolean,
    onNavigateTo: (String) -> Unit,
    onNavigateBack: () -> Unit,
    onNavigateForward: () -> Unit,
    onNavigateUp: () -> Unit,
    onRefresh: () -> Unit,
    onDownload: (List<String>) -> Boolean
) {
    val semantic = LocalNexusSemanticColors.current
    val selectedPaths = remember(state.peerId, state.currentPath, state.errorMessage) { mutableStateOf(emptySet<String>()) }

    if (!isConnected) {
        NexusEmptyState(
            icon = NexusIcons.FolderOpen,
            title = "PC offline",
            subtitle = "Connect to your Windows PC to browse shared folders and download files."
        )
        return
    }

    if (!supportsPcStorage) {
        NexusEmptyState(
            icon = NexusIcons.FolderOpen,
            title = "Update Nexus Desktop",
            subtitle = "Install the latest Nexus app on Windows to browse PC storage."
        )
        return
    }

    Column(
        modifier = Modifier.fillMaxSize(),
        verticalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        NexusCard {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(2.dp)
            ) {
                IconButton(onClick = onNavigateBack, enabled = state.canGoBack) {
                    Icon(
                        imageVector = Icons.AutoMirrored.Filled.ArrowBack,
                        contentDescription = "Back",
                        tint = if (state.canGoBack) semantic.textPrimary else semantic.textMuted,
                        modifier = Modifier.size(20.dp)
                    )
                }
                IconButton(onClick = onNavigateForward, enabled = state.canGoForward) {
                    Icon(
                        imageVector = Icons.AutoMirrored.Filled.ArrowForward,
                        contentDescription = "Forward",
                        tint = if (state.canGoForward) semantic.textPrimary else semantic.textMuted,
                        modifier = Modifier.size(20.dp)
                    )
                }
                IconButton(onClick = onNavigateUp, enabled = state.parentPath != null) {
                    Icon(
                        imageVector = Icons.Default.KeyboardArrowUp,
                        contentDescription = "Up",
                        tint = if (state.parentPath != null) semantic.textPrimary else semantic.textMuted,
                        modifier = Modifier.size(20.dp)
                    )
                }
                Box(
                    modifier = Modifier
                        .weight(1f)
                        .clip(RoundedCornerShape(8.dp))
                        .background(semantic.secondarySurface)
                        .padding(horizontal = 10.dp, vertical = 7.dp)
                ) {
                    Text(
                        text = if (state.currentPath.startsWith("Z:\\") && state.currentPath.length >= 35)
                            "Shared folder" + state.currentPath.drop(35)
                        else state.currentPath.ifBlank { "This PC" },
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textPrimary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
                IconButton(onClick = onRefresh, enabled = !state.isLoading) {
                    Icon(
                        imageVector = Icons.Default.Refresh,
                        contentDescription = "Refresh",
                        tint = if (!state.isLoading) semantic.accent else semantic.textMuted,
                        modifier = Modifier.size(20.dp)
                    )
                }
            }
            state.errorMessage?.let { message ->
                Text(message, style = MaterialTheme.typography.bodySmall, color = semantic.danger)
            }
            if (state.isLoading) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    CircularProgressIndicator(
                        modifier = Modifier.size(16.dp),
                        color = semantic.accent,
                        strokeWidth = 2.dp
                    )
                    Text("Loading…", style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)
                }
            }
            if (selectedPaths.value.isNotEmpty()) {
                NexusPrimaryButton(
                    text = "Download (${selectedPaths.value.size})",
                    icon = NexusIcons.Download,
                    enabled = true,
                    onClick = {
                        if (onDownload(selectedPaths.value.toList())) selectedPaths.value = emptySet()
                    },
                    modifier = Modifier.fillMaxWidth()
                )
            }
        }

        if (!state.isLoading && state.entries.isEmpty() && state.errorMessage == null) {
            NexusEmptyState(
                icon = NexusIcons.FolderOpen,
                title = if (state.currentPath.isEmpty()) "No folders have been shared." else "Empty folder",
                subtitle = "No files or folders here."
            )
        } else {
            LazyColumn(
                modifier = Modifier.weight(1f),
                verticalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                items(state.entries, key = { it.path }) { entry ->
                    val isSelected = entry.path in selectedPaths.value
                    NexusSecondaryCard(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable {
                                if (entry.isDirectory) {
                                    onNavigateTo(entry.path)
                                } else {
                                    selectedPaths.value = if (isSelected) {
                                        selectedPaths.value - entry.path
                                    } else {
                                        selectedPaths.value + entry.path
                                    }
                                }
                            }
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            Checkbox(
                                checked = isSelected,
                                onCheckedChange = { checked ->
                                    selectedPaths.value = if (checked) {
                                        selectedPaths.value + entry.path
                                    } else {
                                        selectedPaths.value - entry.path
                                    }
                                },
                                enabled = isConnected
                            )
                            if (entry.isDirectory) {
                                Icon(
                                    imageVector = NexusIcons.FolderOpen,
                                    contentDescription = "Folder",
                                    tint = semantic.accent,
                                    modifier = Modifier.size(24.dp)
                                )
                            } else {
                                FileTypeIconBox(fileName = entry.name)
                            }
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = entry.name,
                                    style = MaterialTheme.typography.bodyMedium,
                                    color = semantic.textPrimary,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                Text(
                                    text = if (entry.isDirectory) "Folder" else {
                                        val type = entry.mimeType
                                            ?: entry.name.substringAfterLast('.', "").takeIf { it.isNotBlank() }?.uppercase()?.let { "$it file" }
                                            ?: "File"
                                        "$type · ${formatBytesForUi(entry.sizeBytes)}"
                                    },
                                    style = MaterialTheme.typography.bodySmall,
                                    color = semantic.textSecondary
                                )
                            }
                            if (entry.isDirectory) {
                                TextButton(onClick = { onNavigateTo(entry.path) }, enabled = isConnected) {
                                    Text("Open")
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun FileTypeIconBox(fileName: String) {
    val semantic = LocalNexusSemanticColors.current
    val lower = fileName.lowercase()
    val icon: ImageVector = when {
        lower.endsWith(".png") || lower.endsWith(".jpg") || lower.endsWith(".jpeg") ||
            lower.endsWith(".webp") || lower.endsWith(".gif") -> NexusIcons.Image
        else -> NexusIcons.FileGeneric
    }
    Box(
        modifier = Modifier
            .size(36.dp)
            .clip(RoundedCornerShape(NexusTokens.ButtonCornerRadius))
            .background(semantic.deviceSurface),
        contentAlignment = Alignment.Center
    ) {
        Icon(
            imageVector = icon,
            contentDescription = null,
            tint = semantic.textPrimary,
            modifier = Modifier.size(18.dp)
        )
    }
}

@Composable
private fun FileTransferItemCard(
    transfer: FileTransferSnapshot,
    onAccept: () -> Unit,
    onReject: () -> Unit,
    onPause: () -> Unit,
    onResume: () -> Unit,
    onCancel: () -> Unit,
    onRemove: () -> Unit,
    onRetry: () -> Unit
) {
    val semantic = LocalNexusSemanticColors.current
    val pct = if (transfer.totalBytes > 0L) {
        (transfer.bytesTransferred.toFloat() / transfer.totalBytes.toFloat()).coerceIn(0f, 1f)
    } else if (transfer.state == FileTransferState.Completed) 1f else 0f

    val isIncomingOffer = transfer.direction == FileTransferDirection.WindowsToAndroid &&
        transfer.state == FileTransferState.Offered
    val isQueued = transfer.state == FileTransferState.Queued
    val isActive = transfer.state == FileTransferState.Offered ||
        transfer.state == FileTransferState.Accepted ||
        transfer.state == FileTransferState.Transferring ||
        transfer.state == FileTransferState.Verifying
    val canPause = transfer.state == FileTransferState.Queued ||
        transfer.state == FileTransferState.Offered ||
        transfer.state == FileTransferState.Accepted ||
        transfer.state == FileTransferState.Transferring
    val canResume = transfer.direction == FileTransferDirection.AndroidToWindows &&
        (transfer.state == FileTransferState.Paused ||
            transfer.state == FileTransferState.Disconnected ||
            transfer.state == FileTransferState.Interrupted ||
            transfer.state == FileTransferState.Recovering)
    val canRetry = (transfer.state == FileTransferState.Failed ||
        transfer.state == FileTransferState.Rejected ||
        transfer.state == FileTransferState.Cancelled) && transfer.sourceUri != null

    val queueLabel = if (transfer.totalInBatch > 1) " · #${transfer.queuePosition}/${transfer.totalInBatch}" else ""
    val speedLabel = if (transfer.speedBytesPerSec > 0L) " · ${formatBytesForUi(transfer.speedBytesPerSec)}/s" else ""
    val etaLabel = transfer.etaSeconds?.takeIf { it > 0 }?.let { " · ${it}s left" } ?: ""
    val dirLabel = if (transfer.direction == FileTransferDirection.AndroidToWindows) "Sending" else "Receiving"

    NexusCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            FileTypeIconBox(fileName = transfer.fileName)
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(
                    text = transfer.relativePath ?: transfer.fileName,
                    style = MaterialTheme.typography.titleSmall,
                    color = semantic.textPrimary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = "$dirLabel · ${formatBytesForUi(transfer.totalBytes)} · ${transfer.state.name}$queueLabel$speedLabel$etaLabel",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }

        if (isActive || canResume || transfer.state == FileTransferState.Completed) {
            NexusProgressBar(progress = pct)
        }

        transfer.savedLocation?.let { loc ->
            Text(
                text = "Saved: $loc",
                style = MaterialTheme.typography.bodySmall,
                color = semantic.success
            )
        }
        transfer.errorMessage?.let { err ->
            Text(
                text = err,
                style = MaterialTheme.typography.bodySmall,
                color = semantic.danger
            )
        }

        if (isIncomingOffer || canPause || canResume || isActive || isQueued || canRetry) {
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                if (isIncomingOffer) {
                    NexusPrimaryButton(text = "Accept", onClick = onAccept, modifier = Modifier.weight(1f))
                    NexusSecondaryButton(text = "Reject", onClick = onReject, isDanger = true)
                } else {
                    if (canPause) {
                        NexusSecondaryButton(text = "Pause", onClick = onPause)
                    }
                    if (canResume) {
                        NexusPrimaryButton(text = "Resume", onClick = onResume)
                    }
                    if (isActive) {
                        NexusSecondaryButton(text = "Cancel", onClick = onCancel, isDanger = true)
                    } else if (isQueued) {
                        NexusSecondaryButton(text = "Remove", onClick = onRemove)
                    } else if (canRetry) {
                        NexusSecondaryButton(text = "Retry", onClick = onRetry)
                    }
                }
            }
        }
    }
}

@Composable
private fun TransferHistoryItemCard(
    entry: TransferHistoryEntry,
    onOpen: (String) -> Unit,
    onRetry: () -> Unit
) {
    val semantic = LocalNexusSemanticColors.current
    val directionLabel = if (entry.direction == FileTransferDirection.AndroidToWindows) "Sent" else "Received"
    val canRetry = entry.finalStatus != FileTransferState.Completed && !entry.sourceUri.isNullOrBlank()

    NexusSecondaryCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            FileTypeIconBox(fileName = entry.fileName)
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(
                    text = entry.fileName,
                    style = MaterialTheme.typography.bodyMedium,
                    color = semantic.textPrimary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = "$directionLabel · ${entry.peerDeviceName} · ${formatBytesForUi(entry.fileSizeBytes)} · ${entry.finalStatus.name}",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                entry.savedContentUri?.let { uriStr ->
                    TextButton(onClick = { onOpen(uriStr) }) {
                        Text("Open", color = semantic.accent)
                    }
                }
                if (canRetry) {
                    TextButton(onClick = onRetry) {
                        Text("Retry", color = semantic.accent)
                    }
                }
            }
        }
    }
}

private fun formatBytesForUi(bytes: Long): String {
    if (bytes < 1024L) return "$bytes B"
    if (bytes < 1024L * 1024L) return "%.1f KB".format(bytes / 1024.0)
    if (bytes < 1024L * 1024L * 1024L) return "%.1f MB".format(bytes / (1024.0 * 1024.0))
    return "%.2f GB".format(bytes / (1024.0 * 1024.0 * 1024.0))
}
