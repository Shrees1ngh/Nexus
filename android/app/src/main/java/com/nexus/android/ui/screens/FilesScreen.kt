package com.nexus.android.ui.screens

import android.content.Intent
import android.net.Uri
import android.provider.OpenableColumns
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.transfers.FileTransferSnapshot
import com.nexus.android.transfers.TransferHistoryEntry
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusProgressBar
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.SelectedAndroidFile
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@OptIn(ExperimentalMaterial3Api::class)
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
    onAutoAcceptForActiveHostChanged: (Boolean) -> Unit = {},
    onClipboardSyncForActiveHostChanged: (Boolean) -> Unit = {},
    onClipboardAutoSendChanged: (Boolean) -> Unit = {},
    onClipboardAutoReceiveChanged: (Boolean) -> Unit = {},
    onSendClipboard: () -> Unit = {},
    onCopyReceivedClipboard: () -> Unit = {},
    onSaveClipboardImageToGallery: () -> Unit = {},
    onClipboardPausedChanged: (Boolean) -> Unit = {},
    onClipboardHistoryEnabledChanged: (Boolean) -> Unit = {},
    onCopyClipboardHistoryEntry: (com.nexus.android.clipboard.ClipboardHistoryEntry) -> Unit = {},
    onDeleteClipboardHistoryEntry: (String) -> Unit = {},
    onClearClipboardHistory: () -> Unit = {},
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    var showHistory by rememberSaveable { mutableStateOf(false) }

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

    Column(modifier.fillMaxSize().padding(horizontal = 20.dp)) {
        Text("Files", style = MaterialTheme.typography.headlineMedium, modifier = Modifier.padding(vertical = 16.dp))
        SecondaryTabRow(selectedTabIndex = if (showHistory) 1 else 0) {
            Tab(selected = !showHistory, onClick = { showHistory = false }, text = { Text("Transfers") })
            Tab(selected = showHistory, onClick = { showHistory = true }, text = { Text("History") })
        }
        if (showHistory) {
            LazyColumn(contentPadding = PaddingValues(vertical = 12.dp)) {
                if (state.transferHistory.isEmpty()) {
                    item {
                        NexusCard {
                            Text("No transfer history yet", style = MaterialTheme.typography.titleSmall)
                            Text(
                                "Files you send or receive will appear here.",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                    }
                } else {
                    item {
                        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                            TextButton(onClick = onClearTransferHistory) { Text("Clear history") }
                        }
                    }
                    items(state.transferHistory, key = { it.transferId }) { entry ->
                        Column(Modifier.padding(vertical = 10.dp)) {
                            TransferHistoryItemRow(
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
                        HorizontalDivider()
                    }
                }
            }
        } else {
            Column(
                Modifier.verticalScroll(rememberScrollState()).padding(vertical = 16.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                NexusCard {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text(
                            text = "Send files",
                            style = MaterialTheme.typography.titleMedium
                        )
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            OutlinedButton(
                                onClick = { folderPickerLauncher.launch(null) },
                                enabled = state.connectionState == ConnectionState.PairedReady,
                                modifier = Modifier.heightIn(min = 48.dp)
                            ) {
                                Text("Folder")
                            }
                            Button(
                                onClick = { filePickerLauncher.launch(arrayOf("*/*")) },
                                enabled = state.connectionState == ConnectionState.PairedReady,
                                modifier = Modifier.heightIn(min = 48.dp)
                            ) {
                                Text("Choose files")
                            }
                        }
                    }

                    // Per-device opt-in auto-accept (disabled by default)
                    if (state.activeHostDeviceId != null || state.selectedHostDeviceId != null) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "Auto-accept from ${state.activeHostName ?: "trusted host"}",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.weight(1f)
                            )
                            Switch(
                                checked = state.autoAcceptForActiveHost,
                                onCheckedChange = onAutoAcceptForActiveHostChanged
                            )
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "Universal Clipboard with ${state.activeHostName ?: "PC"}",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier
                                    .weight(1f)
                                    .padding(end = 12.dp)
                            )
                            Switch(
                                checked = state.clipboardSyncForActiveHost,
                                onCheckedChange = onClipboardSyncForActiveHostChanged
                            )
                        }
                        if (state.clipboardSyncForActiveHost) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(16.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Row(
                                    verticalAlignment = Alignment.CenterVertically,
                                    modifier = Modifier.weight(1f),
                                    horizontalArrangement = Arrangement.SpaceBetween
                                ) {
                                    Text("Auto-send", style = MaterialTheme.typography.labelMedium)
                                    Switch(
                                        checked = state.clipboardAutoSendForActiveHost,
                                        onCheckedChange = onClipboardAutoSendChanged
                                    )
                                }
                                Row(
                                    verticalAlignment = Alignment.CenterVertically,
                                    modifier = Modifier.weight(1f),
                                    horizontalArrangement = Arrangement.SpaceBetween
                                ) {
                                    Text("Auto-receive", style = MaterialTheme.typography.labelMedium)
                                    Switch(
                                        checked = state.clipboardAutoReceiveForActiveHost,
                                        onCheckedChange = onClipboardAutoReceiveChanged
                                    )
                                }
                            }
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            OutlinedButton(
                                onClick = onSendClipboard,
                                enabled = state.connectionState == ConnectionState.PairedReady && !state.isClipboardPaused,
                                modifier = Modifier.weight(1f)
                            ) {
                                Text("Send clip")
                            }
                            OutlinedButton(
                                onClick = { onClipboardPausedChanged(!state.isClipboardPaused) },
                                modifier = Modifier.weight(1f)
                            ) {
                                Text(if (state.isClipboardPaused) "Resume sync" else "Pause sync")
                            }
                        }
                        if (state.hasPendingReceivedClipboard || state.hasActiveClipboardImage) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                if (state.hasPendingReceivedClipboard) {
                                    Button(
                                        onClick = onCopyReceivedClipboard,
                                        modifier = Modifier.weight(1f)
                                    ) {
                                        Text("Copy received")
                                    }
                                }
                                if (state.hasActiveClipboardImage) {
                                    OutlinedButton(
                                        onClick = onSaveClipboardImageToGallery,
                                        modifier = Modifier.weight(1f)
                                    ) {
                                        Text("Save to Gallery")
                                    }
                                }
                            }
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "Encrypted clipboard history (off by default)",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.weight(1f).padding(end = 12.dp)
                            )
                            Switch(
                                checked = state.clipboardHistoryEnabled,
                                onCheckedChange = onClipboardHistoryEnabledChanged
                            )
                        }
                        if (state.clipboardHistoryEnabled && state.clipboardHistoryEntries.isNotEmpty()) {
                            Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text("Recent clips (${state.clipboardHistoryEntries.size}/50)", style = MaterialTheme.typography.labelMedium)
                                    TextButton(onClick = onClearClipboardHistory) { Text("Clear") }
                                }
                                state.clipboardHistoryEntries.take(5).forEach { entry ->
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Text(
                                            text = entry.text,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                            style = MaterialTheme.typography.bodySmall,
                                            modifier = Modifier.weight(1f).padding(end = 8.dp)
                                        )
                                        Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                                            if (entry.detectedKind != null && entry.detectedValue != null) {
                                                TextButton(onClick = {
                                                    val uri = when (entry.detectedKind) {
                                                        "url" -> android.net.Uri.parse(entry.detectedValue)
                                                        "email" -> android.net.Uri.parse("mailto:${entry.detectedValue}")
                                                        "phone" -> android.net.Uri.parse("tel:${entry.detectedValue}")
                                                        else -> null
                                                    }
                                                    if (uri != null) {
                                                        runCatching {
                                                            context.startActivity(android.content.Intent(android.content.Intent.ACTION_VIEW, uri))
                                                        }
                                                    }
                                                }) { Text(entry.detectedKind.uppercase()) }
                                            }
                                            TextButton(onClick = { onCopyClipboardHistoryEntry(entry) }) { Text("Copy") }
                                            TextButton(onClick = { onDeleteClipboardHistoryEntry(entry.id) }) { Text("Del") }
                                        }
                                    }
                                }
                            }
                        }
                        OutlinedButton(
                            onClick = {
                                if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.TIRAMISU) {
                                    val sbm = context.getSystemService(android.app.StatusBarManager::class.java)
                                    sbm?.requestAddTileService(
                                        android.content.ComponentName(
                                            context,
                                            com.nexus.android.clipboard.SendClipboardTileService::class.java
                                        ),
                                        "Send Clipboard",
                                        android.graphics.drawable.Icon.createWithResource(
                                            context,
                                            com.nexus.android.R.mipmap.ic_launcher
                                        ),
                                        context.mainExecutor
                                    ) { resultCode ->
                                        val msg = when (resultCode) {
                                            android.app.StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ADDED ->
                                                "Quick Settings tile added."
                                            android.app.StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ALREADY_ADDED ->
                                                "Send Clipboard tile is already in Quick Settings."
                                            else -> "Quick Settings tile request cancelled."
                                        }
                                        android.widget.Toast.makeText(context, msg, android.widget.Toast.LENGTH_SHORT).show()
                                    }
                                } else {
                                    android.widget.Toast.makeText(
                                        context,
                                        "Swipe down Quick Settings, tap Edit, and drag 'Send Clipboard' into your tiles.",
                                        android.widget.Toast.LENGTH_LONG
                                    ).show()
                                }
                            },
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Text("Add Send Clipboard tile")
                        }
                        state.clipboardAvailabilityText?.let { avail ->
                            Text(
                                text = avail,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        state.clipboardStatusText?.let { status ->
                            Text(
                                text = status,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                    }

                    // Selected files preview before sending batch
                    if (state.selectedFilesToSend.isNotEmpty()) {
                        val totalSelectedBytes = state.selectedFilesToSend.sumOf { it.sizeBytes }
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(
                                text = "Selected (${state.selectedFilesToSend.size} files • ${formatBytesForUi(totalSelectedBytes)})",
                                style = MaterialTheme.typography.labelLarge
                            )
                            state.selectedFilesToSend.forEach { file ->
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(
                                        text = "${file.fileName} (${formatBytesForUi(file.sizeBytes)})",
                                        style = MaterialTheme.typography.bodySmall,
                                        modifier = Modifier.weight(1f)
                                    )
                                    TextButton(onClick = { onRemoveSelectedFile(file.uriString) }) {
                                        Text("Remove")
                                    }
                                }
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                Button(
                                    onClick = { onSendSelectedFilesBatch() },
                                    enabled = state.connectionState == ConnectionState.PairedReady
                                ) {
                                    Text("Send Batch")
                                }
                                OutlinedButton(onClick = onClearSelectedFiles) {
                                    Text("Clear")
                                }
                            }
                        }
                    }

                    // Batch incoming banner
                    val pendingIncomingBatchId = state.fileTransfers
                        .firstOrNull {
                            it.direction == FileTransferDirection.WindowsToAndroid &&
                                it.state == FileTransferState.Offered &&
                                !it.batchId.isNullOrBlank()
                        }?.batchId
                    if (pendingIncomingBatchId != null) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Button(onClick = { onAcceptIncomingBatch(pendingIncomingBatchId) }) {
                                Text("Accept All")
                            }
                            OutlinedButton(onClick = { onRejectIncomingBatch(pendingIncomingBatchId) }) {
                                Text("Reject All")
                            }
                        }
                    }

                    // Aggregate batch progress + Cancel All
                    val hasActiveOrQueued = state.fileTransfers.any {
                        it.state == FileTransferState.Queued ||
                            it.state == FileTransferState.Offered ||
                            it.state == FileTransferState.Accepted ||
                            it.state == FileTransferState.Transferring ||
                            it.state == FileTransferState.Verifying
                    }
                    if (state.batchProgress.totalFiles > 0 && (state.batchProgress.totalFiles > 1 || hasActiveOrQueued)) {
                        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = "Batch: ${state.batchProgress.completedFiles}/${state.batchProgress.totalFiles} • " +
                                        "${formatBytesForUi(state.batchProgress.bytesTransferred)} / ${formatBytesForUi(state.batchProgress.totalBytes)}",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                                if (hasActiveOrQueued) {
                                    TextButton(onClick = onCancelAllTransfers) {
                                        Text("Cancel All")
                                    }
                                }
                            }
                            NexusProgressBar(progress = state.batchProgress.percent)
                        }
                    }

                    if (state.fileTransfers.isEmpty() && state.selectedFilesToSend.isEmpty()) {
                        Text(
                            text = if (state.connectionState == ConnectionState.PairedReady) {
                                "Choose files to send to ${state.activeHostName ?: "Windows"}, or accept incoming files here."
                            } else {
                                "Connect to your Windows PC to send or receive files."
                            },
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    } else {
                        state.fileTransfers.forEach { tx ->
                            FileTransferItemRow(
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
                }
            }
        }
    }
}

