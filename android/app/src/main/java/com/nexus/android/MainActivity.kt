package com.nexus.android

import android.Manifest
import android.content.pm.PackageManager
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.discovery.NsdDiscoveryManager
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.security.AndroidDeviceIdentity
import com.nexus.android.storage.AutoConnectPrefs
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.TrustedHostStore
import com.nexus.android.transport.NexusWebSocketClient
import com.nexus.android.ui.QrScannerScreen

class MainActivity : ComponentActivity() {
    private lateinit var identity: AndroidDeviceIdentity
    private lateinit var hostStore: TrustedHostStore
    private lateinit var autoConnectPrefs: AutoConnectPrefs
    private lateinit var wsClient: NexusWebSocketClient
    private lateinit var nsdDiscovery: NsdDiscoveryManager
    private val logs = mutableStateListOf<String>()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        identity = AndroidDeviceIdentity()
        hostStore = TrustedHostStore(applicationContext)
        autoConnectPrefs = AutoConnectPrefs(applicationContext)
        wsClient = NexusWebSocketClient(
            identity = identity,
            hostStore = hostStore,
            onStatusLog = { msg -> runOnUiThread { logs.add(0, msg) } }
        )
        nsdDiscovery = NsdDiscoveryManager(
            context = applicationContext,
            onStatusLog = { msg -> runOnUiThread { logs.add(0, msg) } },
            onNetworkAvailable = {
                val prefId = autoConnectPrefs.preferredHostDeviceId
                val discovered = if (prefId != null) {
                    nsdDiscovery.hosts.value.firstOrNull { it.hostDeviceId == prefId }?.endpoints ?: emptyList()
                } else emptyList()
                wsClient.onNetworkAvailable(discovered)
            },
            onNetworkLost = { wsClient.onNetworkLost() }
        )

        setContent {
            MaterialTheme {
                Surface(modifier = Modifier.fillMaxSize()) {
                    NexusTestScreen(
                        deviceId = identity.deviceId,
                        hostStore = hostStore,
                        autoConnectPrefs = autoConnectPrefs,
                        wsClient = wsClient,
                        nsdDiscovery = nsdDiscovery,
                        logs = logs,
                        onLog = { logs.add(0, it) }
                    )
                }
            }
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        nsdDiscovery.stop()
        wsClient.shutdown()
    }
}

