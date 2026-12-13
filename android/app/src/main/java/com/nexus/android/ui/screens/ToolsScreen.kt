package com.nexus.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.foundation.shape.RoundedCornerShape
import com.nexus.android.ui.components.NexusActionTile
import com.nexus.android.ui.components.NexusCapabilityBanner
import com.nexus.android.ui.state.CapabilityDescriptor
import com.nexus.android.ui.state.FeatureCapabilityId
import com.nexus.android.ui.state.FeatureCapabilityRegistry
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

private data class ToolEntry(
    val capabilityId: FeatureCapabilityId,
    val icon: ImageVector
)

private data class ToolCategoryGroup(
    val title: String,
    val items: List<ToolEntry>
)

private val toolCategoryGroups = listOf(
    ToolCategoryGroup(
        title = "Remote interaction",
        items = listOf(
            ToolEntry(FeatureCapabilityId.REMOTE_CONTROL_PC, NexusIcons.Laptop),
            ToolEntry(FeatureCapabilityId.WIRELESS_KEYBOARD, NexusIcons.Keyboard),
            ToolEntry(FeatureCapabilityId.TRACKPAD, NexusIcons.Trackpad),
            ToolEntry(FeatureCapabilityId.PRESENTATION_MODE, NexusIcons.Presentation)
        )
    ),
    ToolCategoryGroup(
        title = "Display & camera",
        items = listOf(
            ToolEntry(FeatureCapabilityId.SCREEN_SHARING, NexusIcons.Cast),
            ToolEntry(FeatureCapabilityId.SECOND_SCREEN, NexusIcons.Monitor),
            ToolEntry(FeatureCapabilityId.WIRELESS_WEBCAM, NexusIcons.Camera)
        )
    ),
    ToolCategoryGroup(
        title = "Sound & media",
        items = listOf(
            ToolEntry(FeatureCapabilityId.MEDIA_PLAYBACK, NexusIcons.Play),
            ToolEntry(FeatureCapabilityId.PC_AUDIO_ON_PHONE, NexusIcons.Headphones),
            ToolEntry(FeatureCapabilityId.PHONE_AUDIO_ON_PC, NexusIcons.Volume),
            ToolEntry(FeatureCapabilityId.PHONE_MIC_FOR_PC, NexusIcons.Microphone)
        )
    ),
    ToolCategoryGroup(
        title = "System & power",
        items = listOf(
            ToolEntry(FeatureCapabilityId.FIND_PC, NexusIcons.Locate),
            ToolEntry(FeatureCapabilityId.RING_PC, NexusIcons.Bell),
            ToolEntry(FeatureCapabilityId.LOCK_PC, NexusIcons.Lock),
            ToolEntry(FeatureCapabilityId.SLEEP_PC, NexusIcons.Moon),
            ToolEntry(FeatureCapabilityId.HIBERNATE_PC, NexusIcons.Moon),
            ToolEntry(FeatureCapabilityId.RESTART_PC, NexusIcons.Refresh),
            ToolEntry(FeatureCapabilityId.SHUTDOWN_PC, NexusIcons.Power)
        )
    ),
    ToolCategoryGroup(
        title = "Productivity",
        items = listOf(
            ToolEntry(FeatureCapabilityId.CROSS_DEVICE_CONTINUITY, NexusIcons.Sync),
            ToolEntry(FeatureCapabilityId.SHARED_WORKSPACE, NexusIcons.Tools),
            ToolEntry(FeatureCapabilityId.AUTOMATION, NexusIcons.Spark)
        )
    )
)

@Composable
fun ToolsScreen(
    state: NexusUiState,
    onOpenWebcam: () -> Unit = {},
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    var selectedPlanned by remember { mutableStateOf<CapabilityDescriptor?>(null) }

    selectedPlanned?.let { descriptor ->
        AlertDialog(
            onDismissRequest = { selectedPlanned = null },
            containerColor = semantic.cardBackground,
            titleContentColor = semantic.textPrimary,
            textContentColor = semantic.textSecondary,
            shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
            title = { Text(descriptor.title, style = MaterialTheme.typography.titleLarge) },
            text = { Text(descriptor.detailText, style = MaterialTheme.typography.bodyMedium) },
            confirmButton = {
                TextButton(onClick = { selectedPlanned = null }) {
                    Text("Close", color = semantic.accent, style = MaterialTheme.typography.labelLarge)
                }
            }
        )
    }

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(16.dp)
    ) {
        item {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(
                    text = "Tools",
                    style = MaterialTheme.typography.headlineMedium,
                    color = semantic.textPrimary,
                    modifier = Modifier.semantics { heading() }
                )
                NexusCapabilityBanner(
                    title = "Planned ecosystem tools",
                    detail = "Remote input, display, audio, and power tools are catalogued here and will activate as each protocol capability ships."
                )
            }
        }

        toolCategoryGroups.forEach { group ->
            item {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text(
                        text = group.title,
                        style = MaterialTheme.typography.titleMedium,
                        color = semantic.textPrimary,
                        modifier = Modifier.semantics { heading() }
                    )
                    group.items.chunked(2).forEach { rowItems ->
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            rowItems.forEach { entry ->
                                val descriptor = FeatureCapabilityRegistry.evaluate(entry.capabilityId, state)
                                val isWebcam = entry.capabilityId == FeatureCapabilityId.WIRELESS_WEBCAM
                                NexusActionTile(
                                    title = descriptor.title,
                                    icon = entry.icon,
                                    enabled = if (isWebcam) true else descriptor.canOperate,
                                    isPlanned = if (isWebcam) false else !descriptor.isImplemented,
                                    onClick = {
                                        if (isWebcam) onOpenWebcam() else selectedPlanned = descriptor
                                    },
                                    modifier = Modifier.weight(1f)
                                )
                            }
                            if (rowItems.size == 1) {
                                androidx.compose.foundation.layout.Spacer(Modifier.weight(1f))
                            }
                        }
                    }
                }
            }
        }
    }
}
