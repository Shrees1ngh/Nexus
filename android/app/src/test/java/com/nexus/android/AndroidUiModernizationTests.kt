package com.nexus.android

import com.nexus.android.clipboard.ClipboardSyncSnapshot
import com.nexus.android.di.CoordinatorStatus
import com.nexus.android.di.NexusRuntimeGateway
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.notifications.NotificationMirrorUiState
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.ThemeMode
import com.nexus.android.transport.SessionSnapshot
import com.nexus.android.ui.state.CapabilityAvailability
import com.nexus.android.ui.state.FeatureCapabilityId
import com.nexus.android.ui.state.FeatureCapabilityRegistry
import com.nexus.android.ui.state.NexusMainViewModel
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.StartupState
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Before
import org.junit.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

@OptIn(ExperimentalCoroutinesApi::class)
class AndroidUiModernizationTests {
    private val testDispatcher = UnconfinedTestDispatcher()

    @Before
    fun setup() {
        Dispatchers.setMain(testDispatcher)
    }

    @After
    fun tearDown() {
        Dispatchers.resetMain()
    }

    @Test
    fun capabilityRegistryDistinguishesConnectedDisconnectedPermissionDisabledUnsupportedAndPlanned() {
        val disconnectedState = NexusUiState(connectionState = ConnectionState.Disconnected)
        assertEquals(
            CapabilityAvailability.DEVICE_DISCONNECTED,
            FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.FILE_SHARING, disconnectedState).availability
        )
        assertEquals(
            CapabilityAvailability.DEVICE_DISCONNECTED,
            FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.SMART_CLIPBOARD, disconnectedState).availability
        )
        assertEquals(
            CapabilityAvailability.PERMISSION_REQUIRED,
            FeatureCapabilityRegistry.evaluate(
                FeatureCapabilityId.NOTIFICATION_MIRRORING,
                disconnectedState,
                hasNotificationListenerAccess = false
            ).availability
        )

        val connectedState = NexusUiState(
            connectionState = ConnectionState.PairedReady,
            peerSupportsClipboard = false,
            notificationMirrorForActiveHost = true
        )
        assertEquals(
            CapabilityAvailability.READY_TO_USE,
            FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.FILE_SHARING, connectedState).availability
        )
        assertEquals(
            CapabilityAvailability.UNSUPPORTED_BY_PEER,
            FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.SMART_CLIPBOARD, connectedState).availability
        )
        assertEquals(
            CapabilityAvailability.READY_TO_USE,
            FeatureCapabilityRegistry.evaluate(
                FeatureCapabilityId.NOTIFICATION_MIRRORING,
                connectedState,
                hasNotificationListenerAccess = true
            ).availability
        )

        val pausedClipboard = connectedState.copy(peerSupportsClipboard = true, isClipboardPaused = true)
        assertEquals(
            CapabilityAvailability.DISABLED_BY_USER,
            FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.SMART_CLIPBOARD, pausedClipboard).availability
        )

        val pausedMirror = connectedState.copy(notificationMirrorPaused = true)
        val pausedMirrorEval = FeatureCapabilityRegistry.evaluate(
            FeatureCapabilityId.NOTIFICATION_MIRRORING,
            pausedMirror,
            hasNotificationListenerAccess = true
        )
        assertEquals(CapabilityAvailability.DISABLED_BY_USER, pausedMirrorEval.availability)
        assertEquals("Paused", pausedMirrorEval.statusLabel)

        val lockRequired = FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.LOCK_PC, connectedState)
        assertEquals(CapabilityAvailability.PERMISSION_REQUIRED, lockRequired.availability)
        assertTrue(lockRequired.isImplemented)

        val audioEval = FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.PHONE_MIC_FOR_PC, connectedState)
        assertEquals(CapabilityAvailability.READY_TO_USE, audioEval.availability)
        assertTrue(audioEval.isImplemented)
        assertTrue(audioEval.canOperate)

        val hibernateEval = FeatureCapabilityRegistry.evaluate(
            FeatureCapabilityId.HIBERNATE_PC,
            connectedState.copy(
                pcRemoteState = connectedState.pcRemoteState.copy(isEnabledOnPc = true, allowPowerActions = true, canHibernate = false)
            )
        )
        assertEquals(CapabilityAvailability.UNSUPPORTED_BY_PEER, hibernateEval.availability)
        assertTrue(hibernateEval.isImplemented)

        val planned = FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.FOLDER_SYNC, connectedState)
        assertEquals(CapabilityAvailability.PLANNED_NOT_IMPLEMENTED, planned.availability)
        assertFalse(planned.isImplemented)
        assertFalse(planned.canOperate)

        val continuity = FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.CROSS_DEVICE_CONTINUITY, connectedState)
        assertEquals("Continuity", continuity.title)
        assertEquals(CapabilityAvailability.READY_TO_USE, continuity.availability)
        assertTrue(continuity.isImplemented)

        val workspace = FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.SHARED_WORKSPACE, connectedState)
        assertEquals(CapabilityAvailability.READY_TO_USE, workspace.availability)
        assertTrue(workspace.isImplemented)

        val automation = FeatureCapabilityRegistry.evaluate(FeatureCapabilityId.AUTOMATION, connectedState)
        assertEquals(CapabilityAvailability.READY_TO_USE, automation.availability)
        assertTrue(automation.isImplemented)
    }

    @Test
    fun viewModelPersistsAppearanceWallpaperAndOnboardingPreferences() = runTest {
        val gateway = FakeModernizationGateway()
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        assertTrue(vm.uiState.value.doodlePatternEnabled)
        assertTrue(vm.uiState.value.doodleInteractiveEnabled)
        assertFalse(vm.uiState.value.reducedMotionEnabled)
        assertFalse(vm.uiState.value.isOnboardingDismissed)

        vm.setThemeMode(ThemeMode.DARK)
        vm.setDoodlePatternEnabled(false)
        vm.setDoodleInteractiveEnabled(false)
        vm.setReducedMotionEnabled(true)
        vm.dismissOnboarding()

        val state = vm.uiState.value
        assertEquals(ThemeMode.DARK, state.themeMode)
        assertFalse(state.doodlePatternEnabled)
        assertFalse(state.doodleInteractiveEnabled)
        assertTrue(state.reducedMotionEnabled)
        assertTrue(state.isOnboardingDismissed)
        assertFalse(gateway.isDoodlePatternEnabled)
        assertTrue(gateway.isReducedMotionEnabled)
        assertTrue(gateway.isOnboardingDismissed)

        job.cancel()
    }

    @Test
    fun existingPairedUserRestoresHostsWithoutForcingOnboarding() = runTest {
        val host = PairedHostRecord(
            hostDeviceId = "pc-1",
            hostName = "Desktop PC",
            hostPublicKeySpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEtest",
            tlsCertSha256 = "AA".repeat(32),
            endpoints = listOf("wss://192.168.1.50:5443/ws"),
            pairedAtUtc = "2026-12-01T10:00:00Z",
            revokedAtUtc = null
        )
        val gateway = FakeModernizationGateway(initialHosts = listOf(host))
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        val state = vm.uiState.value
        assertEquals(1, state.trustedHosts.size)
        assertTrue(state.trustedHosts.any { it.revokedAtUtc == null })

        job.cancel()
    }

    @Test
    fun clipboardStatusFlowUpdatesUiStateReactively() = runTest {
        val gateway = FakeModernizationGateway()
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        gateway.sessionSnapshotFlow.value = SessionSnapshot(
            state = ConnectionState.PairedReady,
            activeHostDeviceId = "pc-1",
            activeHostName = "Desktop PC"
        )
        gateway.clipboardStatusFlow.value = ClipboardSyncSnapshot(
            peerSupportsClipboard = true,
            isPaused = true,
            hasPendingManualCopy = true,
            lastStatus = "Clipboard sync paused"
        )

        val state = vm.uiState.value
        assertTrue(state.peerSupportsClipboard)
        assertTrue(state.isClipboardPaused)
        assertTrue(state.hasPendingReceivedClipboard)
        assertEquals("Clipboard sync paused", state.clipboardStatusText)

        job.cancel()
    }

    @Test
    fun firstLaunchWithNoSavedDevicesResolvesToNeedsOnboarding() = runTest {
        val gateway = FakeModernizationGateway(initialHosts = emptyList(), initialOnboardingDismissed = false)
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        assertTrue(vm.uiState.value.isInitialStateRestored)
        assertEquals(StartupState.NEEDS_ONBOARDING, vm.uiState.value.startupState)

        job.cancel()
    }

    @Test
    fun delayedTrustedDeviceRestorationShowsInitializingThenReadyWithoutOnboardingFlash() = runTest {
        val host = PairedHostRecord(
            hostDeviceId = "pc-delayed",
            hostName = "Delayed PC",
            hostPublicKeySpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEtest",
            tlsCertSha256 = "AA".repeat(32),
            endpoints = listOf("wss://192.168.1.50:5443/ws"),
            pairedAtUtc = "2026-12-01T10:00:00Z",
            revokedAtUtc = null
        )
        val delayedDispatcher = StandardTestDispatcher(testScheduler)
        val gateway = FakeModernizationGateway(initialHosts = listOf(host))
        val vm = NexusMainViewModel(gateway, delayedDispatcher)
        val observedStates = mutableListOf<StartupState>()
        val job = launch(testDispatcher) {
            vm.uiState.collect { observedStates.add(it.startupState) }
        }

        // Before delayed ioDispatcher completes, state must be INITIALIZING (never NEEDS_ONBOARDING)
        assertEquals(StartupState.INITIALIZING, vm.uiState.value.startupState)
        assertFalse(observedStates.contains(StartupState.NEEDS_ONBOARDING))

        advanceUntilIdle()
        assertEquals(StartupState.READY, vm.uiState.value.startupState)
        assertFalse(observedStates.contains(StartupState.NEEDS_ONBOARDING))

        job.cancel()
    }

    @Test
    fun offlineDeviceManualDisconnectAndThemeSwitchNeverTriggerOnboarding() = runTest {
        val host = PairedHostRecord(
            hostDeviceId = "pc-offline",
            hostName = "Offline PC",
            hostPublicKeySpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEtest",
            tlsCertSha256 = "AA".repeat(32),
            endpoints = listOf("wss://192.168.1.50:5443/ws"),
            pairedAtUtc = "2026-12-01T10:00:00Z",
            revokedAtUtc = null
        )
        val gateway = FakeModernizationGateway(initialHosts = listOf(host))
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        assertEquals(StartupState.READY, vm.uiState.value.startupState)

        // Manual disconnect and theme switches keep READY
        vm.disconnect()
        vm.setThemeMode(ThemeMode.LIGHT)
        vm.setThemeMode(ThemeMode.DARK)
        assertEquals(StartupState.READY, vm.uiState.value.startupState)

        job.cancel()
    }

    @Test
    fun previouslyDismissedOnboardingAndLastDeviceRemovalStayReady() = runTest {
        val host = PairedHostRecord(
            hostDeviceId = "pc-1",
            hostName = "PC 1",
            hostPublicKeySpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEtest",
            tlsCertSha256 = "AA".repeat(32),
            endpoints = listOf("wss://192.168.1.50:5443/ws"),
            pairedAtUtc = "2026-12-01T10:00:00Z",
            revokedAtUtc = null
        )
        val gateway = FakeModernizationGateway(
            initialHosts = listOf(host),
            initialOnboardingDismissed = true
        )
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        assertEquals(StartupState.READY, vm.uiState.value.startupState)

        // Removing the last paired device when onboarding was dismissed stays on READY (unpaired Home)
        vm.forgetHost("pc-1")
        assertTrue(vm.uiState.value.trustedHosts.isEmpty())
        assertEquals(StartupState.READY, vm.uiState.value.startupState)

        job.cancel()
    }

    @Test
    fun storageLoadFailureResolvesToReadyWithErrorInsteadOfOnboarding() = runTest {
        val gateway = FakeModernizationGateway(throwOnListHosts = true)
        val vm = NexusMainViewModel(gateway, testDispatcher)
        val job = launch(testDispatcher) { vm.uiState.collect() }

        assertTrue(vm.uiState.value.isInitialStateRestored)
        assertEquals(StartupState.READY, vm.uiState.value.startupState)
        assertTrue(vm.uiState.value.storageError != null)

        job.cancel()
    }

    private class FakeModernizationGateway(
        initialHosts: List<PairedHostRecord> = emptyList(),
        initialOnboardingDismissed: Boolean = false,
        private val throwOnListHosts: Boolean = false
    ) : NexusRuntimeGateway {
        private val hosts = initialHosts.toMutableList()
        val sessionSnapshotFlow = MutableStateFlow(SessionSnapshot())
        val discoveredHostsFlow = MutableStateFlow<List<DiscoveredHost>>(emptyList())
        val isDiscoveringFlow = MutableStateFlow(false)
        val coordinatorStatusFlow = MutableStateFlow(CoordinatorStatus())
        val diagnosticLogsFlow = MutableStateFlow<List<String>>(emptyList())
        val incomingMessagesFlow = MutableStateFlow<Pair<String, String>?>(null)
        val clipboardStatusFlow = MutableStateFlow(ClipboardSyncSnapshot())
        val notificationStatusFlow = MutableStateFlow(NotificationMirrorUiState())

        override val localDeviceId: String = "android-test-1"
        override val localDeviceName: String = "Test Phone"
        override val sessionSnapshot: StateFlow<SessionSnapshot> = sessionSnapshotFlow.asStateFlow()
        override val discoveredHosts: StateFlow<List<DiscoveredHost>> = discoveredHostsFlow.asStateFlow()
        override val isDiscovering: StateFlow<Boolean> = isDiscoveringFlow.asStateFlow()
        override val coordinatorStatus: StateFlow<CoordinatorStatus> = coordinatorStatusFlow.asStateFlow()
        override val diagnosticLogs: StateFlow<List<String>> = diagnosticLogsFlow.asStateFlow()
        override val incomingMessages: StateFlow<Pair<String, String>?> = incomingMessagesFlow.asStateFlow()
        override val clipboardStatus: StateFlow<ClipboardSyncSnapshot> = clipboardStatusFlow.asStateFlow()
        override val notificationMirrorStatus: StateFlow<NotificationMirrorUiState> = notificationStatusFlow.asStateFlow()

        override var isAutoConnectEnabled: Boolean = true
        override val isBackgroundConnectivityEnabled: Boolean = false
        override val isStartOnBootEnabled: Boolean = false
        override val isCompanionPresenceEnabled: Boolean = false
        override val isCompanionSupported: Boolean = false
        override var preferredHostDeviceId: String? = null
        override var isManualDisconnectActive: Boolean = false
        override var themeMode: ThemeMode = ThemeMode.SYSTEM
        override var isDoodlePatternEnabled: Boolean = true
        override var isDoodleInteractiveEnabled: Boolean = true
        override var isReducedMotionEnabled: Boolean = false
        override var isOnboardingDismissed: Boolean = initialOnboardingDismissed

        override fun listTrustedHosts(): List<PairedHostRecord> {
            if (throwOnListHosts) throw IllegalStateException("Keystore unavailable")
            return hosts.toList()
        }
        override fun removeTrustedHost(hostDeviceId: String) { hosts.removeAll { it.hostDeviceId == hostDeviceId } }
        override fun clearPrefsForHost(hostDeviceId: String) {}
        override fun setForeground(foreground: Boolean) {}
        override fun startDiscovery() {}
        override fun stopDiscovery() {}
        override fun refreshDiscovery() {}
        override fun setBackgroundConnectivityEnabled(enabled: Boolean) {}
        override fun setStartOnBootEnabled(enabled: Boolean) {}
        override fun setCompanionPresenceEnabled(enabled: Boolean) {}
        override fun setAutoReconnectEnabled(enabled: Boolean) {}
        override fun startPairing(qr: QrPairingPayload) {}
        override fun connectToPairedHost(host: PairedHostRecord, discoveredEndpoints: List<String>, enableAutoReconnect: Boolean) {}
        override fun disconnect(userInitiated: Boolean) {}
        override fun onHostForgotten(hostDeviceId: String) {}
        override fun sendChatMessage(text: String): Boolean = false
        override fun sendPing(): Boolean = false
        override fun appendDiagnosticLog(entry: String) {}
        override fun clearDiagnosticLogs() {}
    }
}