@Composable
private fun NexusTestScreen(
    deviceId: String,
    hostStore: TrustedHostStore,
    autoConnectPrefs: AutoConnectPrefs,
    wsClient: NexusWebSocketClient,
    nsdDiscovery: NsdDiscoveryManager,
    logs: List<String>,
    onLog: (String) -> Unit
) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val state by wsClient.state.collectAsState()
    val rtt by wsClient.lastRttMs.collectAsState()
    val discoveredHosts by nsdDiscovery.hosts.collectAsState()
    val isDiscovering by nsdDiscovery.isDiscovering.collectAsState()

    var manualJson by remember { mutableStateOf("") }
    var chatText by remember { mutableStateOf("") }
    var pairedHosts by remember { mutableStateOf(hostStore.listHosts()) }
    var showScanner by remember { mutableStateOf(false) }
    var autoConnectEnabled by remember { mutableStateOf(autoConnectPrefs.isAutoConnectEnabled) }
    var preferredHostId by remember { mutableStateOf(autoConnectPrefs.preferredHostDeviceId) }
    var manualDisconnectActive by remember { mutableStateOf(autoConnectPrefs.isManualDisconnectActive) }

    fun triggerAutoConnectIfEligible() {
        if (!autoConnectEnabled || manualDisconnectActive) return
        if (state != ConnectionState.Disconnected) return
        val prefId = preferredHostId ?: return
        val host = pairedHosts.firstOrNull { it.hostDeviceId == prefId } ?: return
        val discoveredForHost = discoveredHosts.firstOrNull { it.hostDeviceId == prefId }?.endpoints ?: emptyList()
        wsClient.connectToPairedHost(host, discoveredForHost, enableAutoReconnect = true)
    }

    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            when (event) {
                Lifecycle.Event.ON_START -> {
                    wsClient.setForeground(true)
                    nsdDiscovery.start()
                    pairedHosts = hostStore.listHosts()
                    triggerAutoConnectIfEligible()
                }
                Lifecycle.Event.ON_STOP -> {
                    nsdDiscovery.stop()
                    wsClient.setForeground(false)
                }
                else -> Unit
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose {
            lifecycleOwner.lifecycle.removeObserver(observer)
            nsdDiscovery.stop()
        }
    }

    LaunchedEffect(discoveredHosts, autoConnectEnabled, manualDisconnectActive, state) {
        triggerAutoConnectIfEligible()
    }

    val cameraPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            showScanner = true
        } else {
            onLog("Camera permission denied. Use manual pairing payload instead.")
        }
    }

    if (showScanner) {
        QrScannerScreen(
            onQrScanned = { raw ->
                showScanner = false
                val parsed = runCatching { ProtocolJson.json.decodeFromString<QrPairingPayload>(raw.trim()) }.getOrNull()
                if (parsed == null) {
                    onLog("Scanned QR is not a valid Nexus pairing payload.")
                } else {
                    autoConnectPrefs.isManualDisconnectActive = false
                    manualDisconnectActive = false
                    wsClient.startPairing(parsed)
                }
            },
            onCancel = { showScanner = false }
        )
        return
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        Text("Nexus 3E Test Client", style = MaterialTheme.typography.titleLarge)
        Text("Device ID: $deviceId", style = MaterialTheme.typography.bodySmall)
        Text("State: $state" + (rtt?.let { " | RTT: ${it}ms" } ?: ""), style = MaterialTheme.typography.bodyMedium)

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text("Foreground Auto-Connect", style = MaterialTheme.typography.bodyMedium)
                Text(
                    if (preferredHostId != null) "Preferred: ${preferredHostId!!.take(18)}..." else "Select a preferred host below",
                    style = MaterialTheme.typography.bodySmall
                )
            }
            Switch(
                checked = autoConnectEnabled,
                onCheckedChange = { enabled ->
                    autoConnectEnabled = enabled
                    autoConnectPrefs.isAutoConnectEnabled = enabled
                    if (enabled) {
                        manualDisconnectActive = false
                        autoConnectPrefs.isManualDisconnectActive = false
                        triggerAutoConnectIfEligible()
                    }
                }
            )
        }

        OutlinedTextField(
            value = manualJson,
            onValueChange = { manualJson = it },
            label = { Text("Paste Pairing JSON Payload") },
            modifier = Modifier.fillMaxWidth(),
            maxLines = 2
        )
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Button(onClick = {
                val parsed = runCatching { ProtocolJson.json.decodeFromString<QrPairingPayload>(manualJson.trim()) }.getOrNull()
                if (parsed == null) {
                    onLog("Invalid pairing JSON format.")
                } else {
                    manualDisconnectActive = false
                    autoConnectPrefs.isManualDisconnectActive = false
                    wsClient.startPairing(parsed)
                }
            }) {
                Text("Pair Manual")
            }
            Button(onClick = {
                val hasCam = ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
                if (hasCam) {
                    showScanner = true
                } else {
                    cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
                }
            }) {
                Text("Scan QR")
            }
            OutlinedButton(
                enabled = state != ConnectionState.Disconnected,
                onClick = {
                    manualDisconnectActive = true
                    autoConnectPrefs.isManualDisconnectActive = true
                    wsClient.disconnect(userInitiated = true)
                }
            ) {
                Text("Disconnect")
            }
        }

        if (state == ConnectionState.PairedReady) {
            pairedHosts = hostStore.listHosts()
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxWidth()) {
                OutlinedTextField(
                    value = chatText,
                    onValueChange = { chatText = it },
                    label = { Text("Encrypted Chat") },
                    modifier = Modifier.weight(1f)
                )
                Button(onClick = {
                    if (chatText.isNotBlank() && wsClient.sendChatMessage(chatText.trim())) {
                        onLog("Me: ${chatText.trim()}")
                        chatText = ""
                    }
                }) { Text("Send") }
                OutlinedButton(onClick = { wsClient.sendPing() }) { Text("Ping") }
            }
        }

        Text("Discovered on LAN (${discoveredHosts.size})" + if (isDiscovering) " [Scanning]" else " [Paused]", style = MaterialTheme.typography.titleSmall)
        discoveredHosts.forEach { d: DiscoveredHost ->
            val matchedPaired = pairedHosts.firstOrNull { it.hostDeviceId == d.hostDeviceId }
            Card(modifier = Modifier.fillMaxWidth()) {
                Row(
                    modifier = Modifier.padding(8.dp),
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("${d.hostName} (${if (matchedPaired != null) "Paired" else "Unpaired — Scan QR"})", style = MaterialTheme.typography.bodyMedium)
                        Text(d.endpoints.firstOrNull() ?: "", style = MaterialTheme.typography.bodySmall)
                    }
                    if (matchedPaired != null) {
                        Button(onClick = {
                            manualDisconnectActive = false
                            autoConnectPrefs.isManualDisconnectActive = false
                            wsClient.connectToPairedHost(matchedPaired, d.endpoints, enableAutoReconnect = autoConnectEnabled)
                        }) {
                            Text("Connect")
                        }
                    }
                }
            }
        }

        Text("Saved Paired Hosts (${pairedHosts.size}):", style = MaterialTheme.typography.titleSmall)
        pairedHosts.forEach { host: PairedHostRecord ->
            val discoveredForHost = discoveredHosts.firstOrNull { it.hostDeviceId == host.hostDeviceId }?.endpoints ?: emptyList()
            val isPreferred = preferredHostId == host.hostDeviceId
            Card(modifier = Modifier.fillMaxWidth()) {
                Row(
                    modifier = Modifier.padding(8.dp),
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(host.hostName + if (isPreferred) " [Preferred]" else "", style = MaterialTheme.typography.bodyMedium)
                        Text(host.hostDeviceId, style = MaterialTheme.typography.bodySmall)
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        Button(onClick = {
                            manualDisconnectActive = false
                            autoConnectPrefs.isManualDisconnectActive = false
                            wsClient.connectToPairedHost(host, discoveredForHost, enableAutoReconnect = autoConnectEnabled)
                        }) { Text("Connect") }
                        OutlinedButton(onClick = {
                            preferredHostId = if (isPreferred) null else host.hostDeviceId
                            autoConnectPrefs.preferredHostDeviceId = preferredHostId
                        }) { Text(if (isPreferred) "Unpin" else "Prefer") }
                        OutlinedButton(onClick = {
                            wsClient.onHostForgotten(host.hostDeviceId)
                            autoConnectPrefs.clearForHost(host.hostDeviceId)
                            if (preferredHostId == host.hostDeviceId) preferredHostId = null
                            hostStore.removeHost(host.hostDeviceId)
                            pairedHosts = hostStore.listHosts()
                        }) { Text("Forget") }
                    }
                }
            }
        }

        Text("Activity:", style = MaterialTheme.typography.titleSmall)
        LazyColumn(modifier = Modifier.weight(1f)) {
            items(logs) { item ->
                Text(item, style = MaterialTheme.typography.bodySmall)
            }
        }
    }
}
