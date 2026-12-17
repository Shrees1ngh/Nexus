package com.nexus.android.ui.screens

import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import com.nexus.android.pcdisplay.PcDisplayController
import com.nexus.android.pcdisplay.PcDisplayUiState

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun PcDisplayViewerScreen(
    state: PcDisplayUiState,
    controller: PcDisplayController,
    onNavigateBack: () -> Unit,
    modifier: Modifier = Modifier
) {
    var touchClickEnabled by remember { mutableStateOf(false) }
    var viewportSize by remember { mutableStateOf(IntSize.Zero) }

    Scaffold(
        modifier = modifier,
        topBar = {
            TopAppBar(
                title = { Text("Second Screen (PC Cast)") },
                navigationIcon = {
                    IconButton(onClick = onNavigateBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back")
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant)) {
                Column(modifier = Modifier.fillMaxWidth().padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(state.statusMessage, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                    if (!state.virtualDriverInstalled) {
                        Text(
                            "Casts any active Windows monitor over pinned LAN. Creating a brand-new blank extended Windows monitor requires an optional signed IddCx virtual display driver on PC.",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                }
            }

            if (state.monitors.isNotEmpty()) {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    state.monitors.forEach { mon ->
                        FilterChip(
                            selected = state.activeDisplayId == mon.displayId,
                            onClick = { controller.requestStart(displayId = mon.displayId) },
                            label = { Text(mon.label) }
                        )
                    }
                }
            }

            Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
                if (state.isStreaming) {
                    OutlinedButton(onClick = { controller.stopCasting() }, modifier = Modifier.weight(1f)) {
                        Icon(Icons.Default.Close, contentDescription = null)
                        Spacer(Modifier.padding(4.dp))
                        Text("Stop cast")
                    }
                } else {
                    Button(
                        onClick = { controller.requestStart(displayId = state.activeDisplayId ?: "") },
                        enabled = state.isConnected,
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(Icons.Default.PlayArrow, contentDescription = null)
                        Spacer(Modifier.padding(4.dp))
                        Text("Cast PC monitor")
                    }
                }

                if (state.canInjectTouch) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text("Touch click", style = MaterialTheme.typography.labelMedium)
                        Switch(checked = touchClickEnabled, onCheckedChange = { touchClickEnabled = it })
                    }
                }
            }

            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .weight(1f)
                    .clip(RoundedCornerShape(14.dp))
                    .background(Color.Black)
                    .onSizeChanged { viewportSize = it }
                    .pointerInput(touchClickEnabled, state.isStreaming, viewportSize) {
                        if (!touchClickEnabled || !state.isStreaming) return@pointerInput
                        detectTapGestures(
                            onTap = { offset ->
                                if (viewportSize.width > 0 && viewportSize.height > 0) {
                                    controller.sendTouchInput(
                                        "tap",
                                        (offset.x / viewportSize.width).toDouble(),
                                        (offset.y / viewportSize.height).toDouble()
                                    )
                                }
                            },
                            onLongPress = { offset ->
                                if (viewportSize.width > 0 && viewportSize.height > 0) {
                                    controller.sendTouchInput(
                                        "right_click",
                                        (offset.x / viewportSize.width).toDouble(),
                                        (offset.y / viewportSize.height).toDouble()
                                    )
                                }
                            }
                        )
                    },
                contentAlignment = Alignment.Center
            ) {
                val bmp = state.latestBitmap
                if (bmp != null && state.isStreaming) {
                    Image(
                        bitmap = bmp.asImageBitmap(),
                        contentDescription = "PC screen feed",
                        contentScale = ContentScale.Fit,
                        modifier = Modifier.fillMaxSize()
                    )
                } else {
                    Text(
                        text = if (state.isConnected) "Tap 'Cast PC monitor' to view your Windows display" else "Connect to Windows first",
                        color = Color.White.copy(alpha = 0.72f),
                        style = MaterialTheme.typography.bodyMedium
                    )
                }
            }
        }
    }
}
