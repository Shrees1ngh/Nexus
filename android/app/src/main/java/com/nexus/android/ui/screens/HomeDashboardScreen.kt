package com.nexus.android.ui.screens

import android.content.Intent
import android.provider.OpenableColumns
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.nexus.android.telemetry.HostTelemetryStore
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.ui.components.NexusActionTile
import com.nexus.android.ui.components.NexusCapabilityBanner
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusErrorBanner
import com.nexus.android.ui.components.NexusIconButton
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusSecondaryCard
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.components.WindowsPcIllustration
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.SelectedAndroidFile
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

@Composable
fun HomeDashboardScreen(
    state: NexusUiState,
    onConnectHost: (String) -> Unit,
    onDisconnect: () -> Unit,
    onOpenDevices: () -> Unit,
    onOpenNearby: () -> Unit,
    onOpenPairing: () -> Unit,
    onOpenFiles: () -> Unit,
    onOpenTools: () -> Unit,
    onOpenNotificationSettings: () -> Unit = {},
    onOpenAudioMedia: () -> Unit = {},
    onOpenSystemPower: (String?) -> Unit = {},
    onAddSelectedFiles: (List<SelectedAndroidFile>) -> Unit,
    onEnqueueFolder: (String) -> Int,
    onSendClipboard: () -> Unit,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var overflowExpanded by remember { mutableStateOf(false) }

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
            onOpenFiles()
        }
    }

    val folderPickerLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.OpenDocumentTree()
    ) { treeUri ->
        treeUri?.let {
            onEnqueueFolder(it.toString())
            onOpenFiles()
        }
    }

    val activeTrustedHosts = remember(state.trustedHosts) {
        state.trustedHosts.filter { it.revokedAtUtc == null }
    }
    val selectedPc = activeTrustedHosts.firstOrNull { it.hostDeviceId == state.activeHostDeviceId }
        ?: activeTrustedHosts.firstOrNull { it.hostDeviceId == state.preferredHostDeviceId }
        ?: activeTrustedHosts.firstOrNull()

    val isConnected = state.connectionState == ConnectionState.PairedReady
    val isBusy = state.connectionState in setOf(
        ConnectionState.Connecting,
        ConnectionState.Discovering,
        ConnectionState.Authenticating,
        ConnectionState.PinningVerified,
        ConnectionState.Reconnecting
    )

    val statusColor = when (state.connectionState) {
        ConnectionState.PairedReady -> semantic.success
        ConnectionState.Reconnecting -> semantic.warning
        ConnectionState.Discovering,
        ConnectionState.Connecting,
        ConnectionState.PinningVerified,
        ConnectionState.Authenticating -> semantic.accent
        ConnectionState.Revoked,
        ConnectionState.Failed -> semantic.danger
        ConnectionState.Disconnected -> semantic.offline
    }

    val statusLabel = when (state.connectionState) {
        ConnectionState.PairedReady -> "Connected"
        ConnectionState.Connecting -> "Connecting"
        ConnectionState.Discovering -> "Searching"
        ConnectionState.PinningVerified,
        ConnectionState.Authenticating -> "Verifying"
        ConnectionState.Reconnecting -> "Reconnecting"
        ConnectionState.Revoked -> "Revoked"
        ConnectionState.Failed -> "Connection failed"
        ConnectionState.Disconnected -> "Offline"
    }

    val pendingOffers = state.fileTransfers.count {
        it.direction == FileTransferDirection.WindowsToAndroid && it.state == FileTransferState.Offered
    }
    val activeTransfers = state.fileTransfers.count {
        it.state == FileTransferState.Transferring ||
            it.state == FileTransferState.Accepted ||
            it.state == FileTransferState.Queued ||
            it.state == FileTransferState.Verifying
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        // Header: Home title, QR pairing access, device switcher / overflow
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = "Home",
                style = MaterialTheme.typography.headlineMedium,
                color = semantic.textPrimary,
                modifier = Modifier.semantics { heading() }
            )
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                NexusIconButton(
                    icon = NexusIcons.Qr,
                    contentDescription = "Pair Windows PC",
                    onClick = onOpenPairing
                )
                Box {
                    NexusIconButton(
                        icon = NexusIcons.More,
                        contentDescription = "Device options",
                        onClick = { overflowExpanded = true }
                    )
                    DropdownMenu(
                        expanded = overflowExpanded,
                        onDismissRequest = { overflowExpanded = false },
                        containerColor = semantic.cardBackground
                    ) {
                        if (activeTrustedHosts.size > 1) {
                            activeTrustedHosts.forEach { host ->
                                DropdownMenuItem(
                                    text = {
                                        Text(
                                            text = if (host.hostDeviceId == state.activeHostDeviceId) {
                                                "Connected: ${host.hostName}"
                                            } else {
                                                "Switch to ${host.hostName}"
                                            },
                                            color = semantic.textPrimary
                                        )
                                    },
                                    onClick = {
                                        overflowExpanded = false
                                        onConnectHost(host.hostDeviceId)
                                    }
                                )
                            }
                        }
                        DropdownMenuItem(
                            text = { Text("Manage my devices", color = semantic.textPrimary) },
                            onClick = {
                                overflowExpanded = false
                                onOpenDevices()
                            }
                        )
                        DropdownMenuItem(
                            text = { Text("Nearby PCs", color = semantic.textPrimary) },
                            onClick = {
                                overflowExpanded = false
                                onOpenNearby()
                            }
                        )
                    }
                }
            }
        }

        if (state.storageError != null) {
            NexusErrorBanner(
                title = "Storage issue",
                message = state.storageError
            )
        }

        // Connected PC Hero Card (mirrors Windows phone hero aesthetic with live laptop battery ring)
        val hostInfo by HostTelemetryStore.state.collectAsStateWithLifecycle()
        LaunchedEffect(isConnected) {
            if (!isConnected) HostTelemetryStore.clear()
        }
        val laptopPct = if (isConnected) hostInfo?.batteryPercent else null
        val ringColor = when {
            !isConnected || laptopPct == null -> Color(0xFF525B5D)
            laptopPct < 15 -> Color(0xFFE5534B)
            laptopPct < 30 -> Color(0xFFF5C542)
            else -> Color(0xFF25D366)
        }
        val powerShort = when {
            !isConnected -> "Offline"
            hostInfo?.chargingState == "full" -> "Charged"
            hostInfo?.chargingState == "charging" -> "Charging"
            hostInfo?.chargingState == "discharging" -> "On battery"
            else -> "Connected"
        }
        val powerClean = when {
            !isConnected -> "Offline"
            hostInfo?.chargingState == "full" -> "Fully charged"
            hostInfo?.chargingState == "charging" -> "Charging"
            hostInfo?.chargingState == "discharging" -> "On battery"
            else -> "—"
        }
        val networkClean = when {
            !isConnected -> "Offline"
            hostInfo?.networkTransport == "ethernet" -> "Ethernet"
            else -> "Wi-Fi"
        }
        val osClean = if (isConnected) hostInfo?.osVersion ?: "Windows" else "—"

        NexusCard {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(14.dp)
            ) {
                // Unified Laptop silhouette with live battery ring as its glowing screen
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    modifier = Modifier.width(118.dp)
                ) {
                    // Laptop lid / bezel (flush with base deck)
                    Surface(
                        shape = RoundedCornerShape(topStart = 11.dp, topEnd = 11.dp, bottomStart = 2.dp, bottomEnd = 2.dp),
                        color = Color(0xFF141819),
                        border = BorderStroke(1.8.dp, if (isConnected) Color(0xFF4F595B) else semantic.cardBorder),
                        modifier = Modifier
                            .width(104.dp)
                            .height(68.dp)
                    ) {
                        Box(
                            modifier = Modifier
                                .fillMaxSize()
                                .background(
                                    androidx.compose.ui.graphics.Brush.verticalGradient(
                                        colors = listOf(Color(0xFF1D2421), Color(0xFF111415))
                                    )
                                ),
                            contentAlignment = Alignment.Center
                        ) {
                            // Centered battery ring integrated directly into laptop wallpaper
                            Box(
                                modifier = Modifier
                                    .size(48.dp)
                                    .background(ringColor.copy(alpha = 0.14f), CircleShape),
                                contentAlignment = Alignment.Center
                            ) {
                                Surface(
                                    shape = CircleShape,
                                    color = Color(0xFF15191A),
                                    border = BorderStroke(2.5.dp, ringColor),
                                    modifier = Modifier.size(44.dp)
                                ) {
                                    Box(contentAlignment = Alignment.Center) {
                                        Text(
                                            text = laptopPct?.let { "$it%" } ?: "—",
                                            color = Color(0xFFF0F1E9),
                                            fontSize = 12.sp,
                                            fontWeight = FontWeight.Bold
                                        )
                                    }
                                }
                            }
                        }
                    }
                    // Flush tapered metallic base deck (0 dp gap)
                    Surface(
                        shape = RoundedCornerShape(topStart = 1.dp, topEnd = 1.dp, bottomStart = 5.dp, bottomEnd = 5.dp),
                        color = if (isConnected) Color(0xFF4F595B) else Color(0xFF343B3C),
                        modifier = Modifier
                            .width(118.dp)
                            .height(5.dp)
                    ) {
                        Box(contentAlignment = Alignment.TopCenter) {
                            Box(
                                modifier = Modifier
                                    .width(24.dp)
                                    .height(2.dp)
                                    .background(Color(0xFF1C2021), RoundedCornerShape(bottomStart = 2.dp, bottomEnd = 2.dp))
                            )
                        }
                    }
                }

                Column(
                    modifier = Modifier.weight(1f),
                    verticalArrangement = Arrangement.spacedBy(4.dp)
                ) {
                    Text(
                        text = selectedPc?.hostName ?: state.activeHostName ?: "No PC paired",
                        style = MaterialTheme.typography.titleLarge,
                        color = semantic.textPrimary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                    Row(
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        NexusStatusIndicator(
                            label = if (selectedPc == null && !isConnected) "Not paired" else statusLabel,
                            color = if (selectedPc == null && !isConnected) semantic.offline else statusColor
                        )
                        if (isConnected && state.lastRttMs != null) {
                            Text(
                                text = "${state.lastRttMs} ms",
                                style = MaterialTheme.typography.labelMedium,
                                color = semantic.textSecondary
                            )
                        }
                    }
                }
            }

            if (isConnected || selectedPc != null) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    HostStatTile("POWER", powerClean, semantic.secondarySurface, semantic.cardBorder, semantic.textSecondary, semantic.textPrimary, Modifier.weight(1f))
                    HostStatTile("NETWORK", networkClean, semantic.secondarySurface, semantic.cardBorder, semantic.textSecondary, semantic.textPrimary, Modifier.weight(1f))
                    HostStatTile("SYSTEM", osClean, semantic.secondarySurface, semantic.cardBorder, semantic.textSecondary, semantic.textPrimary, Modifier.weight(1f))
                }
            }

            if (state.connectionState == ConnectionState.Failed || state.connectionState == ConnectionState.Revoked) {
                Text(
                    text = state.friendlyStatusSubtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.danger
                )
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                when {
                    isConnected || isBusy -> {
                        NexusSecondaryButton(
                            text = "Disconnect",
                            onClick = onDisconnect,
                            modifier = Modifier.weight(1f)
                        )
                        if (activeTrustedHosts.size > 1) {
                            NexusSecondaryButton(
                                text = "Switch PC",
                                onClick = onOpenDevices
                            )
                        }
                    }
                    selectedPc != null -> {
                        NexusPrimaryButton(
                            text = "Connect",
                            onClick = { onConnectHost(selectedPc.hostDeviceId) },
                            modifier = Modifier.weight(1f)
                        )
                        NexusSecondaryButton(
                            text = "My devices",
                            onClick = onOpenDevices
                        )
                    }
                    else -> {
                        NexusPrimaryButton(
                            text = "Pair Windows PC",
                            icon = NexusIcons.Qr,
                            onClick = onOpenPairing,
                            modifier = Modifier.weight(1f)
                        )
                    }
                }
            }
        }

        // Contextual activity only when actionable
        val pendingPromptHostId = state.notificationMirrorState.pendingEnableRequestHostId
        val promptHostName = pendingPromptHostId?.let { hostId ->
            state.trustedHosts.firstOrNull { it.hostDeviceId == hostId }?.hostName
        }
        if (pendingPromptHostId != null &&
            isConnected &&
            pendingPromptHostId == state.activeHostDeviceId &&
            (!state.notificationMirrorState.permissionGranted || !state.notificationMirrorForActiveHost)
        ) {
            NexusCapabilityBanner(
                title = "Notification setup requested",
                detail = "${promptHostName ?: selectedPc?.hostName ?: "Your PC"} asked to mirror phone notifications.",
                actionLabel = "Set up",
                onAction = onOpenNotificationSettings
            )
        }
        if (pendingOffers > 0 || activeTransfers > 0) {
            NexusCapabilityBanner(
                title = if (pendingOffers > 0) {
                    "$pendingOffers incoming transfer request${if (pendingOffers > 1) "s" else ""}"
                } else {
                    "$activeTransfers active file transfer${if (activeTransfers > 1) "s" else ""}"
                },
                detail = "Open Files to review progress or respond.",
                isWarning = pendingOffers > 0,
                actionLabel = "Open",
                onAction = onOpenFiles
            )
        }

        // Quick Actions (working capabilities prioritized)
        Text(
            text = "Quick actions",
            style = MaterialTheme.typography.titleMedium,
            color = semantic.textPrimary,
            modifier = Modifier.semantics { heading() }
        )

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            NexusActionTile(
                title = "Send files",
                subtitle = if (isConnected) "Pick files to send" else "PC offline",
                icon = NexusIcons.Upload,
                enabled = isConnected,
                accentIcon = isConnected,
                onClick = { filePickerLauncher.launch(arrayOf("*/*")) },
                modifier = Modifier.weight(1f)
            )
            NexusActionTile(
                title = "Send folder",
                subtitle = if (isConnected) "Share a folder" else "PC offline",
                icon = NexusIcons.FolderOpen,
                enabled = isConnected,
                accentIcon = isConnected,
                onClick = { folderPickerLauncher.launch(null) },
                modifier = Modifier.weight(1f)
            )
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            NexusActionTile(
                title = "Send clipboard",
                subtitle = if (isConnected && !state.isClipboardPaused) "Copy to PC now" else if (state.isClipboardPaused) "Paused" else "PC offline",
                icon = NexusIcons.Clipboard,
                enabled = isConnected && !state.isClipboardPaused,
                accentIcon = isConnected && !state.isClipboardPaused,
                onClick = onSendClipboard,
                modifier = Modifier.weight(1f)
            )
            NexusActionTile(
                title = "All tools",
                subtitle = "Remote & system",
                icon = NexusIcons.Tools,
                enabled = true,
                onClick = onOpenTools,
                modifier = Modifier.weight(1f)
            )
        }

        // Live PC Controls card wired directly to Nexus PC Remote
        val pcRemoteReady = isConnected && state.pcRemoteState.isEnabledOnPc
        val pcPowerReady = pcRemoteReady && state.pcRemoteState.allowPowerActions
        val pcStatusText = when {
            !isConnected -> "PC offline"
            !state.pcRemoteState.isEnabledOnPc -> "Enable on PC"
            else -> "Ready"
        }
        NexusCard {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "PC controls",
                    style = MaterialTheme.typography.titleMedium,
                    color = semantic.textPrimary
                )
                Text(
                    text = pcStatusText,
                    style = MaterialTheme.typography.labelMedium,
                    fontWeight = FontWeight.SemiBold,
                    color = if (pcRemoteReady) semantic.accent else semantic.textMuted
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                NexusActionTile(
                    title = "Media & volume",
                    subtitle = if (pcRemoteReady) "Audio & playback" else pcStatusText,
                    icon = NexusIcons.Volume,
                    enabled = true,
                    accentIcon = pcRemoteReady,
                    onClick = onOpenAudioMedia,
                    modifier = Modifier.weight(1f)
                )
                NexusActionTile(
                    title = "Ring PC",
                    subtitle = if (state.pcRemoteState.isRingingPc) "Ringing" else if (pcRemoteReady) "Play chime" else pcStatusText,
                    icon = NexusIcons.Bell,
                    enabled = true,
                    accentIcon = state.pcRemoteState.isRingingPc,
                    onClick = { onOpenSystemPower(com.nexus.android.protocol.PcRemoteActions.RING_PC) },
                    modifier = Modifier.weight(1f)
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                NexusActionTile(
                    title = "Lock PC",
                    subtitle = if (pcRemoteReady) "Lock session" else pcStatusText,
                    icon = NexusIcons.Lock,
                    enabled = true,
                    onClick = { onOpenSystemPower(com.nexus.android.protocol.PcRemoteActions.LOCK_PC) },
                    modifier = Modifier.weight(1f)
                )
                NexusActionTile(
                    title = "Sleep",
                    subtitle = if (pcPowerReady) "Suspend PC" else if (pcRemoteReady) "Power off" else pcStatusText,
                    icon = NexusIcons.Moon,
                    enabled = true,
                    onClick = { onOpenSystemPower(com.nexus.android.protocol.PcRemoteActions.SLEEP_PC) },
                    modifier = Modifier.weight(1f)
                )
            }
        }
    }
}

@Composable
private fun HostStatTile(
    label: String,
    value: String,
    backgroundColor: Color,
    borderColor: Color,
    labelColor: Color,
    valueColor: Color,
    modifier: Modifier = Modifier
) {
    Surface(
        shape = RoundedCornerShape(12.dp),
        color = backgroundColor,
        border = BorderStroke(1.dp, borderColor),
        modifier = modifier
    ) {
        Column(
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 9.dp),
            verticalArrangement = Arrangement.spacedBy(2.dp)
        ) {
            Text(
                text = label,
                fontSize = 10.sp,
                fontWeight = FontWeight.SemiBold,
                color = labelColor,
                maxLines = 1
            )
            Text(
                text = value,
                style = MaterialTheme.typography.labelMedium,
                fontWeight = FontWeight.SemiBold,
                color = valueColor,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}
