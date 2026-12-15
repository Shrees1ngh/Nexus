package com.nexus.android.sharing

import android.app.Application
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.util.Size as AndroidSize
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.expandHorizontally
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkHorizontally
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.Share
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.withTransform
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.boundsInRoot
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import com.nexus.android.NexusApplication
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.service.ShareTransferService
import com.nexus.android.ui.components.FoldSendButton
import com.nexus.android.ui.components.FoldSendStage
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.screens.PairingScreen
import com.nexus.android.ui.state.NexusMainViewModel
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusTheme
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first

internal object ShareDeliveries {
    private val pending = mutableSetOf<List<String>>()
    private val sent = linkedMapOf<List<String>, Long>()
    @Synchronized fun claim(key: List<String>, now: Long): Boolean {
        sent.entries.removeAll { now - it.value >= 3000 }
        return pending.size < 8 && key !in sent && pending.add(key)
    }
    @Synchronized fun finish(key: List<String>, queued: Boolean, now: Long) {
        pending.remove(key)
        if (queued) sent[key] = now
    }
}

class ShareDraft(app: Application) : AndroidViewModel(app) {
    private val nexus = app as NexusApplication
    private val gateway = nexus.container
    private var key: List<String>? = null
    private var initialized = false
    private var attempt: Job? = null
    var files by mutableStateOf<List<StagedFile>>(emptyList())
        private set
    var sharedText by mutableStateOf<String?>(null)
        private set
    var sharedHtml by mutableStateOf<String?>(null)
        private set
    var notice by mutableStateOf("Preparing…")
        private set
    var connecting by mutableStateOf(false)
        private set

    fun prepare(intent: Intent) {
        if (initialized) return
        initialized = true
        val hasStream = intent.hasExtra(Intent.EXTRA_STREAM) ||
            (intent.clipData?.let { c -> (0 until c.itemCount).any { c.getItemAt(it).uri != null } } == true)
        val extraText = if (intent.action == Intent.ACTION_SEND && !hasStream) {
            intent.getStringExtra(Intent.EXTRA_TEXT)
                ?: intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
        } else null
        if (!extraText.isNullOrEmpty()) {
            sharedText = extraText
            sharedHtml = intent.getStringExtra(Intent.EXTRA_HTML_TEXT)
            notice = ""
            return
        }
        viewModelScope.launch {
            val copies = mutableListOf<StagedFile>()
            try {
                val uris = ShareStaging.readIntent(intent)
                val identity = uris.map { it.toString() }.sorted()
                check(ShareDeliveries.claim(identity, SystemClock.elapsedRealtime())) { "This share is already being handled." }
                key = identity
                withContext(Dispatchers.IO) { ShareStaging.prepare(nexus, uris, copies) }
                files = copies.toList()
                copies.clear()
                notice = ""
            } catch (ex: CancellationException) {
                throw ex
            } catch (ex: Exception) {
                notice = ex.localizedMessage ?: "Could not read the shared files."
            } finally {
                copies.forEach { ShareStaging.release(nexus, it.source) }
            }
        }
    }

    fun sendSharedText(): Pair<Boolean, String> {
        val text = sharedText ?: return false to "No text to send."
        val res = gateway.sendExplicitClipboardText(text, sharedHtml)
        if (!res.first) notice = res.second
        return res
    }

    fun connect(id: String) {
        if (connecting || gateway.batchProgress.value.activeOrQueuedFiles > 0) {
            notice = "Finish the current transfer before switching PCs."
            return
        }
        val peer = gateway.listTrustedHosts().firstOrNull { it.hostDeviceId == id && it.revokedAtUtc == null } ?: return
        connecting = true
        notice = "Connecting to ${peer.hostName}…"
        attempt = viewModelScope.launch {
            try {
                gateway.isManualDisconnectActive = false
                val endpoints = gateway.discoveredHosts.value.firstOrNull { it.hostDeviceId == id }?.endpoints.orEmpty()
                gateway.connectToPairedHost(peer, endpoints, enableAutoReconnect = false)
                val ready = withTimeoutOrNull(12_000) {
                    gateway.sessionSnapshot.first { it.state == ConnectionState.PairedReady && it.activeHostDeviceId == id }
                }
                if (ready == null) {
                    gateway.disconnect(userInitiated = true)
                    notice = "PC unavailable. Check its Nexus host and Wi-Fi, then retry."
                } else notice = ""
            } finally { connecting = false }
        }
    }

