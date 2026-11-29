package com.nexus.android

import com.nexus.android.di.CompanionPresenceState
import com.nexus.android.di.ConnectionLifecycleCoordinator
import com.nexus.android.di.ConnectivityTarget
import com.nexus.android.di.DiscoveredHostSnapshot
import com.nexus.android.protocol.ConnectionState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.Executor

class ConnectionLifecycleCoordinatorTests {
    private val directExecutor = Executor { it.run() }

    private class FakeTarget : ConnectivityTarget {
        override var currentConnectionState: ConnectionState = ConnectionState.Disconnected
        override var isTerminalSecurityFailure: Boolean = false
        override var isHostIntentionallyStopped: Boolean = false
        override var isCompanionWakeupVerified: Boolean = false
        override var companionAssociatedHostId: String? = "host-1"
        override var isAutoConnectEnabled: Boolean = true
        override var preferredHostDeviceId: String? = "host-1"
        var lastAutoConnectedHostId: String? = null
        private var manualDisconnect = false
        private var remoteDisconnect = false
        override val isManualDisconnectActive: Boolean
            get() = manualDisconnect
        override val isRemoteDisconnectActive: Boolean
            get() = remoteDisconnect

        var connectivityActive = false
        var discoveryActive = false
        var passiveDiscoveryActive = false
        var serviceRunning = false
        var startServiceCalls = 0
        var stopServiceCalls = 0
        var autoConnectCalls = 0
        var disconnectCalls = 0
        var allowStartService = true

        override fun setManualDisconnectActive(active: Boolean) {
            manualDisconnect = active
        }

        override fun setRemoteDisconnectActive(active: Boolean) {
            remoteDisconnect = active
        }

        override fun setTransportConnectivityActive(active: Boolean) {
            connectivityActive = active
            if (!active) currentConnectionState = ConnectionState.Disconnected
        }

        override fun disconnectTransport(userInitiated: Boolean) {
            disconnectCalls++
            currentConnectionState = ConnectionState.Disconnected
        }

        override fun attemptPreferredAutoConnect() {
            autoConnectCalls++
            lastAutoConnectedHostId = preferredHostDeviceId
            currentConnectionState = ConnectionState.PairedReady
        }

        override fun attemptAutoConnectToHost(hostDeviceId: String) {
            autoConnectCalls++
            lastAutoConnectedHostId = hostDeviceId
            currentConnectionState = ConnectionState.PairedReady
        }

        override fun startDiscovery() {
            discoveryActive = true
            passiveDiscoveryActive = false
        }

        override fun startPassiveDiscovery() {
            discoveryActive = false
            passiveDiscoveryActive = true
        }

        override fun stopDiscovery() {
            discoveryActive = false
            passiveDiscoveryActive = false
        }

        override fun startBackgroundService(): Boolean {
            startServiceCalls++
            if (!allowStartService) return false
            serviceRunning = true
            return true
        }

        override fun stopBackgroundService() {
            stopServiceCalls++
            serviceRunning = false
        }
    }

    @Test
    fun foregroundOnlyDisconnectsWhenUiLeavesForeground() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = false, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        assertTrue(target.connectivityActive)
        assertTrue(target.discoveryActive)
        assertFalse(target.serviceRunning)
        assertEquals(1, target.autoConnectCalls)