@Composable
private fun FileTransferItemRow(
    transfer: FileTransferSnapshot,
    onAccept: () -> Unit,
    onReject: () -> Unit,
    onPause: () -> Unit,
    onResume: () -> Unit,
    onCancel: () -> Unit,
    onRemove: () -> Unit,
    onRetry: () -> Unit
) {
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

    Column(
        modifier = Modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(4.dp)
    ) {
        Text(
            text = "${transfer.relativePath ?: transfer.fileName} (${formatBytesForUi(transfer.totalBytes)})",
            style = MaterialTheme.typography.bodyMedium
        )
        val queueLabel = if (transfer.totalInBatch > 1) " • #${transfer.queuePosition}/${transfer.totalInBatch}" else ""
        val speedLabel = if (transfer.speedBytesPerSec > 0L) " • ${formatBytesForUi(transfer.speedBytesPerSec)}/s" else ""
        val etaLabel = transfer.etaSeconds?.takeIf { it > 0 }?.let { " • ETA ${it}s" } ?: ""
        Text(
            text = "${if (transfer.direction == FileTransferDirection.AndroidToWindows) "Sending" else "Receiving"} • ${transfer.state.name}$queueLabel$speedLabel$etaLabel",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
        if (isActive || canResume || transfer.state == FileTransferState.Completed) {
            NexusProgressBar(progress = pct)
        }
        transfer.savedLocation?.let { loc ->
            Text(
                text = "Saved: $loc",
                style = MaterialTheme.typography.bodySmall,
                color = LocalNexusSemanticColors.current.success
            )
        }
        transfer.errorMessage?.let { err ->
            Text(
                text = err,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.error
            )
        }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            if (isIncomingOffer) {
                Button(onClick = onAccept, modifier = Modifier.heightIn(min = 40.dp)) { Text("Accept") }
                OutlinedButton(onClick = onReject, modifier = Modifier.heightIn(min = 40.dp)) { Text("Reject") }
            } else {
                if (canPause) {
                    OutlinedButton(onClick = onPause, modifier = Modifier.heightIn(min = 40.dp)) { Text("Pause") }
                }
                if (canResume) {
                    Button(onClick = onResume, modifier = Modifier.heightIn(min = 40.dp)) { Text("Resume") }
                }
                if (isActive) {
                    OutlinedButton(onClick = onCancel, modifier = Modifier.heightIn(min = 40.dp)) { Text("Cancel") }
                } else if (isQueued) {
                    OutlinedButton(onClick = onRemove, modifier = Modifier.heightIn(min = 40.dp)) { Text("Remove") }
                } else if (canRetry) {
                    OutlinedButton(onClick = onRetry, modifier = Modifier.heightIn(min = 40.dp)) { Text("Retry") }
                }
            }
        }
    }
}

@Composable
private fun TransferHistoryItemRow(
    entry: TransferHistoryEntry,
    onOpen: (String) -> Unit,
    onRetry: () -> Unit
) {
    val directionLabel = if (entry.direction == FileTransferDirection.AndroidToWindows) "Sent" else "Received"
    val canRetry = entry.finalStatus != FileTransferState.Completed && !entry.sourceUri.isNullOrBlank()
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = entry.fileName,
                style = MaterialTheme.typography.bodyLarge,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis
            )
            Text(
                text = "$directionLabel · ${entry.peerDeviceName} · ${formatBytesForUi(entry.fileSizeBytes)} · ${entry.finalStatus.name}",
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
        }
        Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
            entry.savedContentUri?.let { uriStr ->
                TextButton(onClick = { onOpen(uriStr) }) { Text("Open") }
            }
            if (canRetry) {
                TextButton(onClick = onRetry) { Text("Retry") }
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
