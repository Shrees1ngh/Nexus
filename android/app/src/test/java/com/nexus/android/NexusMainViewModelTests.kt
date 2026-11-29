package com.nexus.android

import com.nexus.android.di.CoordinatorStatus
import com.nexus.android.di.NexusRuntimeGateway
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.ThemeMode
import com.nexus.android.transport.SessionSnapshot
import com.nexus.android.ui.state.DiagnosticLogSanitizer
import com.nexus.android.ui.state.HostStatusCategory
import com.nexus.android.ui.state.NexusMainViewModel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Before
import org.junit.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue

@OptIn(ExperimentalCoroutinesApi::class)
class NexusMainViewModelTests {
    private val testDispatcher = UnconfinedTestDispatcher()

    @Before
    fun setup() {
        Dispatchers.setMain(testDispatcher)
    }

    @After
    fun tearDown() {
        Dispatchers.resetMain()
    }

    private fun sampleHost(
        id: String = "host-1",
        name: String = "Workstation",
        revokedAt: String? = null
    ) = PairedHostRecord(
        hostDeviceId = id,
        hostName = name,
        hostPublicKeySpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEtest",
        tlsCertSha256 = "AA".repeat(32),
        endpoints = listOf("wss://192.168.1.50:5443/ws"),
        pairedAtUtc = "2026-11-28T10:00:00Z",
        revokedAtUtc = revokedAt
    )

    @Test
    fun viewModelProjectsSessionStateAndActiveHostDetails() = runTest {
        val gateway = FakeNexusRuntimeGateway(initialHosts = listOf(sampleHost("h1", "PC-1"), sampleHost("h2", "PC-2")))
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        gateway.sessionSnapshotFlow.value = SessionSnapshot(
            state = ConnectionState.PairedReady,
            activeHostDeviceId = "h1",
            activeHostName = "PC-1",
            activeEndpoint = "wss://192.168.1.50:5443/ws",
            lastRttMs = 14L
        )

        val state = vm.uiState.value
        assertEquals(ConnectionState.PairedReady, state.connectionState)
        assertEquals("Connected", state.friendlyStatusTitle)
        assertEquals("PC-1", state.activeHostName)
        assertEquals(14L, state.lastRttMs)
        assertEquals(HostStatusCategory.AUTHENTICATED_ACTIVE, state.trustedHosts.first { it.hostDeviceId == "h1" }.statusCategory)
        assertEquals(HostStatusCategory.TRUSTED_OFFLINE, state.trustedHosts.first { it.hostDeviceId == "h2" }.statusCategory)
        job.cancel()
    }

    @Test
    fun foregroundLifecycleDelegatesToCoordinatorAndRespectsManualDisconnect() = runTest {
        val gateway = FakeNexusRuntimeGateway(initialHosts = listOf(sampleHost("h1", "PC-1"))).apply {
            isAutoConnectEnabled = true
            preferredHostDeviceId = "h1"
        }
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        vm.onForegroundChanged(true)
        assertTrue(gateway.foregroundUpdates.lastOrNull() == true)
        assertEquals(0, gateway.connectCalls)

        vm.disconnect()
        assertTrue(vm.uiState.value.manualDisconnectActive)

        vm.onForegroundChanged(false)
        assertTrue(gateway.foregroundUpdates.lastOrNull() == false)

        vm.onForegroundChanged(true)
        assertNull(gateway.lastConnectedHostId)
        assertEquals(0, gateway.connectCalls)

        vm.connectToHost("h1")
        assertEquals("h1", gateway.lastConnectedHostId)
        assertEquals(1, gateway.connectCalls)
        job.cancel()
    }

    @Test
    fun forgetHostCancelsConnectionClearsPreferredAndUpdatesList() = runTest {
        val gateway = FakeNexusRuntimeGateway(initialHosts = listOf(sampleHost("h1", "PC-1"))).apply {
            preferredHostDeviceId = "h1"
        }
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        vm.forgetHost("h1")

        assertEquals("h1", gateway.forgottenHostId)
        assertNull(vm.uiState.value.preferredHostDeviceId)
        assertTrue(vm.uiState.value.trustedHosts.isEmpty())
        assertTrue(gateway.callLog.indexOf("removeTrustedHost:h1") < gateway.callLog.indexOf("clearPrefsForHost:h1"))
        job.cancel()
    }