        coord.onUiVisibilityChanged(false)
        assertFalse(target.connectivityActive)
        assertFalse(target.discoveryActive)
        assertFalse(target.serviceRunning)
    }

    @Test
    fun backgroundOptInKeepsConnectionAliveWithoutDuplicatingServiceOrSockets() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = false, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        coord.setBackgroundEnabled(true)
        coord.onConnectionStateChanged(ConnectionState.PairedReady)
        assertTrue(target.serviceRunning)
        assertEquals(1, target.startServiceCalls)

        // Repeated UI visibility toggles do not start duplicate services or duplicate auto-connects
        coord.onUiVisibilityChanged(false)
        assertTrue(target.connectivityActive)
        assertTrue(target.serviceRunning)
        // Discovery pauses in background while PairedReady to save battery
        assertFalse(target.discoveryActive)

        coord.onUiVisibilityChanged(true)
        assertEquals(1, target.startServiceCalls)
        assertEquals(1, target.autoConnectCalls)
        assertTrue(target.discoveryActive)
    }

    @Test
    fun disablingBackgroundStopsServiceButPreservesForegroundConnection() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        assertTrue(target.serviceRunning)
        assertTrue(target.connectivityActive)

        coord.setBackgroundEnabled(false)
        assertFalse(target.serviceRunning)
        assertTrue(target.connectivityActive)
    }

    @Test
    fun explicitDisconnectStopsServiceAndSuppressesReconnect() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        assertTrue(target.serviceRunning)

        coord.onExplicitDisconnectRequested()
        assertTrue(target.isManualDisconnectActive)
        assertFalse(target.serviceRunning)
        assertEquals(1, target.disconnectCalls)

        coord.onUiVisibilityChanged(false)
        assertFalse(target.connectivityActive)
        assertFalse(target.serviceRunning)
    }

    @Test
    fun revocationStopsBackgroundServiceAndStaleServiceDestroyDoesNotKillNewerSession() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        val gen1 = coord.onServiceStarted()

        // Simulate explicit disconnect + fresh reconnect starting generation 2
        coord.onExplicitDisconnectRequested()
        coord.onExplicitConnectRequested()
        val gen2 = coord.onServiceStarted()
        assertTrue(gen2 > gen1)

        // Stale gen1 destruction must be ignored
        coord.onServiceDestroyed(gen1)
        assertTrue(coord.status.value.isServiceRunning)

        // Revocation stops background service cleanly
        target.currentConnectionState = ConnectionState.Revoked
        coord.onConnectionStateChanged(ConnectionState.Revoked)
        assertFalse(target.serviceRunning)
    }

    @Test
    fun backgroundServiceStartFailureHandledGracefully() {
        val target = FakeTarget().apply { allowStartService = false }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = false, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        coord.setBackgroundEnabled(true)

        assertFalse(coord.status.value.isServiceRunning)
        assertTrue(coord.status.value.lastServiceStartError != null)
        assertTrue(target.connectivityActive)
    }

    @Test
    fun discoveredPreferredHostTriggersReconnectUnlessTerminalOrManuallyDisconnected() {
        val target = FakeTarget().apply { isAutoConnectEnabled = false }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = false, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        assertEquals(0, target.autoConnectCalls)

        // Enable auto-connect while host was previously offline (Failed without terminal security failure)
        target.isAutoConnectEnabled = true
        target.currentConnectionState = ConnectionState.Failed
        target.isTerminalSecurityFailure = false
        coord.onDiscoveredHostsChanged(setOf("host-1"))
        assertEquals(1, target.autoConnectCalls)

        // Manual disconnect must suppress discovery-triggered reconnect
        coord.onExplicitDisconnectRequested()
        coord.onDiscoveredHostsChanged(setOf("host-1"))
        assertEquals(1, target.autoConnectCalls)

        // Terminal security failure (e.g. Revoked / pin mismatch) must never auto-reconnect
        target.setManualDisconnectActive(false)
        target.currentConnectionState = ConnectionState.Failed
        target.isTerminalSecurityFailure = true
        coord.onDiscoveredHostsChanged(setOf("host-1"))
        assertEquals(1, target.autoConnectCalls)
    }

    @Test
    fun companionPresenceRespectsManualDisconnectAndResumesAfterExplicitConnect() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        assertTrue(target.serviceRunning)

        // Explicit disconnect stops service and blocks companion presence callbacks
        coord.onExplicitDisconnectRequested()
        assertTrue(target.isManualDisconnectActive)
        assertFalse(target.serviceRunning)
        val autoCallsBefore = target.autoConnectCalls

        coord.onCompanionPresenceDetected()
        assertFalse(target.serviceRunning)
        assertEquals(autoCallsBefore, target.autoConnectCalls)

        // Explicit connect clears manual disconnect and allows companion presence again
        coord.onExplicitConnectRequested()
        assertFalse(target.isManualDisconnectActive)
        target.currentConnectionState = ConnectionState.Disconnected
        coord.onUiVisibilityChanged(false)
        coord.onCompanionPresenceDetected()
        assertTrue(target.serviceRunning)
        assertTrue(target.autoConnectCalls > autoCallsBefore)
    }

    @Test
    fun hostStoppingSuspendsBackgroundDiscoveryWithoutSettingManualDisconnect() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        coord.onConnectionStateChanged(ConnectionState.PairedReady)
        coord.onUiVisibilityChanged(false)
        assertTrue(target.serviceRunning)
        assertFalse(target.discoveryActive)

        // Windows Stop Host -> hostIntentionallyStopped = true, state = Disconnected
        target.isHostIntentionallyStopped = true
        target.currentConnectionState = ConnectionState.Disconnected
        coord.onConnectionStateChanged(ConnectionState.Disconnected)

        assertFalse(target.isManualDisconnectActive)
        assertFalse(target.discoveryActive)
        assertTrue(target.passiveDiscoveryActive)

        // When host restarts and is discovered (or UI returns), auto-connect resumes
        target.isHostIntentionallyStopped = false
        coord.onConnectionStateChanged(ConnectionState.Disconnected)
        assertTrue(target.discoveryActive)
        assertFalse(target.passiveDiscoveryActive)
        val before = target.autoConnectCalls
        coord.onDiscoveredHostsChanged(setOf("host-1"))
        assertEquals(before + 1, target.autoConnectCalls)
    }

    @Test
    fun companionStandbyStopsForegroundServiceWhenIdleAndResumesOnAppearance() {
        val target = FakeTarget().apply {
            isCompanionWakeupVerified = true
            companionAssociatedHostId = "host-1"
        }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        // UI visible -> service starts and connects
        coord.onUiVisibilityChanged(true)
        assertTrue(target.serviceRunning)

        // Host stops / goes offline while in background -> quiet standby stops foreground service
        target.isHostIntentionallyStopped = true
        target.currentConnectionState = ConnectionState.Disconnected
        coord.onUiVisibilityChanged(false)
        assertFalse(target.serviceRunning)

        // Companion presence appears -> wakes service and attempts auto-connect
        target.isHostIntentionallyStopped = false
        val before = target.autoConnectCalls
        coord.onCompanionPresenceDetected("host-1")
        assertTrue(target.serviceRunning)
        assertTrue(target.autoConnectCalls > before)

        // Companion presence lost / Bluetooth disabled -> restores foreground service fallback
        target.isCompanionWakeupVerified = false
        coord.onCompanionUnavailable()
        assertTrue(target.serviceRunning)
    }

    @Test
    fun companionDisappearedInQuietStandbyDoesNotStartForegroundService() {
        val target = FakeTarget().apply {
            isCompanionWakeupVerified = true
            companionAssociatedHostId = "host-1"
            preferredHostDeviceId = "host-1"
        }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        target.currentConnectionState = ConnectionState.Disconnected
        coord.onUiVisibilityChanged(false)
        assertFalse(target.serviceRunning)

        // PC disappears while verified & in quiet standby -> must NOT start service or discovery
        coord.onCompanionDisappeared()
        assertFalse(target.serviceRunning)
        assertFalse(target.discoveryActive)

        // Bluetooth off / unavailable -> clears verification and restores foreground-service fallback
        target.isCompanionWakeupVerified = false
        coord.onCompanionUnavailable()
        assertTrue(target.serviceRunning)
    }

    @Test
    fun bootRequestedRoutesThroughCoordinatorAndRespectsManualDisconnect() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onBootRequested()
        assertTrue(target.serviceRunning)
        assertEquals(1, target.autoConnectCalls)

        coord.onExplicitDisconnectRequested()
        assertFalse(target.serviceRunning)
        coord.onBootRequested()
        assertFalse(target.serviceRunning)
        assertEquals(1, target.autoConnectCalls)
    }

    @Test
    fun remoteExplicitDisconnectDoesNotSetManualDisconnectFlag() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        assertTrue(target.serviceRunning)

        coord.onRemoteExplicitDisconnectRequested()
        assertFalse(target.isManualDisconnectActive)
        assertTrue(target.isRemoteDisconnectActive)
        assertTrue("Service stays alive for passive discovery unless quiet standby applies", target.serviceRunning)
        assertFalse(target.discoveryActive)
        assertTrue(coord.status.value.isPassiveDiscoveryActive)

        coord.onExplicitConnectRequested()
        assertFalse(target.isRemoteDisconnectActive)
    }

    @Test
    fun failedStateRecoversOnCompanionPresenceWhileTerminalFailuresStayBlocked() {
        val target = FakeTarget().apply {
            isCompanionWakeupVerified = true
            companionAssociatedHostId = "host-1"
        }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        coord.onUiVisibilityChanged(false)
        target.currentConnectionState = ConnectionState.Failed
        target.isTerminalSecurityFailure = false
        val before = target.autoConnectCalls

        coord.onCompanionPresenceDetected("host-1")
        assertEquals(before + 1, target.autoConnectCalls)
        assertEquals("host-1", target.lastAutoConnectedHostId)

        // Terminal security failure must stay blocked
        target.currentConnectionState = ConnectionState.Failed
        target.isTerminalSecurityFailure = true
        coord.onCompanionPresenceDetected("host-1")
        assertEquals(before + 1, target.autoConnectCalls)
    }

    @Test
    fun companionMismatchAndUnverifiedRegistrationKeepForegroundFallbackActive() {
        val target = FakeTarget().apply {
            isCompanionWakeupVerified = false // Registered only, no actual presence event yet
            companionAssociatedHostId = "host-1"
            preferredHostDeviceId = "host-1"
        }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        coord.onUiVisibilityChanged(false)
        assertTrue(target.serviceRunning)

        // Verified wakeup, but associated host does not match preferred host -> keep fallback
        target.isCompanionWakeupVerified = true
        target.companionAssociatedHostId = "host-2"
        target.currentConnectionState = ConnectionState.Disconnected
        coord.onConnectionStateChanged(ConnectionState.Disconnected)
        assertTrue(target.serviceRunning)

        // Presence for host-2 connects specifically to host-2, not host-1
        coord.onCompanionPresenceDetected("host-2")
        assertEquals("host-2", target.lastAutoConnectedHostId)
    }

    @Test
    fun manualDisconnectStopsDiscoveryEvenWhileUiIsVisibleUnlessExplicitlyRequested() {
        val target = FakeTarget()
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = false, executor = directExecutor)

        coord.onUiVisibilityChanged(true)
        assertTrue(target.discoveryActive)

        coord.onExplicitDisconnectRequested()
        assertFalse(target.discoveryActive)

        coord.setExplicitDiscoveryRequested(true)
        assertTrue(target.discoveryActive)

        coord.setExplicitDiscoveryRequested(false)
        assertFalse(target.discoveryActive)
    }

    @Test
    fun lanFailureWhileBleRemainsPresentKeepsRecoveryActiveAndDoesNotDropToQuietStandby() {
        val target = FakeTarget().apply {
            isCompanionWakeupVerified = true
            companionAssociatedHostId = "host-1"
            preferredHostDeviceId = "host-1"
        }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        // Companion appearance received -> LAN connects
        coord.onCompanionPresenceDetected("host-1")
        assertEquals(CompanionPresenceState.PRESENT, coord.status.value.companionPresence)
        assertTrue(target.serviceRunning)

        target.currentConnectionState = ConnectionState.PairedReady
        coord.onConnectionStateChanged(ConnectionState.PairedReady)

        // Subsequent recoverable LAN failure + retry exhaustion (Failed, non-terminal)
        target.currentConnectionState = ConnectionState.Failed
        target.isTerminalSecurityFailure = false
        coord.onConnectionStateChanged(ConnectionState.Failed)

        // While BLE remains PRESENT, coordinator must NOT stop service/discovery into quiet standby!
        assertTrue("Foreground service must stay running while BLE is PRESENT and LAN failed", target.serviceRunning)
        assertTrue("Discovery must stay active while BLE is PRESENT and LAN failed", target.discoveryActive)
    }

    @Test
    fun remoteDisconnectKeepsPassiveDiscoveryAndDoesNotReconnectOnSameInstanceId() {
        val target = FakeTarget()
        var fakeNow = 10_000L
        val coord = ConnectionLifecycleCoordinator(
            target,
            initialBackgroundEnabled = true,
            executor = directExecutor,
            clockMs = { fakeNow }
        )

        coord.onUiVisibilityChanged(true)
        coord.onDiscoveredHostsUpdated(listOf(DiscoveredHostSnapshot("host-1", "inst-1")))
        val beforeConnects = target.autoConnectCalls

        // Remote explicit disconnect -> keeps passive discovery alive and prevents moto_freezer process freeze
        coord.onRemoteExplicitDisconnectRequested()
        assertFalse(target.isManualDisconnectActive)
        assertTrue(target.isRemoteDisconnectActive)
        assertTrue(target.serviceRunning)
        assertTrue(coord.status.value.isPassiveDiscoveryActive)

        // Host keeps announcing every 10s with the SAME instanceId -> NO reconnect!
        repeat(4) {
            fakeNow += 10_000L
            coord.onDiscoveredHostsUpdated(listOf(DiscoveredHostSnapshot("host-1", "inst-1")))
        }
        assertTrue(target.isRemoteDisconnectActive)
        assertEquals(beforeConnects, target.autoConnectCalls)

        // Also verify baselining when discovery was stopped prior to remote disconnect (instanceId initially null)
        coord.onExplicitConnectRequested()
        coord.onDiscoveredHostsUpdated(emptyList())
        coord.onRemoteExplicitDisconnectRequested()
        val baselineCalls = target.autoConnectCalls
        // First announcement baselines inst-a without reconnecting
        coord.onDiscoveredHostsUpdated(listOf(DiscoveredHostSnapshot("host-1", "inst-a")))
        assertTrue(target.isRemoteDisconnectActive)
        assertEquals(baselineCalls, target.autoConnectCalls)
        // New instanceId inst-b after host restart triggers reconnect!
        coord.onDiscoveredHostsUpdated(listOf(DiscoveredHostSnapshot("host-1", "inst-b")))
        assertFalse(target.isRemoteDisconnectActive)
        assertEquals(baselineCalls + 1, target.autoConnectCalls)
    }

    @Test
    fun remoteDisconnectRecoversOnNewInstanceIdOrAbsenceThenReappearOrBleCycle() {
        val target = FakeTarget()
        var fakeNow = 10_000L
        val coord = ConnectionLifecycleCoordinator(
            target,
            initialBackgroundEnabled = true,
            executor = directExecutor,
            clockMs = { fakeNow }
        )

        // 1) New instanceId signal clears remote disconnect and triggers auto-connect
        coord.onUiVisibilityChanged(true)
        coord.onDiscoveredHostsUpdated(listOf(DiscoveredHostSnapshot("host-1", "inst-1")))
        val baseCalls = target.autoConnectCalls
        coord.onRemoteExplicitDisconnectRequested()
        coord.onDiscoveredHostsUpdated(listOf(DiscoveredHostSnapshot("host-1", "inst-2")))
        assertFalse(target.isRemoteDisconnectActive)
        assertEquals(baseCalls + 1, target.autoConnectCalls)

        // 2) Host without instanceId: absent >= 25s then reappears -> clears remote disconnect
        coord.onRemoteExplicitDisconnectRequested()
        assertTrue(target.isRemoteDisconnectActive)
        coord.onDiscoveredHostsUpdated(emptyList())
        fakeNow += 30_000L
        coord.onDiscoveredHostsUpdated(emptyList())
        coord.onDiscoveredHostsUpdated(listOf(DiscoveredHostSnapshot("host-1", null)))
        assertFalse(target.isRemoteDisconnectActive)
        assertEquals(baseCalls + 2, target.autoConnectCalls)

        // 3) BLE disappeared -> BLE reappeared -> clears remote disconnect
        coord.onRemoteExplicitDisconnectRequested()
        assertTrue(target.isRemoteDisconnectActive)
        coord.onCompanionDisappeared()
        coord.onCompanionPresenceDetected("host-1")
        assertFalse(target.isRemoteDisconnectActive)
        assertEquals(baseCalls + 3, target.autoConnectCalls)
    }

    @Test
    fun bootRequestedHonoursQuietCompanionStandbyWhenVerifiedAndMatching() {
        val target = FakeTarget().apply {
            isCompanionWakeupVerified = true
            companionAssociatedHostId = "host-1"
            preferredHostDeviceId = "host-1"
        }
        val coord = ConnectionLifecycleCoordinator(target, initialBackgroundEnabled = true, executor = directExecutor)

        coord.onBootRequested()
        assertFalse("Boot with verified matching companion should stay in quiet standby", target.serviceRunning)
        assertEquals(0, target.autoConnectCalls)
    }
}
