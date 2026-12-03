package com.nexus.android.sharing

import android.app.Application
import android.content.Intent
import android.os.Bundle
import android.os.SystemClock
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import com.nexus.android.NexusApplication
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.service.ShareTransferService
import com.nexus.android.ui.screens.PairingScreen
import com.nexus.android.ui.state.NexusMainViewModel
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
    var notice by mutableStateOf("Preparing files…")
        private set
    var connecting by mutableStateOf(false)
        private set

    fun prepare(intent: Intent) {
        if (initialized) return
        initialized = true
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
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val container = (application as NexusApplication).container
        setContent {
            val draft: ShareDraft = viewModel()
            val main: NexusMainViewModel = viewModel(factory = NexusMainViewModel.Factory(container))
            val state by main.uiState.collectAsStateWithLifecycle()
            LaunchedEffect(Unit) { draft.prepare(intent) }
            var pairing by rememberSaveable { mutableStateOf(false) }
            NexusTheme(state.themeMode) {
                Surface {
                    if (pairing) {
                        PairingScreen(state, main::startPairingFromRawPayload, main::clearPairingFeedback, { pairing = false })
                    } else {
                        val peers = state.trustedHosts.filter { it.revokedAtUtc == null }
                        var choice by rememberSaveable { mutableStateOf<String?>(null) }
                        val selected = peers.firstOrNull { it.hostDeviceId == choice }
                            ?: peers.firstOrNull { it.isPreferred } ?: peers.firstOrNull()
                        val online = selected != null && state.connectionState == ConnectionState.PairedReady &&
                            selected.hostDeviceId == state.activeHostDeviceId
                        Column(Modifier.verticalScroll(rememberScrollState()).padding(20.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp)) {
                            Text("Send with Nexus", style = MaterialTheme.typography.headlineMedium)
                            if (draft.files.isNotEmpty()) {
                                Text("${draft.files.size} file(s) · ${android.text.format.Formatter.formatFileSize(this@ShareActivity, draft.files.sumOf { it.size })}")
                                Column(Modifier.heightIn(max = 140.dp).verticalScroll(rememberScrollState())) {
                                    draft.files.forEach { Text(it.name, style = MaterialTheme.typography.bodySmall) }
                                }
                            }
                            HorizontalDivider()
                            peers.forEach { peer ->
                                Row(verticalAlignment = androidx.compose.ui.Alignment.CenterVertically) {
                                    RadioButton(peer == selected, { choice = peer.hostDeviceId }, enabled = !draft.connecting)
                                    Text(peer.hostName)
                                }
                            }
                            if (draft.notice.isNotEmpty()) Text(draft.notice)
                            if (selected != null && !online && !draft.connecting) Text("The selected PC is offline.")
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                when {
                                    selected == null -> Button(onClick = { pairing = true }) { Text("Pair a PC") }
                                    online -> Button(enabled = draft.files.isNotEmpty(), onClick = {
                                        if (draft.send(selected.hostDeviceId)) finish()
                                    }) { Text("Send") }
                                    else -> Button(enabled = !draft.connecting && draft.files.isNotEmpty(),
                                        onClick = { draft.connect(selected.hostDeviceId) }) { Text("Connect") }
                                }
                                TextButton(onClick = { finish() }) { Text("Cancel") }
                            }
                        }
                    }
                }
            }
        }
    }
}