    @Test
    fun clearingPreferredHostPreventsAutoReselectOnPairedReady() = runTest {
        val gateway = FakeNexusRuntimeGateway(initialHosts = listOf(sampleHost("h1", "PC-1")))
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        vm.setPreferredHost("h1")
        assertEquals("h1", vm.uiState.value.preferredHostDeviceId)

        vm.setPreferredHost(null)
        assertNull(vm.uiState.value.preferredHostDeviceId)

        gateway.sessionSnapshotFlow.value = SessionSnapshot(
            state = ConnectionState.PairedReady,
            activeHostDeviceId = "h1",
            activeHostName = "PC-1"
        )
        assertNull(vm.uiState.value.preferredHostDeviceId)
        job.cancel()
    }

    @Test
    fun revokedHostAndStorageErrorAreSurfacedSafely() = runTest {
        val gateway = FakeNexusRuntimeGateway(initialHosts = listOf(sampleHost("h1", "PC-1", revokedAt = "2026-11-28T11:00:00Z")))
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        assertEquals(HostStatusCategory.REVOKED, vm.uiState.value.trustedHosts.single().statusCategory)

        gateway.throwOnList = true
        vm.refreshTrustedHosts()
        assertNotNull(vm.uiState.value.storageError)
        assertEquals(1, vm.uiState.value.trustedHosts.size)
        job.cancel()
    }

    @Test
    fun diagnosticsSanitizesSecretsBoundsLogsAndLabelsQueuedMessages() = runTest {
        val gateway = FakeNexusRuntimeGateway()
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        repeat(210) { idx ->
            gateway.appendDiagnosticLog("Event #$idx secret=SuperSecretValue1234567890")
        }
        val export = vm.buildSanitizedDiagnosticsExport()
        assertEquals(DiagnosticLogSanitizer.MAX_LOG_ENTRIES, vm.uiState.value.diagnosticLogs.size)
        assertFalse(export.contains("SuperSecretValue1234567890"))
        assertTrue(export.contains("[REDACTED]"))

        assertTrue(vm.sendDiagnosticMessage("Ping check"))
        assertEquals("Queued", vm.uiState.value.diagnosticMessages.last().deliveryLabel)
        job.cancel()
    }

    @Test
    fun themeModePersistsThroughGateway() = runTest {
        val gateway = FakeNexusRuntimeGateway()
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        vm.setThemeMode(ThemeMode.DARK)
        assertEquals(ThemeMode.DARK, vm.uiState.value.themeMode)
        assertEquals(ThemeMode.DARK, gateway.themeMode)
        job.cancel()
    }

    @Test
    fun themeChangeWhileConnectedPreservesAuthenticatedSessionAndEndpoints() = runTest {
        val gateway = FakeNexusRuntimeGateway(initialHosts = listOf(sampleHost("h1", "PC-1")))
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        gateway.sessionSnapshotFlow.value = SessionSnapshot(
            state = ConnectionState.PairedReady,
            activeHostDeviceId = "h1",
            activeHostName = "PC-1",
            activeEndpoint = "wss://192.168.1.50:5443/ws",
            lastRttMs = 11L
        )
        vm.setThemeMode(ThemeMode.LIGHT)

        val state = vm.uiState.value
        assertEquals(ThemeMode.LIGHT, state.themeMode)
        assertEquals(ConnectionState.PairedReady, state.connectionState)
        assertEquals("h1", state.activeHostDeviceId)
        assertEquals("wss://192.168.1.50:5443/ws", state.activeEndpoint)
        assertEquals(11L, state.lastRttMs)
        job.cancel()
    }

    @Test
    fun rapidForegroundBackgroundTransitionsDoNotDuplicateConnects() = runTest {
        val gateway = FakeNexusRuntimeGateway(initialHosts = listOf(sampleHost("h1", "PC-1"))).apply {
            isAutoConnectEnabled = true
            preferredHostDeviceId = "h1"
        }
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        vm.onForegroundChanged(true)
        vm.onForegroundChanged(false)
        vm.onForegroundChanged(true)
        assertEquals(0, gateway.connectCalls)

        gateway.sessionSnapshotFlow.value = SessionSnapshot(state = ConnectionState.PairedReady, activeHostDeviceId = "h1")
        vm.onForegroundChanged(true)
        assertEquals(0, gateway.connectCalls)
        job.cancel()
    }

