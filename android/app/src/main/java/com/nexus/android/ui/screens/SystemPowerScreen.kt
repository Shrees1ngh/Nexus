package com.nexus.android.ui.screens

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.nexus.android.pcremote.PcRemoteController
import com.nexus.android.pcremote.PcRemoteUiState
import com.nexus.android.protocol.PcRemoteActions
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

private data class PowerConfirmSpec(
    val action: String,
    val title: String,
    val message: String,
    val confirmLabel: String,
    val isDestructive: Boolean
)

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SystemPowerScreen(
    state: PcRemoteUiState,
    controller: PcRemoteController,
    initialConfirmAction: String? = null,
    onNavigateBack: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val hostLabel = state.hostName ?: "Windows PC"
    val canOperate = state.isConnected && state.peerSupported && state.isEnabledOnPc
    val canPower = canOperate && state.allowPowerActions

    var pendingConfirm by remember(initialConfirmAction) {
        val allowed = when (initialConfirmAction) {
            PcRemoteActions.LOCK_PC -> canOperate
            PcRemoteActions.SLEEP_PC,
            PcRemoteActions.RESTART_PC,
            PcRemoteActions.SHUTDOWN_PC -> canPower
            PcRemoteActions.HIBERNATE_PC -> canPower && state.canHibernate
            else -> false
        }
        mutableStateOf(if (allowed && initialConfirmAction != null) confirmSpecFor(initialConfirmAction, hostLabel) else null)
    }

    LaunchedEffect(initialConfirmAction, canOperate) {
        if (initialConfirmAction == PcRemoteActions.FIND_PC && canOperate) {
            controller.findPc()
        }
    }

    pendingConfirm?.let { spec ->
        AlertDialog(
            onDismissRequest = { pendingConfirm = null },
            containerColor = semantic.cardBackground,
            titleContentColor = semantic.textPrimary,
            textContentColor = semantic.textSecondary,
            shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
            title = { Text(spec.title, fontWeight = FontWeight.SemiBold) },
            text = { Text(spec.message) },
            confirmButton = {
                Button(
                    onClick = {
                        when (spec.action) {
                            PcRemoteActions.LOCK_PC -> controller.lockWorkstationConfirmed()
                            PcRemoteActions.SLEEP_PC -> controller.sleepPcConfirmed()
                            PcRemoteActions.HIBERNATE_PC -> controller.hibernatePcConfirmed()
                            PcRemoteActions.RESTART_PC -> controller.restartPcConfirmed()
                            PcRemoteActions.SHUTDOWN_PC -> controller.shutdownPcConfirmed()
                        }
                        pendingConfirm = null
                    },
                    colors = ButtonDefaults.buttonColors(
                        containerColor = if (spec.isDestructive) MaterialTheme.colorScheme.error else semantic.accent,
                        contentColor = if (spec.isDestructive) Color.White else Color(0xFF141617)
                    )
                ) {
                    Text(spec.confirmLabel, fontWeight = FontWeight.SemiBold)
                }
            },
            dismissButton = {
                TextButton(onClick = { pendingConfirm = null }) {
                    Text("Cancel", color = semantic.textSecondary)
                }
            }
        )
    }

    Scaffold(
        modifier = modifier.fillMaxSize(),
        containerColor = Color.Transparent,
        topBar = {
            TopAppBar(
                title = { Text("System & power", fontWeight = FontWeight.SemiBold) },
                colors = TopAppBarDefaults.topAppBarColors(
                    containerColor = Color.Transparent,
                    titleContentColor = semantic.textPrimary
                ),
                navigationIcon = {
                    IconButton(onClick = onNavigateBack) {
                        Icon(NexusIcons.ChevronLeft, contentDescription = "Back", tint = semantic.textPrimary)
                    }
                },
                actions = {
                    Surface(
                        color = semantic.cardBackground,
                        shape = RoundedCornerShape(999.dp),
                        border = BorderStroke(1.dp, semantic.borderStrong),
                        modifier = Modifier.padding(end = 12.dp)
                    ) {
                        Row(
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 5.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            Box(
                                modifier = Modifier
                                    .size(7.dp)
                                    .clip(CircleShape)
                                    .background(if (canOperate) semantic.success else semantic.offline)
                            )
                            Text(
                                hostLabel,
                                style = MaterialTheme.typography.labelMedium,
                                color = semantic.textPrimary,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .verticalScroll(rememberScrollState())
                .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            if (!state.isConnected) {
                Surface(
                    shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
                    color = semantic.cardBackground,
                    border = BorderStroke(1.dp, semantic.cardBorder)
                ) {
                    Text(
                        text = "Connect to your paired Windows PC on Wi-Fi to locate, ring, lock, or control PC power.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = semantic.textSecondary,
                        modifier = Modifier.padding(16.dp)
                    )
                }
            } else if (!state.isEnabledOnPc) {
                Surface(
                    shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
                    color = MaterialTheme.colorScheme.errorContainer.copy(alpha = 0.25f),
                    border = BorderStroke(1.dp, MaterialTheme.colorScheme.error.copy(alpha = 0.45f))
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Text(
                            text = "Enable 'Allow PC remote' on $hostLabel (Tools > PC remote) to allow locate, ring, lock, and power actions.",
                            style = MaterialTheme.typography.bodySmall,
                            color = semantic.textPrimary
                        )
                        OutlinedButton(onClick = { controller.requestRefresh() }) {
                            Text("Check again")
                        }
                    }
                }
            }

            if (!state.lastFeedback.isNullOrBlank()) {
                Surface(
                    shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
                    color = if (state.lastFeedbackIsError) {
                        MaterialTheme.colorScheme.errorContainer.copy(alpha = 0.3f)
                    } else {
                        semantic.selectedBackground
                    },
                    border = BorderStroke(
                        1.dp,
                        if (state.lastFeedbackIsError) MaterialTheme.colorScheme.error.copy(alpha = 0.5f) else semantic.accent
                    )
                ) {
                    Text(
                        text = state.lastFeedback,
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textPrimary,
                        modifier = Modifier.fillMaxWidth().padding(14.dp)
                    )
                }
            }

            Text("Locate PC", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)

            Surface(
                shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
                color = semantic.cardBackground,
                border = BorderStroke(1.dp, semantic.cardBorder)
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Box(
                        modifier = Modifier
                            .size(40.dp)
                            .clip(RoundedCornerShape(10.dp))
                            .background(semantic.deviceSurface),
                        contentAlignment = Alignment.Center
                    ) {
                        Icon(NexusIcons.Locate, contentDescription = null, tint = semantic.accent, modifier = Modifier.size(20.dp))
                    }
                    Column(modifier = Modifier.weight(1f)) {
                        Text("Find PC", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                        Text(
                            state.endpointHint ?: "Highlight Nexus window and report LAN address",
                            style = MaterialTheme.typography.bodySmall,
                            color = semantic.textSecondary,
                            maxLines = 2
                        )
                    }
                    Button(
                        onClick = { controller.findPc() },
                        enabled = canOperate,
                        colors = ButtonDefaults.buttonColors(containerColor = semantic.accent, contentColor = Color(0xFF141617))
                    ) {
                        Text("Ping PC", fontWeight = FontWeight.SemiBold)
                    }
                }
            }

            Surface(
                shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
                color = if (state.isRingingPc) semantic.selectedBackground else semantic.cardBackground,
                border = BorderStroke(1.dp, if (state.isRingingPc) semantic.accent else semantic.cardBorder)
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Box(
                        modifier = Modifier
                            .size(40.dp)
                            .clip(RoundedCornerShape(10.dp))
                            .background(if (state.isRingingPc) semantic.accent.copy(alpha = 0.2f) else semantic.deviceSurface),
                        contentAlignment = Alignment.Center
                    ) {
                        Icon(
                            NexusIcons.Bell,
                            contentDescription = null,
                            tint = if (state.isRingingPc) semantic.accent else semantic.textPrimary,
                            modifier = Modifier.size(20.dp)
                        )
                    }
                    Column(modifier = Modifier.weight(1f)) {
                        Text("Ring PC", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                        Text(
                            if (state.isRingingPc) "Ringing speakers on $hostLabel..." else "Play a 30-second chime on PC speakers",
                            style = MaterialTheme.typography.bodySmall,
                            color = semantic.textSecondary
                        )
                    }
                    if (state.isRingingPc) {
                        Button(
                            onClick = { controller.stopRingPc() },
                            enabled = canOperate,
                            colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error)
                        ) {
                            Icon(NexusIcons.Stop, contentDescription = null, modifier = Modifier.size(16.dp))
                            Spacer(Modifier.width(6.dp))
                            Text("Stop")
                        }
                    } else {
                        Button(
                            onClick = { controller.ringPc() },
                            enabled = canOperate,
                            colors = ButtonDefaults.buttonColors(containerColor = semantic.accent, contentColor = Color(0xFF141617))
                        ) {
                            Text("Ring", fontWeight = FontWeight.SemiBold)
                        }
                    }
                }
            }

            Text("Session & power", style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)

            if (canOperate && !state.allowPowerActions) {
                Text(
                    text = "Sleep, hibernate, restart & shut down are switched off in PC remote settings on $hostLabel.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary
                )
            }

            Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                PowerActionCard(
                    title = "Lock PC",
                    subtitle = "Lock Windows session",
                    icon = NexusIcons.Lock,
                    enabled = canOperate,
                    accent = semantic.textPrimary,
                    onClick = { pendingConfirm = confirmSpecFor(PcRemoteActions.LOCK_PC, hostLabel) },
                    modifier = Modifier.weight(1f)
                )
                PowerActionCard(
                    title = "Sleep",
                    subtitle = "Suspend to RAM",
                    icon = NexusIcons.Moon,
                    enabled = canPower,
                    accent = semantic.accent,
                    onClick = { pendingConfirm = confirmSpecFor(PcRemoteActions.SLEEP_PC, hostLabel) },
                    modifier = Modifier.weight(1f)
                )
            }

            Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                PowerActionCard(
                    title = "Hibernate",
                    subtitle = if (canOperate && !state.canHibernate) "Disabled on PC" else "Save session to disk",
                    icon = NexusIcons.Hibernate,
                    enabled = canPower && state.canHibernate,
                    accent = semantic.accent,
                    onClick = { pendingConfirm = confirmSpecFor(PcRemoteActions.HIBERNATE_PC, hostLabel) },
                    modifier = Modifier.weight(1f)
                )
                PowerActionCard(
                    title = "Restart",
                    subtitle = "Reboot Windows",
                    icon = NexusIcons.Refresh,
                    enabled = canPower,
                    accent = Color(0xFFE0A458),
                    onClick = { pendingConfirm = confirmSpecFor(PcRemoteActions.RESTART_PC, hostLabel) },
                    modifier = Modifier.weight(1f)
                )
            }

            PowerActionCard(
                title = "Shut down",
                subtitle = "Power off $hostLabel after 3s confirmation",
                icon = NexusIcons.Power,
                enabled = canPower,
                accent = Color(0xFFE05C5C),
                onClick = { pendingConfirm = confirmSpecFor(PcRemoteActions.SHUTDOWN_PC, hostLabel) },
                modifier = Modifier.fillMaxWidth()
            )
        }
    }
}

@Composable
private fun PowerActionCard(
    title: String,
    subtitle: String,
    icon: ImageVector,
    enabled: Boolean,
    accent: Color,
    onClick: () -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    Surface(
        onClick = onClick,
        enabled = enabled,
        shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
        color = if (enabled) semantic.deviceSurface else semantic.secondarySurface,
        border = BorderStroke(1.dp, if (enabled) semantic.borderStrong else semantic.cardBorder),
        modifier = modifier
    ) {
        Column(
            modifier = Modifier.padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Box(
                modifier = Modifier
                    .size(36.dp)
                    .clip(RoundedCornerShape(NexusTokens.ButtonCornerRadius))
                    .background(semantic.cardBackground),
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    imageVector = icon,
                    contentDescription = null,
                    tint = if (enabled) accent else semantic.textMuted,
                    modifier = Modifier.size(18.dp)
                )
            }
            Text(
                text = title,
                style = MaterialTheme.typography.titleSmall,
                color = if (enabled) semantic.textPrimary else semantic.textSecondary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Text(
                text = subtitle,
                style = MaterialTheme.typography.bodySmall,
                color = semantic.textMuted,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}

private fun confirmSpecFor(action: String, hostName: String): PowerConfirmSpec = when (action) {
    PcRemoteActions.LOCK_PC -> PowerConfirmSpec(
        action = action,
        title = "Lock $hostName?",
        message = "This locks your Windows desktop immediately. You will need your Windows PIN or password to unlock.",
        confirmLabel = "Lock PC",
        isDestructive = false
    )
    PcRemoteActions.SLEEP_PC -> PowerConfirmSpec(
        action = action,
        title = "Put $hostName to sleep?",
        message = "Windows will suspend into low-power sleep mode and Nexus will disconnect until the PC wakes up.",
        confirmLabel = "Sleep PC",
        isDestructive = false
    )
    PcRemoteActions.HIBERNATE_PC -> PowerConfirmSpec(
        action = action,
        title = "Hibernate $hostName?",
        message = "Windows will save open apps to disk and power down completely. Wake the PC manually to reconnect.",
        confirmLabel = "Hibernate PC",
        isDestructive = false
    )
    PcRemoteActions.RESTART_PC -> PowerConfirmSpec(
        action = action,
        title = "Restart $hostName?",
        message = "Windows will restart in 3 seconds. Make sure any unsaved work on your PC is saved first.",
        confirmLabel = "Restart PC",
        isDestructive = true
    )
    else -> PowerConfirmSpec(
        action = PcRemoteActions.SHUTDOWN_PC,
        title = "Shut down $hostName?",
        message = "Windows will shut down in 3 seconds. Unsaved work may be lost.",
        confirmLabel = "Shut down PC",
        isDestructive = true
    )
}
