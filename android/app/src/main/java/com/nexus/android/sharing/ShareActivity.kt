package com.nexus.android.sharing

import android.app.Application
import android.content.Intent
import android.os.Bundle
import android.os.SystemClock
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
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
                        Column(
                            Modifier
                                .fillMaxWidth()
                                .verticalScroll(rememberScrollState())
                                .navigationBarsPadding()
                                .padding(horizontal = 20.dp)
                                .padding(bottom = 20.dp),
                            verticalArrangement = Arrangement.spacedBy(14.dp)
                        ) {
                            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                Text("Send with Nexus", style = MaterialTheme.typography.headlineMedium, color = semantic.textPrimary)
                                if (draft.sharedText != null) {
                                    Text(
                                        "Shared text · ${draft.sharedText!!.length} characters",
                                        style = MaterialTheme.typography.bodyMedium,
                                        color = semantic.textSecondary
                                    )
                                } else if (draft.files.isNotEmpty()) {
                                    Text(
                                        "${draft.files.size} file(s) · ${android.text.format.Formatter.formatFileSize(this@ShareActivity, draft.files.sumOf { it.size })}",
                                        style = MaterialTheme.typography.bodyMedium,
                                        color = semantic.textSecondary
                                    )
                                }
                            }

                            if (draft.files.isNotEmpty()) {
                                NexusCard {
                                    Text("Selected files", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                                    Column(
                                        Modifier
                                            .heightIn(max = 140.dp)
                                            .verticalScroll(rememberScrollState()),
                                        verticalArrangement = Arrangement.spacedBy(4.dp)
                                    ) {
                                        draft.files.forEach { f ->
                                            Row(
                                                Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Text(
                                                    f.name,
                                                    style = MaterialTheme.typography.bodySmall,
                                                    color = semantic.textPrimary,
                                                    maxLines = 1,
                                                    overflow = TextOverflow.Ellipsis,
                                                    modifier = Modifier.weight(1f)
                                                )
                                                Spacer(Modifier.width(8.dp))
                                                Text(
                                                    android.text.format.Formatter.formatFileSize(this@ShareActivity, f.size),
                                                    style = MaterialTheme.typography.labelSmall,
                                                    color = semantic.textSecondary
                                                )
                                            }
                                        }
                                    }
                                }
                            }

                            NexusCard {
                                Text("Destination device", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                                if (peers.isEmpty()) {
                                    Text(
                                        "No paired Windows PC found. Pair a PC to send files.",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = semantic.textSecondary
                                    )
                                } else {
                                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                        peers.forEach { peer ->
                                            val isPeerSelected = peer == selected
                                            val isPeerOnline = state.connectionState == ConnectionState.PairedReady &&
                                                peer.hostDeviceId == state.activeHostDeviceId
                                            Surface(
                                                modifier = Modifier
                                                    .fillMaxWidth()
                                                    .clickable(enabled = !draft.connecting) { choice = peer.hostDeviceId },
                                                shape = RoundedCornerShape(12.dp),
                                                color = if (isPeerSelected) semantic.selectedBackground else semantic.secondarySurface,
                                                border = BorderStroke(
                                                    1.dp,
                                                    if (isPeerSelected) semantic.accent else semantic.cardBorder
                                                )
                                            ) {
                                                Row(
                                                    Modifier.padding(horizontal = 10.dp, vertical = 8.dp),
                                                    verticalAlignment = Alignment.CenterVertically,
                                                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                                                ) {
                                                    RadioButton(isPeerSelected, { choice = peer.hostDeviceId }, enabled = !draft.connecting)
                                                    Text(peer.hostName, style = MaterialTheme.typography.bodyMedium, color = semantic.textPrimary, modifier = Modifier.weight(1f))
                                                    NexusStatusIndicator(
                                                        label = if (isPeerOnline) "Online" else "Offline",
                                                        color = if (isPeerOnline) semantic.success else semantic.offline
                                                    )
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
                                Text("The selected PC is offline.", style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)
                            }

                            Row(
                                Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                NexusSecondaryButton(
                                    text = "Cancel",
                                    onClick = { finish() },
                                    modifier = Modifier.weight(1f)
                                )
                                when {
                                    selected == null -> NexusPrimaryButton(
                                        text = "Pair a PC",
                                        onClick = { pairing = true },
                                        modifier = Modifier.weight(1f)
                                    )
                                    online && draft.sharedText != null -> NexusPrimaryButton(
                                        text = "Send to Clipboard",
                                        onClick = {
                                            val (ok, msg) = draft.sendSharedText()
                                            android.widget.Toast.makeText(applicationContext, msg, android.widget.Toast.LENGTH_SHORT).show()
                                            if (ok) finish()
                                        },
                                        modifier = Modifier.weight(1f)
                                    )
                                    online -> NexusPrimaryButton(
                                        text = "Send",
                                        enabled = draft.files.isNotEmpty(),
                                        onClick = { if (draft.send(selected.hostDeviceId)) finish() },
                                        modifier = Modifier.weight(1f)
                                    )
                                    else -> NexusPrimaryButton(
                                        text = "Connect",
                                        enabled = !draft.connecting && (draft.files.isNotEmpty() || draft.sharedText != null),
                                        onClick = { draft.connect(selected.hostDeviceId) },
                                        modifier = Modifier.weight(1f)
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