    private class FakeNexusRuntimeGateway(
        initialHosts: List<PairedHostRecord> = emptyList()
    ) : NexusRuntimeGateway {
        override val localDeviceId: String = "android-test-device"
        override val localDeviceName: String = "Test Phone"

        val sessionSnapshotFlow = MutableStateFlow(SessionSnapshot())
        override val sessionSnapshot: StateFlow<SessionSnapshot> = sessionSnapshotFlow.asStateFlow()

        val discoveredHostsFlow = MutableStateFlow<List<DiscoveredHost>>(emptyList())
        override val discoveredHosts: StateFlow<List<DiscoveredHost>> = discoveredHostsFlow.asStateFlow()

        val isDiscoveringFlow = MutableStateFlow(false)
        override val isDiscovering: StateFlow<Boolean> = isDiscoveringFlow.asStateFlow()

        val coordinatorStatusFlow = MutableStateFlow(CoordinatorStatus())
        override val coordinatorStatus: StateFlow<CoordinatorStatus> = coordinatorStatusFlow.asStateFlow()

        val diagnosticLogsFlow = MutableStateFlow<List<String>>(emptyList())
        override val diagnosticLogs: StateFlow<List<String>> = diagnosticLogsFlow.asStateFlow()

        val incomingMessagesFlow = MutableStateFlow<Pair<String, String>?>(null)
        override val incomingMessages: StateFlow<Pair<String, String>?> = incomingMessagesFlow.asStateFlow()

        override var isAutoConnectEnabled: Boolean = false
        override var isBackgroundConnectivityEnabled: Boolean = false
            private set
        override var isStartOnBootEnabled: Boolean = false
            private set
        override var isCompanionPresenceEnabled: Boolean = false
            private set
        override val isCompanionSupported: Boolean = true
        override var preferredHostDeviceId: String? = null
        override var isManualDisconnectActive: Boolean = false
        override var userClearedPreferredHost: Boolean = false
        override var isOnboardingDismissed: Boolean = false
        override var themeMode: ThemeMode = ThemeMode.SYSTEM

        private val hosts = initialHosts.toMutableList()
        var throwOnList = false
        var discoveryStarted = false
        var discoveryStopped = false
        var lastConnectedHostId: String? = null
        var connectCalls = 0
        var forgottenHostId: String? = null
        val foregroundUpdates = mutableListOf<Boolean>()
        val callLog = mutableListOf<String>()

        override fun listTrustedHosts(): List<PairedHostRecord> {
            if (throwOnList) throw IllegalStateException("Keystore read error")
            return hosts.toList()
        }

        override fun removeTrustedHost(hostDeviceId: String) {
            callLog.add("removeTrustedHost:$hostDeviceId")
            hosts.removeAll { it.hostDeviceId == hostDeviceId }
        }

        override fun clearPrefsForHost(hostDeviceId: String) {
            callLog.add("clearPrefsForHost:$hostDeviceId")
            if (preferredHostDeviceId == hostDeviceId) preferredHostDeviceId = null
            isManualDisconnectActive = false
        }

        override fun setForeground(foreground: Boolean) {
            foregroundUpdates.add(foreground)
            if (!foreground) {
                sessionSnapshotFlow.value = SessionSnapshot(state = ConnectionState.Disconnected)
            }
        }

        override fun startDiscovery() {
            discoveryStarted = true
            isDiscoveringFlow.value = true
        }

        override fun stopDiscovery() {
            discoveryStopped = true
            isDiscoveringFlow.value = false
        }

        override fun refreshDiscovery() {}

        override fun setBackgroundConnectivityEnabled(enabled: Boolean) {
            isBackgroundConnectivityEnabled = enabled
            coordinatorStatusFlow.value = coordinatorStatusFlow.value.copy(
                isBackgroundEnabled = enabled,
                isServiceRunning = enabled
            )
        }

        override fun setStartOnBootEnabled(enabled: Boolean) {
            isStartOnBootEnabled = enabled
        }

        override fun setCompanionPresenceEnabled(enabled: Boolean) {
            isCompanionPresenceEnabled = enabled
        }

        override fun setAutoReconnectEnabled(enabled: Boolean) {}

        override fun startPairing(qr: QrPairingPayload) {}

        override fun connectToPairedHost(
            host: PairedHostRecord,
            discoveredEndpoints: List<String>,
            enableAutoReconnect: Boolean
        ) {
            lastConnectedHostId = host.hostDeviceId
            connectCalls++
            sessionSnapshotFlow.value = SessionSnapshot(
                state = ConnectionState.Connecting,
                activeHostDeviceId = host.hostDeviceId,
                activeHostName = host.hostName
            )
        }

        override fun disconnect(userInitiated: Boolean) {
            sessionSnapshotFlow.value = SessionSnapshot(state = ConnectionState.Disconnected)
        }

        override fun onHostForgotten(hostDeviceId: String) {
            forgottenHostId = hostDeviceId
        }

        override fun sendChatMessage(text: String): Boolean = true

        override fun sendPing(): Boolean = true

        override fun appendDiagnosticLog(entry: String) {
            diagnosticLogsFlow.value = DiagnosticLogSanitizer.appendBounded(diagnosticLogsFlow.value, entry)
        }

        override fun clearDiagnosticLogs() {
            diagnosticLogsFlow.value = emptyList()
        }
    }
}
