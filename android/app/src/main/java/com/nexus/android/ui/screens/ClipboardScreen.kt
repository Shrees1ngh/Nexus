package com.nexus.android.ui.screens

import android.app.StatusBarManager
import android.content.ComponentName
import android.content.Intent
import android.graphics.drawable.Icon
import android.net.Uri
import android.os.Build
import android.widget.Toast
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.nexus.android.R
import com.nexus.android.clipboard.ClipboardHistoryEntry
import com.nexus.android.clipboard.SendClipboardTileService
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.ui.components.NexusCapabilityBanner
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusConfirmDialog
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusSecondaryCard
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

@Composable
fun ClipboardScreen(
    state: NexusUiState,
    onSendClipboard: () -> Unit,
    onCopyReceivedClipboard: () -> Unit,
    onSaveClipboardImageToGallery: () -> Unit,
    onClipboardPausedChanged: (Boolean) -> Unit,
    onCopyClipboardHistoryEntry: (ClipboardHistoryEntry) -> Unit,
    onDeleteClipboardHistoryEntry: (String) -> Unit,
    onClearClipboardHistory: () -> Unit,
    onOpenSettings: () -> Unit,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var showConfirmClear by rememberSaveable { mutableStateOf(false) }

    val isConnected = state.connectionState == ConnectionState.PairedReady
    val statusLabel = when {
        !isConnected -> "PC offline"
        !state.peerSupportsClipboard -> "Unsupported by PC"
        state.isClipboardPaused -> "Paused"
        state.clipboardSyncForActiveHost -> "Sync active"
        else -> "Manual mode"
    }
    val statusColor = when {
        !isConnected -> semantic.offline
        !state.peerSupportsClipboard -> semantic.warning
        state.isClipboardPaused -> semantic.warning
        state.clipboardSyncForActiveHost -> semantic.success
        else -> semantic.accent
    }

    if (showConfirmClear) {
        NexusConfirmDialog(
            title = "Clear clipboard history?",
            message = "This removes all ${state.clipboardHistoryEntries.size} saved clipboard entries from encrypted local storage.",
            confirmLabel = "Clear history",
            isDestructive = true,
            onConfirm = {
                showConfirmClear = false
                onClearClipboardHistory()
            },
            onDismiss = { showConfirmClear = false }
        )
    }

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "Clipboard",
                    style = MaterialTheme.typography.headlineMedium,
                    color = semantic.textPrimary,
                    modifier = Modifier.semantics { heading() }
                )
                NexusStatusIndicator(label = statusLabel, color = statusColor)
            }
        }

        // Primary Clipboard Controls Card
        item {
            NexusCard {
                Text(
                    text = "Share clipboard with ${state.activeHostName ?: "Windows PC"}",
                    style = MaterialTheme.typography.titleMedium,
                    color = semantic.textPrimary
                )
                Text(
                    text = state.clipboardAvailabilityText
                        ?: "Send text, links, and images directly over your encrypted local link.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary
                )
                state.clipboardStatusText?.let { status ->
                    Text(
                        text = status,
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.accent
                    )
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    NexusPrimaryButton(
                        text = "Send clipboard",
                        icon = NexusIcons.Send,
                        enabled = isConnected && !state.isClipboardPaused,
                        onClick = onSendClipboard,
                        modifier = Modifier.weight(1f)
                    )
                    NexusSecondaryButton(
                        text = if (state.isClipboardPaused) "Resume" else "Pause",
                        icon = if (state.isClipboardPaused) NexusIcons.Play else NexusIcons.Pause,
                        onClick = { onClipboardPausedChanged(!state.isClipboardPaused) }
                    )
                }

                if (state.hasPendingReceivedClipboard || state.hasActiveClipboardImage) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        if (state.hasPendingReceivedClipboard) {
                            NexusPrimaryButton(
                                text = "Copy received",
                                icon = NexusIcons.Clipboard,
                                onClick = onCopyReceivedClipboard,
                                modifier = Modifier.weight(1f)
                            )
                        }
                        if (state.hasActiveClipboardImage) {
                            NexusSecondaryButton(
                                text = "Save to gallery",
                                icon = NexusIcons.Image,
                                onClick = onSaveClipboardImageToGallery,
                                modifier = Modifier.weight(1f)
                            )
                        }
                    }
                }
            }
        }

        // Supported workflows & Quick Settings tile
        item {
            NexusCard {
                Text(
                    text = "Quick access & privacy",
                    style = MaterialTheme.typography.titleSmall,
                    color = semantic.textPrimary
                )
                Text(
                    text = "Supported: text, links, images, and files. Android 10+ allows automatic send while Nexus is in focus; use the Quick Settings tile or text-selection menu anytime.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    NexusSecondaryButton(
                        text = "Add Quick Tile",
                        onClick = {
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                                val sbm = context.getSystemService(StatusBarManager::class.java)
                                sbm?.requestAddTileService(
                                    ComponentName(context, SendClipboardTileService::class.java),
                                    "Send Clipboard",
                                    Icon.createWithResource(context, R.mipmap.ic_launcher),
                                    context.mainExecutor
                                ) { resultCode ->
                                    val msg = when (resultCode) {
                                        StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ADDED ->
                                            "Quick Settings tile added."
                                        StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ALREADY_ADDED ->
                                            "Send Clipboard tile is already in Quick Settings."
                                        else -> "Quick Settings tile request cancelled."
                                    }
                                    Toast.makeText(context, msg, Toast.LENGTH_SHORT).show()
                                }
                            } else {
                                Toast.makeText(
                                    context,
                                    "Swipe down Quick Settings, tap Edit, and add 'Send Clipboard'.",
                                    Toast.LENGTH_LONG
                                ).show()
                            }
                        },
                        modifier = Modifier.weight(1f)
                    )
                    NexusSecondaryButton(
                        text = "Sync settings",
                        icon = NexusIcons.Settings,
                        onClick = onOpenSettings
                    )
                }
            }
        }

        // Clipboard History
        item {
            Row(
                modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = if (state.clipboardHistoryEnabled) {
                        "Clipboard history (${state.clipboardHistoryEntries.size}/50)"
                    } else {
                        "Clipboard history"
                    },
                    style = MaterialTheme.typography.titleMedium,
                    color = semantic.textPrimary
                )
                if (state.clipboardHistoryEnabled && state.clipboardHistoryEntries.isNotEmpty()) {
                    TextButton(onClick = { showConfirmClear = true }) {
                        Text("Clear", color = semantic.textSecondary)
                    }
                }
            }
        }

        if (!state.clipboardHistoryEnabled) {
            item {
                NexusCapabilityBanner(
                    title = "Clipboard history is off",
                    detail = "Encrypted clipboard history is disabled by default. Enable it under Settings > Storage & Privacy.",
                    actionLabel = "Settings",
                    onAction = onOpenSettings
                )
            }
        } else if (state.clipboardHistoryEntries.isEmpty()) {
            item {
                NexusSecondaryCard {
                    Text(
                        text = "No recent clips",
                        style = MaterialTheme.typography.titleSmall,
                        color = semantic.textPrimary
                    )
                    Text(
                        text = "Clips you send or receive while history is enabled will appear here.",
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textSecondary
                    )
                }
            }
        } else {
            items(state.clipboardHistoryEntries, key = { it.id }) { entry ->
                NexusSecondaryCard {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text(
                            text = entry.text,
                            style = MaterialTheme.typography.bodyMedium,
                            color = semantic.textPrimary,
                            maxLines = 2,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f).padding(end = 8.dp)
                        )
                        Row(horizontalArrangement = Arrangement.spacedBy(2.dp)) {
                            if (entry.detectedKind != null && entry.detectedValue != null) {
                                TextButton(onClick = {
                                    val uri = when (entry.detectedKind) {
                                        "url" -> Uri.parse(entry.detectedValue)
                                        "email" -> Uri.parse("mailto:${entry.detectedValue}")
                                        "phone" -> Uri.parse("tel:${entry.detectedValue}")
                                        else -> null
                                    }
                                    if (uri != null) {
                                        runCatching {
                                            context.startActivity(Intent(Intent.ACTION_VIEW, uri))
                                        }
                                    }
                                }) {
                                    Text(entry.detectedKind.uppercase(), color = semantic.accent)
                                }
                            }
                            TextButton(onClick = { onCopyClipboardHistoryEntry(entry) }) {
                                Text("Copy", color = semantic.accent)
                            }
                            TextButton(onClick = { onDeleteClipboardHistoryEntry(entry.id) }) {
                                Text("Delete", color = semantic.textSecondary)
                            }
                        }
                    }
                }
            }
        }
    }
}