    fun send(id: String): Boolean {
        if (files.isEmpty()) return false
        return try {
            ContextCompat.startForegroundService(nexus, Intent(nexus, ShareTransferService::class.java))
            val count = gateway.enqueueExternalShare(id, files.map { it.source })
            if (count != files.size) {
                notice = "Could not queue these files. Check the selected PC and retry."
                false
            } else {
                gateway.setShareTransferActive(true)
                files = emptyList()
                key?.let { ShareDeliveries.finish(it, true, SystemClock.elapsedRealtime()) }
                key = null
                true
            }
        } catch (ex: Exception) {
            notice = ex.localizedMessage ?: "Unable to start the transfer."
            false
        }
    }

    override fun onCleared() {
        if (connecting) gateway.disconnect(userInitiated = true)
        attempt?.cancel()
        files.forEach { ShareStaging.release(nexus, it.source) }
        key?.let { ShareDeliveries.finish(it, false, SystemClock.elapsedRealtime()) }
        super.onCleared()
    }
}

class ShareActivity : ComponentActivity() {
    @OptIn(ExperimentalMaterial3Api::class)
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        val container = (application as NexusApplication).container
        setContent {
            val draft: ShareDraft = viewModel()
            val main: NexusMainViewModel = viewModel(factory = NexusMainViewModel.Factory(container))
            val state by main.uiState.collectAsStateWithLifecycle()
            LaunchedEffect(Unit) { draft.prepare(intent) }
            var pairing by rememberSaveable { mutableStateOf(false) }
            NexusTheme(state.themeMode) {
                if (pairing) {
                    Surface(modifier = Modifier.fillMaxSize()) {
                        PairingScreen(state, main::startPairingFromRawPayload, main::clearPairingFeedback, { pairing = false })
                    }
                } else {
                    val sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)
                    val peers = state.trustedHosts.filter { it.revokedAtUtc == null }
                    var choice by rememberSaveable { mutableStateOf<String?>(null) }
                    val selected = peers.firstOrNull { it.hostDeviceId == choice }
                        ?: peers.firstOrNull { it.isPreferred } ?: peers.firstOrNull()
                    val online = selected != null && state.connectionState == ConnectionState.PairedReady &&
                        selected.hostDeviceId == state.activeHostDeviceId
                    val semantic = LocalNexusSemanticColors.current

                    ModalBottomSheet(
                        onDismissRequest = { finish() },
                        sheetState = sheetState,
                        sheetMaxWidth = 560.dp,
                        shape = RoundedCornerShape(topStart = 28.dp, topEnd = 28.dp)
                    ) {
                        var sheetOriginInRoot by remember { mutableStateOf(Offset.Zero) }
                        var sendButtonCenterInRoot by remember { mutableStateOf<Offset?>(null) }
                        var frozenStartInRoot by remember { mutableStateOf<Offset?>(null) }
                        var selectedLaptopScreenCenter by remember { mutableStateOf<Offset?>(null) }
                        val flightProgressState = remember { mutableFloatStateOf(0f) }
                        var sendStage by remember { mutableStateOf(FoldSendStage.Ready) }
                        val haptics = LocalHapticFeedback.current

                        val laptopCaught = sendStage == FoldSendStage.Done ||
                            (sendStage == FoldSendStage.Fly && flightProgressState.floatValue >= 0.78f)
                        val laptopBounceScale by animateFloatAsState(
                            targetValue = if (laptopCaught) 1.07f else 1.0f,
                            animationSpec = spring(
                                dampingRatio = Spring.DampingRatioMediumBouncy,
                                stiffness = Spring.StiffnessMedium
                            ),
                            label = "laptopCatchBounce"
                        )

                        LaunchedEffect(sendStage) {
                            if (sendStage == FoldSendStage.Fold) {
                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                frozenStartInRoot = sendButtonCenterInRoot
                            } else if (sendStage == FoldSendStage.Done) {
                                haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                            }
                        }

                        Box(
                            modifier = Modifier
                                .fillMaxWidth()
                                .onGloballyPositioned { coords ->
                                    sheetOriginInRoot = coords.positionInRoot()
                                }
                        ) {
                        Column(
                            Modifier
                                .fillMaxWidth()
                                .verticalScroll(rememberScrollState())
                                .navigationBarsPadding()
                                .padding(horizontal = 20.dp)
                                .padding(bottom = 20.dp),
                            verticalArrangement = Arrangement.spacedBy(16.dp)
                        ) {
                            // Centered Header with Close button
                            Box(Modifier.fillMaxWidth()) {
                                Text(
                                    "Send with Nexus",
                                    style = MaterialTheme.typography.titleLarge,
                                    fontWeight = FontWeight.SemiBold,
                                    color = semantic.textPrimary,
                                    modifier = Modifier.align(Alignment.Center)
                                )
                                IconButton(
                                    onClick = { finish() },
                                    modifier = Modifier
                                        .align(Alignment.CenterEnd)
                                        .size(34.dp)
                                ) {
                                    Icon(
                                        imageVector = Icons.Rounded.Close,
                                        contentDescription = "Close",
                                        tint = semantic.textSecondary
                                    )
                                }
                            }

                            // File / Text summary chip
                            if (draft.sharedText != null) {
                                Surface(
                                    modifier = Modifier.fillMaxWidth(),
                                    shape = RoundedCornerShape(16.dp),
                                    color = semantic.secondarySurface,
                                    border = BorderStroke(1.dp, semantic.cardBorder)
                                ) {
                                    Row(
                                        Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(12.dp)
                                    ) {
                                        Box(
                                            Modifier
                                                .size(38.dp)
                                                .clip(RoundedCornerShape(10.dp))
                                                .background(semantic.accent.copy(alpha = 0.14f)),
                                            contentAlignment = Alignment.Center
                                        ) {
                                            Icon(Icons.Rounded.Share, null, tint = semantic.accent, modifier = Modifier.size(20.dp))
                                        }
                                        Column(Modifier.weight(1f)) {
                                            Text(
                                                draft.sharedText!!.trim().ifEmpty { "Shared text" },
                                                style = MaterialTheme.typography.bodyMedium,
                                                color = semantic.textPrimary,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis
                                            )
                                            Text(
                                                "Shared text · ${draft.sharedText!!.length} characters",
                                                style = MaterialTheme.typography.labelSmall,
                                                color = semantic.textSecondary
                                            )
                                        }
                                    }
                                }
                            } else if (draft.files.isNotEmpty()) {
                                Surface(
                                    modifier = Modifier.fillMaxWidth(),
                                    shape = RoundedCornerShape(16.dp),
                                    color = semantic.secondarySurface,
                                    border = BorderStroke(1.dp, semantic.cardBorder)
                                ) {
                                    Column(
                                        Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
                                        verticalArrangement = Arrangement.spacedBy(8.dp)
                                    ) {
                                        val firstFile = draft.files.first()
                                        val previewBitmap by produceState<Bitmap?>(initialValue = null, firstFile.source) {
                                            value = kotlinx.coroutines.withContext(Dispatchers.IO) {
                                                runCatching {
                                                    val fileUri = android.net.Uri.parse(firstFile.source)
                                                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                                                        contentResolver.loadThumbnail(fileUri, AndroidSize(160, 160), null)
                                                    } else {
                                                        contentResolver.openInputStream(fileUri)?.use { stream ->
                                                            BitmapFactory.decodeStream(stream)
                                                        }
                                                    }
                                                }.getOrNull()
                                            }
                                        }
                                        Row(
                                            Modifier.fillMaxWidth(),
                                            verticalAlignment = Alignment.CenterVertically,
                                            horizontalArrangement = Arrangement.spacedBy(12.dp)
                                        ) {
                                            Box(
                                                Modifier
                                                    .size(44.dp)
                                                    .clip(RoundedCornerShape(12.dp))
                                                    .background(semantic.accent.copy(alpha = 0.14f)),
                                                contentAlignment = Alignment.Center
                                            ) {
                                                if (previewBitmap != null) {
                                                    Image(
                                                        bitmap = previewBitmap!!.asImageBitmap(),
                                                        contentDescription = null,
                                                        contentScale = ContentScale.Crop,
                                                        modifier = Modifier.fillMaxSize()
                                                    )
                                                } else {
                                                    Icon(Icons.Rounded.Share, null, tint = semantic.accent, modifier = Modifier.size(20.dp))
                                                }
                                            }
                                            Column(Modifier.weight(1f)) {
                                                Text(
                                                    if (draft.files.size == 1) draft.files.first().name else "${draft.files.size} files selected",
                                                    style = MaterialTheme.typography.bodyMedium,
                                                    fontWeight = FontWeight.Medium,
                                                    color = semantic.textPrimary,
                                                    maxLines = 1,
                                                    overflow = TextOverflow.Ellipsis
                                                )
                                                Text(
                                                    android.text.format.Formatter.formatFileSize(this@ShareActivity, draft.files.sumOf { it.size }),
                                                    style = MaterialTheme.typography.labelSmall,
                                                    color = semantic.textSecondary
                                                )
                                            }
                                        }
                                        if (draft.files.size > 1) {
                                            Column(
                                                Modifier
                                                    .heightIn(max = 96.dp)
                                                    .verticalScroll(rememberScrollState()),
                                                verticalArrangement = Arrangement.spacedBy(4.dp)
                                            ) {
                                                draft.files.forEach { f ->
                                                    Row(
                                                        Modifier.fillMaxWidth(),
                                                        horizontalArrangement = Arrangement.SpaceBetween
                                                    ) {
                                                        Text(
                                                            f.name,
                                                            style = MaterialTheme.typography.labelSmall,
                                                            color = semantic.textSecondary,
                                                            maxLines = 1,
                                                            overflow = TextOverflow.Ellipsis,
                                                            modifier = Modifier.weight(1f)
                                                        )
                                                        Spacer(Modifier.width(8.dp))
                                                        Text(
                                                            android.text.format.Formatter.formatFileSize(this@ShareActivity, f.size),
                                                            style = MaterialTheme.typography.labelSmall,
                                                            color = semantic.textMuted
                                                        )
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }

                            val isSending = sendStage != FoldSendStage.Ready

                            // Creative Laptop Destination Selector
                            Column(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalAlignment = Alignment.CenterHorizontally,
                                verticalArrangement = Arrangement.spacedBy(12.dp)
                            ) {
                                Text(
                                    "Send to device",
                                    style = MaterialTheme.typography.titleSmall,
                                    color = semantic.textSecondary
                                )

                                if (peers.isEmpty()) {
                                    NexusCard {
                                        Text(
                                            "No paired Windows PC found. Pair a PC to send files.",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = semantic.textSecondary,
                                            textAlign = TextAlign.Center,
                                            modifier = Modifier.fillMaxWidth()
                                        )
                                    }
                                } else {
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.spacedBy(12.dp, Alignment.CenterHorizontally)
                                    ) {
                                        peers.forEach { peer ->
                                            val isPeerSelected = peer == selected
                                            val isPeerOnline = state.connectionState == ConnectionState.PairedReady &&
                                                peer.hostDeviceId == state.activeHostDeviceId
                                            Surface(
                                                modifier = Modifier
                                                    .widthIn(min = 156.dp, max = 210.dp)
                                                    .weight(1f, fill = peers.size > 1)
                                                    .clickable(enabled = !draft.connecting) { choice = peer.hostDeviceId },
                                                shape = RoundedCornerShape(22.dp),
                                                color = if (isPeerSelected) semantic.selectedBackground else semantic.secondarySurface,
                                                border = BorderStroke(
                                                    width = if (isPeerSelected) 1.5.dp else 1.dp,
                                                    color = if (isPeerSelected) semantic.accent else semantic.cardBorder
                                                )
                                            ) {
                                                Column(
                                                    modifier = Modifier.padding(horizontal = 16.dp, vertical = 16.dp),
                                                    horizontalAlignment = Alignment.CenterHorizontally,
                                                    verticalArrangement = Arrangement.spacedBy(10.dp)
                                                ) {
                                                    NexusLaptopIllustration(
                                                        isOnline = isPeerOnline,
                                                        isSelected = isPeerSelected,
                                                        accentColor = semantic.accent,
                                                        isDelivered = isPeerSelected && sendStage == FoldSendStage.Done,
                                                        receivePulseProvider = {
                                                            val fp = flightProgressState.floatValue
                                                            if (isPeerSelected && fp >= 0.70f) ((fp - 0.70f) / 0.30f).coerceIn(0f, 1f) else 0f
                                                        },
                                                        modifier = Modifier
                                                            .size(width = 108.dp, height = 70.dp)
                                                            .graphicsLayer {
                                                                if (isPeerSelected) {
                                                                    scaleX = laptopBounceScale
                                                                    scaleY = laptopBounceScale
                                                                }
                                                            }
                                                            .onGloballyPositioned { coords ->
                                                                if (isPeerSelected) {
                                                                    val b = coords.boundsInRoot()
                                                                    selectedLaptopScreenCenter = Offset(b.center.x, b.top + b.height * 0.36f)
                                                                }
                                                            }
                                                    )
                                                    Text(
                                                        peer.hostName,
                                                        style = MaterialTheme.typography.titleMedium,
                                                        fontWeight = FontWeight.SemiBold,
                                                        color = semantic.textPrimary,
                                                        maxLines = 1,
                                                        overflow = TextOverflow.Ellipsis
                                                    )
                                                    Row(
                                                        verticalAlignment = Alignment.CenterVertically,
                                                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                                                        modifier = Modifier
                                                            .clip(RoundedCornerShape(999.dp))
                                                            .background(
                                                                if (isPeerOnline) semantic.success.copy(alpha = 0.14f)
                                                                else semantic.offline.copy(alpha = 0.14f)
                                                            )
                                                            .padding(horizontal = 10.dp, vertical = 4.dp)
                                                    ) {
                                                        Box(
                                                            Modifier
                                                                .size(7.dp)
                                                                .clip(CircleShape)
                                                                .background(if (isPeerOnline) semantic.success else semantic.offline)
                                                        )
                                                        Text(
                                                            if (isPeerOnline) "Connected" else "Offline",
                                                            style = MaterialTheme.typography.labelSmall,
                                                            fontWeight = FontWeight.Medium,
                                                            color = if (isPeerOnline) semantic.success else semantic.textSecondary
                                                        )
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }

                            if (draft.notice.isNotEmpty()) {
                                Text(draft.notice, style = MaterialTheme.typography.bodySmall, color = semantic.accent)
                            }
                            if (selected != null && !online && !draft.connecting) {
                                Text(
                                    "PC is offline. Tap Connect or open Nexus on ${selected.hostName}.",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = semantic.textSecondary,
                                    textAlign = TextAlign.Center,
                                    modifier = Modifier.fillMaxWidth()
                                )
                            }

                            Row(
                                Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(10.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                AnimatedVisibility(
                                    visible = !isSending,
                                    enter = fadeIn() + expandHorizontally(),
                                    exit = fadeOut() + shrinkHorizontally(),
                                    modifier = Modifier.weight(1f)
                                ) {
                                    NexusSecondaryButton(
                                        text = "Cancel",
                                        onClick = { finish() },
                                        modifier = Modifier.fillMaxWidth()
                                    )
                                }
                                when {
                                    selected == null -> NexusPrimaryButton(
                                        text = "Pair a PC",
                                        onClick = { pairing = true },
                                        modifier = Modifier.weight(1f)
                                    )
                                    online && draft.sharedText != null -> {
                                        val shareScope = rememberCoroutineScope()
                                        FoldSendButton(
                                            label = "Send to Clipboard",
                                            externalFlightOverlay = false,
                                            flightState = flightProgressState,
                                            onStageChanged = { st -> sendStage = st },
                                            onSend = {
                                                val (ok, msg) = draft.sendSharedText()
                                                if (!ok) throw IllegalStateException(msg)
                                            },
                                            onSuccess = {
                                                shareScope.launch {
                                                    delay(950)
                                                    finish()
                                                }
                                            },
                                            modifier = Modifier
                                                .weight(if (isSending) 1f else 1.35f)
                                                .onGloballyPositioned { coords ->
                                                    sendButtonCenterInRoot = coords.boundsInRoot().center
                                                }
                                        )
                                    }
                                    online -> {
                                        val shareScope = rememberCoroutineScope()
                                        FoldSendButton(
                                            label = "Send",
                                            enabled = draft.files.isNotEmpty(),
                                            externalFlightOverlay = false,
                                            flightState = flightProgressState,
                                            onStageChanged = { st -> sendStage = st },
                                            onSend = {
                                                if (!draft.send(selected.hostDeviceId)) {
                                                    throw IllegalStateException(draft.notice ?: "Unable to start transfer.")
                                                }
                                            },
                                            onSuccess = {
                                                shareScope.launch {
                                                    delay(950)
                                                    finish()
                                                }
                                            },
                                            modifier = Modifier
                                                .weight(if (isSending) 1f else 1.35f)
                                                .onGloballyPositioned { coords ->
                                                    sendButtonCenterInRoot = coords.boundsInRoot().center
                                                }
                                        )
                                    }
                                    else -> NexusPrimaryButton(
                                        text = if (draft.connecting) "Connecting…" else "Connect",
                                        enabled = !draft.connecting && (draft.files.isNotEmpty() || draft.sharedText != null),
                                        onClick = { draft.connect(selected.hostDeviceId) },
                                        modifier = Modifier.weight(1f)
                                    )
                                }
                            }
                        }
                        if (sendStage == FoldSendStage.Fly && (frozenStartInRoot ?: sendButtonCenterInRoot) != null && selectedLaptopScreenCenter != null) {
                            val start = (frozenStartInRoot ?: sendButtonCenterInRoot!!) - sheetOriginInRoot
                            val end = selectedLaptopScreenCenter!! - sheetOriginInRoot
                            Canvas(modifier = Modifier.matchParentSize()) {
                                val t = flightProgressState.floatValue
                                val ctrl = Offset(end.x + 76.dp.toPx(), (start.y + end.y) * 0.5f)
                                val tStart = (t - 0.35f).coerceAtLeast(0f)
                                if (t > tStart + 0.01f) {
                                    val composeSeg = Path()
                                    val steps = 18
                                    for (i in 0..steps) {
                                        val u = tStart + (t - tStart) * (i / steps.toFloat())
                                        val omt = 1f - u
                                        val px = omt * omt * start.x + 2f * omt * u * ctrl.x + u * u * end.x
                                        val py = omt * omt * start.y + 2f * omt * u * ctrl.y + u * u * end.y
                                        if (i == 0) composeSeg.moveTo(px, py) else composeSeg.lineTo(px, py)
                                    }
                                    val fade = if (t > 0.78f) ((1f - t) / 0.22f).coerceIn(0f, 1f) else 0.85f
                                    drawPath(
                                        path = composeSeg,
                                        color = semantic.accent.copy(alpha = fade * 0.30f),
                                        style = Stroke(width = 10f, cap = StrokeCap.Round)
                                    )
                                    drawPath(
                                        path = composeSeg,
                                        color = semantic.accent.copy(alpha = fade),
                                        style = Stroke(width = 3.8f, cap = StrokeCap.Round)
                                    )
                                }

                                // Current Bezier point & exact tangent direction
                                val omt = 1f - t
                                val curX = omt * omt * start.x + 2f * omt * t * ctrl.x + t * t * end.x
                                val curY = omt * omt * start.y + 2f * omt * t * ctrl.y + t * t * end.y
                                val dx = 2f * omt * (ctrl.x - start.x) + 2f * t * (end.x - ctrl.x)
                                val dy = 2f * omt * (ctrl.y - start.y) + 2f * t * (end.y - ctrl.y)
                                val angleDeg = Math.toDegrees(kotlin.math.atan2(dy.toDouble(), dx.toDouble())).toFloat()
                                val scale = (1.15f - 0.55f * t).coerceIn(0.45f, 1.2f)
                                val alpha = if (t > 0.82f) ((1f - t) / 0.18f).coerceIn(0f, 1f) else 1f
                                val planeSize = 28.dp.toPx() * scale

                                withTransform({
                                    translate(left = curX - planeSize * 0.5f, top = curY - planeSize * 0.5f)
                                    rotate(degrees = angleDeg, pivot = Offset(planeSize * 0.5f, planeSize * 0.5f))
                                }) {
                                    val nose = Offset(planeSize * 0.94f, planeSize * 0.50f)
                                    val topTail = Offset(planeSize * 0.12f, planeSize * 0.14f)
                                    val botTail = Offset(planeSize * 0.12f, planeSize * 0.86f)
                                    val notch = Offset(planeSize * 0.30f, planeSize * 0.50f)
                                    val p = Path().apply {
                                        moveTo(topTail.x, topTail.y)
                                        lineTo(nose.x, nose.y)
                                        lineTo(botTail.x, botTail.y)
                                        lineTo(notch.x, notch.y)
                                        close()
                                    }
                                    drawPath(p, color = semantic.accent.copy(alpha = 0.25f * alpha))
                                    drawPath(
                                        p,
                                        color = semantic.accent.copy(alpha = alpha),
                                        style = Stroke(width = 2.4.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
                                    )
                                    drawLine(
                                        color = semantic.accent.copy(alpha = alpha),
                                        start = notch,
                                        end = nose,
                                        strokeWidth = 2.0.dp.toPx(),
                                        cap = StrokeCap.Round
                                    )
                                }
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
private fun NexusLaptopIllustration(
    isOnline: Boolean,
    isSelected: Boolean,
    accentColor: Color,
    isDelivered: Boolean = false,
    receivePulseProvider: () -> Float = { 0f },
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier) {
        val w = size.width
        val h = size.height

        // Soft ambient shadow under the laptop
        drawOval(
            brush = Brush.radialGradient(
                colors = listOf(Color(0x55000000), Color.Transparent),
                center = Offset(w * 0.5f, h * 0.94f),
                radius = w * 0.52f
            ),
            topLeft = Offset(w * 0.04f, h * 0.86f),
            size = Size(w * 0.92f, h * 0.14f)
        )

        // Lid outer metallic frame
        val lidLeft = w * 0.13f
        val lidTop = h * 0.03f
        val lidW = w * 0.74f
        val lidH = h * 0.65f
        val lidRadius = CornerRadius(w * 0.055f, w * 0.055f)

        drawRoundRect(
            brush = Brush.verticalGradient(
                colors = listOf(Color(0xFF474E52), Color(0xFF282D30)),
                startY = lidTop,
                endY = lidTop + lidH
            ),
            topLeft = Offset(lidLeft, lidTop),
            size = Size(lidW, lidH),
            cornerRadius = lidRadius
        )
        drawRoundRect(
            color = if (isSelected) accentColor.copy(alpha = 0.75f) else Color(0xFF5A6367),
            topLeft = Offset(lidLeft, lidTop),
            size = Size(lidW, lidH),
            cornerRadius = lidRadius,
            style = Stroke(width = 1.6f)
        )

        // Inner screen bezel & display
        val padX = w * 0.032f
        val padY = h * 0.048f
        val scrLeft = lidLeft + padX
        val scrTop = lidTop + padY
        val scrW = lidW - padX * 2f
        val scrH = lidH - padY * 2f
        val scrRadius = CornerRadius(w * 0.025f, w * 0.025f)

        // Deep dark bezel
        drawRoundRect(
            color = Color(0xFF0E1012),
            topLeft = Offset(scrLeft - 1.5f, scrTop - 1.5f),
            size = Size(scrW + 3f, scrH + 3f),
            cornerRadius = scrRadius
        )

        // Screen wallpaper (vivid sapphire-blue + teal bloom when online, dim slate when offline)
        val screenBrush = if (isOnline) {
            Brush.linearGradient(
                colors = listOf(Color(0xFF0A2458), Color(0xFF124A8A), Color(0xFF1B74B8)),
                start = Offset(scrLeft, scrTop + scrH),
                end = Offset(scrLeft + scrW, scrTop)
            )
        } else {
            Brush.linearGradient(
                colors = listOf(Color(0xFF171B1E), Color(0xFF21262A)),
                start = Offset(scrLeft, scrTop),
                end = Offset(scrLeft + scrW, scrTop + scrH)
            )
        }
        drawRoundRect(
            brush = screenBrush,
            topLeft = Offset(scrLeft, scrTop),
            size = Size(scrW, scrH),
            cornerRadius = scrRadius
        )

        if (isOnline) {
            // Layered abstract bloom petals inside the screen
            val cx = scrLeft + scrW * 0.50f
            val cy = scrTop + scrH * 0.54f
            drawOval(
                brush = Brush.radialGradient(
                    colors = listOf(Color(0xCC5AC8FA), Color(0x662575FC), Color.Transparent),
                    center = Offset(cx - scrW * 0.08f, cy - scrH * 0.06f),
                    radius = scrW * 0.38f
                ),
                topLeft = Offset(scrLeft + scrW * 0.12f, scrTop + scrH * 0.12f),
                size = Size(scrW * 0.68f, scrH * 0.72f)
            )
            drawOval(
                brush = Brush.radialGradient(
                    colors = listOf(accentColor.copy(alpha = 0.45f), Color.Transparent),
                    center = Offset(cx + scrW * 0.10f, cy + scrH * 0.06f),
                    radius = scrW * 0.28f
                ),
                topLeft = Offset(scrLeft + scrW * 0.28f, scrTop + scrH * 0.24f),
                size = Size(scrW * 0.48f, scrH * 0.54f)
            )
            // Subtle bottom taskbar strip
            drawRoundRect(
                color = Color(0x550B1118),
                topLeft = Offset(scrLeft + scrW * 0.15f, scrTop + scrH * 0.85f),
                size = Size(scrW * 0.70f, scrH * 0.09f),
                cornerRadius = CornerRadius(4f, 4f)
            )
            // Receive impact glow / checkmark when paper plane lands inside screen
            val receivePulse = receivePulseProvider()
            if (receivePulse > 0.01f || isDelivered) {
                val p = if (isDelivered) 1f else receivePulse
                drawCircle(
                    color = Color(0xFF8CD8B6).copy(alpha = (if (isDelivered) 0.25f else (1f - p * 0.65f) * 0.65f)),
                    radius = scrH * (0.14f + p * 0.30f),
                    center = Offset(cx, scrTop + scrH * 0.48f),
                    style = Stroke(width = 3.0f)
                )
                if (isDelivered) {
                    val chk = Path().apply {
                        val cyChk = scrTop + scrH * 0.48f
                        moveTo(cx - scrH * 0.14f, cyChk)
                        lineTo(cx - scrH * 0.04f, cyChk + scrH * 0.11f)
                        lineTo(cx + scrH * 0.16f, cyChk - scrH * 0.11f)
                    }
                    drawPath(
                        path = chk,
                        color = Color(0xFF8CD8B6),
                        style = Stroke(width = 3.2f, cap = StrokeCap.Round, join = StrokeJoin.Round)
                    )
                }
            }
        }

        // Top webcam dot
        drawCircle(
            color = Color(0xFF6A7478),
            radius = w * 0.011f,
            center = Offset(w * 0.5f, lidTop + padY * 0.5f)
        )

        // Hinge bar
        val hingeTop = lidTop + lidH
        drawRect(
            color = Color(0xFF1A1D1F),
            topLeft = Offset(lidLeft + w * 0.04f, hingeTop),
            size = Size(lidW - w * 0.08f, h * 0.025f)
        )

        // 3D Perspective Keyboard Deck
        val deckTop = hingeTop + h * 0.02f
        val deckBot = h * 0.89f
        val deckPath = Path().apply {
            moveTo(lidLeft, deckTop)
            lineTo(lidLeft + lidW, deckTop)
            lineTo(w * 0.95f, deckBot)
            lineTo(w * 0.05f, deckBot)
            close()
        }
        drawPath(
            path = deckPath,
            brush = Brush.verticalGradient(
                colors = listOf(Color(0xFF495054), Color(0xFF2D3236)),
                startY = deckTop,
                endY = deckBot
            )
        )

        // Subtle keyboard key-well area
        val kbTop = deckTop + h * 0.03f
        val kbBot = deckTop + (deckBot - deckTop) * 0.56f
        val kbPath = Path().apply {
            moveTo(lidLeft + w * 0.05f, kbTop)
            lineTo(lidLeft + lidW - w * 0.05f, kbTop)
            lineTo(w * 0.86f, kbBot)
            lineTo(w * 0.14f, kbBot)
            close()
        }
        drawPath(kbPath, color = Color(0xFF1B1E20))

        // Subtle key rows
        for (row in 1..3) {
            val ry = kbTop + (kbBot - kbTop) * (row / 4f)
            val inset = w * (0.18f - row * 0.01f)
            drawLine(
                color = Color(0xFF33393D),
                start = Offset(inset, ry),
                end = Offset(w - inset, ry),
                strokeWidth = 1.4f
            )
        }

        // Centered trackpad
        val tpTop = kbBot + h * 0.025f
        val tpBot = deckBot - h * 0.03f
        val tpPath = Path().apply {
            moveTo(w * 0.40f, tpTop)
            lineTo(w * 0.60f, tpTop)
            lineTo(w * 0.63f, tpBot)
            lineTo(w * 0.37f, tpBot)
            close()
        }
        drawPath(tpPath, color = Color(0xFF383E42))

        // Front metallic lip + thumb notch
        drawRoundRect(
            brush = Brush.verticalGradient(
                colors = listOf(Color(0xFF565E62), Color(0xFF2A2F33)),
                startY = deckBot,
                endY = h * 0.935f
            ),
            topLeft = Offset(w * 0.05f, deckBot),
            size = Size(w * 0.90f, h * 0.042f),
            cornerRadius = CornerRadius(4f, 4f)
        )
        drawLine(
            color = Color(0xFF7B858A),
            start = Offset(w * 0.43f, deckBot + h * 0.018f),
            end = Offset(w * 0.57f, deckBot + h * 0.018f),
            strokeWidth = 2.0f,
            cap = StrokeCap.Round
        )
    }
}
