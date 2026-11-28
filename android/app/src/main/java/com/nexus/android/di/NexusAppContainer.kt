package com.nexus.android.di

import android.content.Context
import android.os.Build
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.discovery.NsdDiscoveryManager
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.security.AndroidDeviceIdentity
import com.nexus.android.storage.AutoConnectPrefs
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.ThemeMode
import com.nexus.android.storage.TrustedHostStore
import com.nexus.android.transport.NexusWebSocketClient
import com.nexus.android.transport.SessionSnapshot
import com.nexus.android.ui.state.DiagnosticLogSanitizer
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import java.util.concurrent.Executors

/**
 * Single application-scoped container owning Nexus's identity, encrypted host store,
 * WebSocket transport client, and NSD discovery manager.
 */
class NexusAppContainer(appContext: Context) : NexusRuntimeGateway {
    private val context = appContext.applicationContext
    private val lifecycleExecutor = Executors.newSingleThreadExecutor { r ->
        Thread(r, "nexus-lifecycle-coord").apply { isDaemon = true }
    }

    private val identity = AndroidDeviceIdentity()
    private val hostStore = TrustedHostStore(context)
    private val autoConnectPrefs = AutoConnectPrefs(context)

    private val _diagnosticLogs = MutableStateFlow<List<String>>(emptyList())
    override val diagnosticLogs: StateFlow<List<String>> = _diagnosticLogs.asStateFlow()

    private val _incomingMessages = MutableStateFlow<Pair<String, String>?>(null)
    override val incomingMessages: StateFlow<Pair<String, String>?> = _incomingMessages.asStateFlow()

    private val wsClient: NexusWebSocketClient = NexusWebSocketClient(
        identity = identity,
        hostStore = hostStore,
        onStatusLog = { msg -> appendDiagnosticLog(msg) },
        onChatMessage = { sender, text -> _incomingMessages.value = sender to text }
    )

    private val nsdDiscovery: NsdDiscoveryManager = NsdDiscoveryManager(
        context = context,
        onStatusLog = { msg -> appendDiagnosticLog(msg) },
        onNetworkAvailable = {
            val prefId = autoConnectPrefs.preferredHostDeviceId
            val discovered = if (prefId != null) {
                nsdDiscoveryHostsFor(prefId)
            } else emptyList()
            wsClient.onNetworkAvailable(discovered)
        },
        onNetworkLost = { wsClient.onNetworkLost() }
    )

    private fun nsdDiscoveryHostsFor(hostDeviceId: String): List<String> =
        nsdDiscovery.hosts.value.firstOrNull { it.hostDeviceId == hostDeviceId }?.endpoints ?: emptyList()

    override val localDeviceId: String
        get() = identity.deviceId

    override val localDeviceName: String
        get() = Build.MODEL ?: "Android"

    override val sessionSnapshot: StateFlow<SessionSnapshot>
        get() = wsClient.sessionSnapshot

    override val discoveredHosts: StateFlow<List<DiscoveredHost>>
        get() = nsdDiscovery.hosts

    override val isDiscovering: StateFlow<Boolean>
        get() = nsdDiscovery.isDiscovering

    override var isAutoConnectEnabled: Boolean
        get() = autoConnectPrefs.isAutoConnectEnabled
        set(value) { autoConnectPrefs.isAutoConnectEnabled = value }

    override var preferredHostDeviceId: String?
        get() = autoConnectPrefs.preferredHostDeviceId
        set(value) { autoConnectPrefs.preferredHostDeviceId = value }

    override var isManualDisconnectActive: Boolean
        get() = autoConnectPrefs.isManualDisconnectActive
        set(value) { autoConnectPrefs.isManualDisconnectActive = value }

    override var themeMode: ThemeMode
        get() = autoConnectPrefs.themeMode
        set(value) { autoConnectPrefs.themeMode = value }

    override fun listTrustedHosts(): List<PairedHostRecord> = hostStore.listHosts()

    override fun removeTrustedHost(hostDeviceId: String) = hostStore.removeHost(hostDeviceId)

    override fun clearPrefsForHost(hostDeviceId: String) = autoConnectPrefs.clearForHost(hostDeviceId)

    override fun setForeground(foreground: Boolean) = wsClient.setForeground(foreground)

    override fun startDiscovery() = nsdDiscovery.start()

    override fun stopDiscovery() = nsdDiscovery.stop()

    override fun refreshDiscovery() = nsdDiscovery.refresh()

    override fun setAutoReconnectEnabled(enabled: Boolean) = wsClient.setAutoReconnectEnabled(enabled)

    override fun startPairing(qr: QrPairingPayload) = wsClient.startPairing(qr)

    override fun connectToPairedHost(
        host: PairedHostRecord,
        discoveredEndpoints: List<String>,
        enableAutoReconnect: Boolean
    ) = wsClient.connectToPairedHost(host, discoveredEndpoints, enableAutoReconnect)

    override fun disconnect(userInitiated: Boolean) = wsClient.disconnect(userInitiated)

    override fun onHostForgotten(hostDeviceId: String) = wsClient.onHostForgotten(hostDeviceId)

    override fun sendChatMessage(text: String): Boolean = wsClient.sendChatMessage(text)

    override fun sendPing(): Boolean = wsClient.sendPing()

    override fun appendDiagnosticLog(entry: String) {
        _diagnosticLogs.update { current -> DiagnosticLogSanitizer.appendBounded(current, entry) }
    }

    override fun clearDiagnosticLogs() {
        _diagnosticLogs.value = emptyList()
    }

    /**
     * Handles real application-level foreground/background transitions off the main thread.
     * Configuration changes (such as screen rotation) do not invoke this method, keeping
     * authenticated sessions and discovery alive without teardown churn or ANRs.
     */
    fun onAppForegroundChanged(isForeground: Boolean) {
        runCatching {
            lifecycleExecutor.execute {
                if (isForeground) {
                    wsClient.setForeground(true)
                    nsdDiscovery.start()
                    if (autoConnectPrefs.isAutoConnectEnabled &&
                        !autoConnectPrefs.isManualDisconnectActive &&
                        wsClient.sessionSnapshot.value.state == com.nexus.android.protocol.ConnectionState.Disconnected
                    ) {
                        val prefId = autoConnectPrefs.preferredHostDeviceId ?: return@execute
                        val host = runCatching { hostStore.listHosts() }.getOrNull()
                            ?.firstOrNull { it.hostDeviceId == prefId } ?: return@execute
                        val discovered = nsdDiscoveryHostsFor(prefId)
                        wsClient.connectToPairedHost(host, discovered, enableAutoReconnect = true)
                    }
                } else {
                    nsdDiscovery.stop()
                    wsClient.setForeground(false)
                }
            }
        }
    }
}
