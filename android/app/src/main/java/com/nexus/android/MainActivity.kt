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
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.security.AndroidDeviceIdentity
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.TrustedHostStore
import com.nexus.android.transport.NexusWebSocketClient
import com.nexus.android.ui.QrScannerScreen

class MainActivity : ComponentActivity() {
    private lateinit var identity: AndroidDeviceIdentity
    private lateinit var hostStore: TrustedHostStore
    private lateinit var wsClient: NexusWebSocketClient
    private val logs = mutableStateListOf<String>()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        identity = AndroidDeviceIdentity()
        hostStore = TrustedHostStore(applicationContext)
        wsClient = NexusWebSocketClient(
            identity = identity,
            hostStore = hostStore,
            onStatusLog = { msg -> runOnUiThread { logs.add(0, msg) } }
        )

        setContent {
            MaterialTheme {
                Surface(modifier = Modifier.fillMaxSize()) {
                    NexusTestScreen(
                        deviceId = identity.deviceId,
                        hostStore = hostStore,
                        wsClient = wsClient,
                        logs = logs,
                        onLog = { logs.add(0, it) }
                    )
                }
            }
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        wsClient.disconnect()
    }
}

@Composable
private fun NexusTestScreen(
    deviceId: String,
    hostStore: TrustedHostStore,
    wsClient: NexusWebSocketClient,
    logs: List<String>,
    onLog: (String) -> Unit
) {
    val context = LocalContext.current
    val state by wsClient.state.collectAsState()
    val rtt by wsClient.lastRttMs.collectAsState()
    var manualJson by remember { mutableStateOf("") }
    var chatText by remember { mutableStateOf("") }
    var pairedHosts by remember { mutableStateOf(hostStore.listHosts()) }
    var showScanner by remember { mutableStateOf(false) }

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
        verticalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        Text("Nexus 3C Test Client", style = MaterialTheme.typography.titleLarge)
        Text("Device ID: $deviceId", style = MaterialTheme.typography.bodySmall)
        Text("State: $state" + (rtt?.let { " | RTT: ${it}ms" } ?: ""), style = MaterialTheme.typography.bodyMedium)

        OutlinedTextField(
            value = manualJson,
            onValueChange = { manualJson = it },
            label = { Text("Paste Pairing JSON Payload") },
            modifier = Modifier.fillMaxWidth(),
            maxLines = 3
        )
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Button(onClick = {
                val parsed = runCatching { ProtocolJson.json.decodeFromString<QrPairingPayload>(manualJson.trim()) }.getOrNull()
                if (parsed == null) {
                    onLog("Invalid pairing JSON format.")
                } else {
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
            OutlinedButton(onClick = {
                wsClient.disconnect()
                pairedHosts = hostStore.listHosts()
            }) {
                Text("Refresh")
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

        Text("Paired Hosts (${pairedHosts.size}):", style = MaterialTheme.typography.titleSmall)
        pairedHosts.forEach { host: PairedHostRecord ->
            Card(modifier = Modifier.fillMaxWidth()) {
                Row(
                    modifier = Modifier.padding(8.dp),
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(host.hostName, style = MaterialTheme.typography.bodyMedium)
                        Text(host.hostDeviceId, style = MaterialTheme.typography.bodySmall)
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        Button(onClick = { wsClient.connectToPairedHost(host) }) { Text("Connect") }
                        OutlinedButton(onClick = {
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
