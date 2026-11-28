package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

@Composable
fun DiagnosticsScreen(
    state: NexusUiState,
    onSendPing: () -> Unit,
    onSendMessage: (String) -> Boolean,
    onClearLogs: () -> Unit,
    onBuildExport: () -> String,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val clipboard = LocalClipboardManager.current
    var messageInput by remember { mutableStateOf("") }
    var copiedNotice by remember { mutableStateOf(false) }
    val isReady = state.connectionState == ConnectionState.PairedReady

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .imePadding()
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            NexusCard {
                Text("Session Telemetry", style = MaterialTheme.typography.titleMedium)
                Text("State: ${state.connectionState}", style = MaterialTheme.typography.bodySmall)
                Text(
                    "Active Host: ${state.activeHostName ?: "None"}",
                    style = MaterialTheme.typography.bodySmall
                )
                Text(
                    "Endpoint: ${state.activeEndpoint ?: "None"}",
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace
                )
                Text(
                    "Measured Ping RTT: ${state.lastRttMs?.let { "$it ms" } ?: "Not measured"}",
                    style = MaterialTheme.typography.bodySmall,
                    color = if (state.lastRttMs != null) semantic.success else MaterialTheme.colorScheme.onSurfaceVariant
                )
                OutlinedButton(
                    enabled = isReady,
                    onClick = onSendPing,
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Text("Send Ping")
                }
            }
        }

        item {
            NexusCard {
                Text("Diagnostic Messaging", style = MaterialTheme.typography.titleMedium)
                Text(
                    "Verify bidirectional encrypted message delivery with Nexus Desktop.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    OutlinedTextField(
                        value = messageInput,
                        onValueChange = { messageInput = it },
                        enabled = isReady,
                        label = { Text("Diagnostic Message") },
                        modifier = Modifier.weight(1f),
                        maxLines = 2
                    )
                    Button(
                        enabled = isReady && messageInput.isNotBlank(),
                        onClick = {
                            if (onSendMessage(messageInput)) {
                                messageInput = ""
                            }
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Send")
                    }
                }
                state.diagnosticMessages.takeLast(6).forEach { msg ->
                    Text(
                        text = "[${msg.deliveryLabel}] ${msg.sender}: ${msg.text}",
                        style = MaterialTheme.typography.bodySmall,
                        color = if (msg.isIncoming) semantic.success else MaterialTheme.colorScheme.onSurface
                    )
                }
            }
        }

        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "Sanitized Event Log (${state.diagnosticLogs.size})",
                    style = MaterialTheme.typography.titleMedium
                )
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(
                        onClick = {
                            clipboard.setText(AnnotatedString(onBuildExport()))
                            copiedNotice = true
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text(if (copiedNotice) "Copied" else "Copy")
                    }
                    OutlinedButton(
                        onClick = {
                            copiedNotice = false
                            onClearLogs()
                        },
                        modifier = Modifier.heightIn(min = 48.dp)
                    ) {
                        Text("Clear")
                    }
                }
            }
        }

        if (state.diagnosticLogs.isEmpty()) {
            item {
                Text(
                    text = "No diagnostic events recorded.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        } else {
            items(state.diagnosticLogs) { entry ->
                Text(
                    text = entry,
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }
    }
}
