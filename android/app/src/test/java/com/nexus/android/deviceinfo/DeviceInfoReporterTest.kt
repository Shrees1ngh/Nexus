package com.nexus.android.deviceinfo

import android.content.SharedPreferences
import android.os.BatteryManager
import com.nexus.android.di.CoordinatorStatus
import com.nexus.android.di.NexusRuntimeGateway
import com.nexus.android.discovery.DiscoveredHost
import com.nexus.android.notifications.CancelResult
import com.nexus.android.notifications.NotificationMirrorManager
import com.nexus.android.notifications.NotificationOsGateway
import com.nexus.android.notifications.NotificationPeer
import com.nexus.android.notifications.NotificationRecord
import com.nexus.android.protocol.DeviceBatteryHealthStates
import com.nexus.android.protocol.DeviceChargingStates
import com.nexus.android.protocol.DeviceInfoPayload
import com.nexus.android.protocol.DeviceInfoRequestPayload
import com.nexus.android.protocol.DeviceInfoStatusPayload
import com.nexus.android.protocol.DeviceInfoStatusReasons
import com.nexus.android.protocol.DeviceInfoStatuses
import com.nexus.android.protocol.DeviceNetworkTransports
import com.nexus.android.protocol.DevicePowerSources
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.NotificationMirrorStatuses
import com.nexus.android.protocol.NotificationPostPayload
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.QrPairingPayload
import com.nexus.android.storage.AutoConnectPrefs
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.ThemeMode
import com.nexus.android.transport.SessionSnapshot
import com.nexus.android.ui.state.NexusMainViewModel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.AbstractExecutorService
import java.util.concurrent.Callable
import java.util.concurrent.Delayed
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

class DeviceInfoReporterTest {

    private class ManualScheduledExecutorService : AbstractExecutorService(), ScheduledExecutorService {
        data class ScheduledTask(val delayMs: Long, val command: Runnable, var cancelled: Boolean = false) : ScheduledFuture<Any?> {
            override fun compareTo(other: Delayed?): Int = 0
            override fun getDelay(unit: TimeUnit): Long = delayMs
            override fun cancel(mayInterruptIfRunning: Boolean): Boolean {
                cancelled = true
                return true
            }
            override fun isCancelled(): Boolean = cancelled
            override fun isDone(): Boolean = cancelled
            override fun get(): Any? = null
            override fun get(timeout: Long, unit: TimeUnit): Any? = null
        }

        val tasks = mutableListOf<ScheduledTask>()
        override fun shutdown() {}
        override fun shutdownNow(): MutableList<Runnable> = mutableListOf()
        override fun isShutdown(): Boolean = false
        override fun isTerminated(): Boolean = false
        override fun awaitTermination(timeout: Long, unit: TimeUnit): Boolean = true
        override fun execute(command: Runnable) = command.run()

        override fun schedule(command: Runnable, delay: Long, unit: TimeUnit): ScheduledFuture<*> {
            val task = ScheduledTask(unit.toMillis(delay), command)
            tasks.add(task)
            return task
        }

        override fun <V> schedule(callable: Callable<V>, delay: Long, unit: TimeUnit): ScheduledFuture<V> =
            throw UnsupportedOperationException()

        override fun scheduleAtFixedRate(command: Runnable, initialDelay: Long, period: Long, unit: TimeUnit): ScheduledFuture<*> =
            throw UnsupportedOperationException()

        override fun scheduleWithFixedDelay(command: Runnable, initialDelay: Long, delay: Long, unit: TimeUnit): ScheduledFuture<*> =
            throw UnsupportedOperationException()

        fun runNextPending(): Boolean {
            val task = tasks.firstOrNull { !it.cancelled } ?: return false
            tasks.remove(task)
            task.command.run()
            return true
        }
    }

    private class FakeObservation : DeviceTelemetryObservation {
        var active = false
        var startCalls = 0
        var stopCalls = 0
        var callback: (() -> Unit)? = null

        override fun start(onChanged: () -> Unit) {
            startCalls++
            active = true
            callback = onChanged
        }

        override fun stop() {
            stopCalls++
            active = false
            callback = null
        }

        fun fireChanged() {
            callback?.invoke()
        }
    }

    private class ReporterFixture {
        var clockMs = 1_700_000_000_000L
        var peer: DeviceTelemetryPeer? = null
        val enabledHosts = mutableMapOf<String, Boolean>()
        var sendShouldSucceed = true
        val sentEnvelopes = mutableListOf<Pair<DeviceTelemetryPeer, ProtocolEnvelope>>()
        val observation = FakeObservation()
        val scheduler = ManualScheduledExecutorService()
        var currentSnapshot = DeviceTelemetrySnapshot(
            deviceName = "SM-A166P",
            manufacturer = "samsung",
            model = "SM-A166P",
            androidVersion = "15",
            sdkInt = 35,
            batteryPresent = true,
            batteryPercent = 82,
            chargingState = DeviceChargingStates.DISCHARGING,
            powerSource = DevicePowerSources.NONE,
            batteryHealth = DeviceBatteryHealthStates.GOOD,
            batteryTemperatureCelsius = 30.0,
            powerSaveMode = false,
            networkTransport = DeviceNetworkTransports.WIFI
        )

        val reporter = DeviceInfoReporter(
            provider = object : DeviceInfoProvider {
                override fun captureSnapshot(): DeviceTelemetrySnapshot = currentSnapshot
            },
            observation = observation,
            activePeer = { peer },
            sendSerializedEnvelope = { targetPeer, rawJson ->
                if (!sendShouldSucceed) return@DeviceInfoReporter false
                sentEnvelopes.add(targetPeer to ProtocolJson.json.decodeFromString<ProtocolEnvelope>(rawJson))
                true
            },
            isTelemetryEnabledForHost = { hostId -> enabledHosts[hostId] ?: true },
            nowMs = { clockMs },
            scheduler = scheduler
        )
    }

    private class InMemorySharedPreferences : SharedPreferences {
        val store = mutableMapOf<String, Any?>()
        var commitCount = 0

        override fun getAll(): MutableMap<String, *> = store.toMutableMap()
        override fun getString(key: String, defValue: String?): String? = store[key] as? String ?: defValue
        override fun getStringSet(key: String, defValues: MutableSet<String>?): MutableSet<String>? =
            @Suppress("UNCHECKED_CAST")
            (store[key] as? Set<String>)?.toMutableSet() ?: defValues
        override fun getInt(key: String, defValue: Int): Int = store[key] as? Int ?: defValue
        override fun getLong(key: String, defValue: Long): Long = store[key] as? Long ?: defValue
        override fun getFloat(key: String, defValue: Float): Float = store[key] as? Float ?: defValue
        override fun getBoolean(key: String, defValue: Boolean): Boolean = store[key] as? Boolean ?: defValue
        override fun contains(key: String): Boolean = store.containsKey(key)
        override fun registerOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) {}
        override fun unregisterOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) {}

        override fun edit(): SharedPreferences.Editor = object : SharedPreferences.Editor {
            val pending = mutableMapOf<String, Any?>()
            val removals = mutableSetOf<String>()
            var clearAll = false

            override fun putString(key: String, value: String?): SharedPreferences.Editor = apply { pending[key] = value }
            override fun putStringSet(key: String, values: MutableSet<String>?): SharedPreferences.Editor = apply {
                pending[key] = values?.toSet()
            }
            override fun putInt(key: String, value: Int): SharedPreferences.Editor = apply { pending[key] = value }
            override fun putLong(key: String, value: Long): SharedPreferences.Editor = apply { pending[key] = value }
            override fun putFloat(key: String, value: Float): SharedPreferences.Editor = apply { pending[key] = value }
            override fun putBoolean(key: String, value: Boolean): SharedPreferences.Editor = apply { pending[key] = value }
            override fun remove(key: String): SharedPreferences.Editor = apply { removals.add(key); pending.remove(key) }
            override fun clear(): SharedPreferences.Editor = apply { clearAll = true; pending.clear(); removals.clear() }
            override fun commit(): Boolean {
                commitCount++
                apply()
                return true
            }
            override fun apply() {
                if (clearAll) store.clear()
                removals.forEach { store.remove(it) }
                pending.forEach { (k, v) -> if (v == null) store.remove(k) else store[k] = v }
            }
        }
    }

    @Test
    fun pureBatteryMapperDistinguishesStandardApisFromOemUnavailableFields() {
        val full = AndroidDeviceInfoProvider.mapRawBatteryMetrics(
            deviceName = "SM-A166P\u0007",
            manufacturer = "samsung",
            model = "SM-A166P",
            androidVersion = "15",
            sdkInt = 35,
            hasBatteryIntent = true,
            batteryPresentExtra = true,
            level = 42,
            scale = 100,
            status = BatteryManager.BATTERY_STATUS_CHARGING,
            plugged = BatteryManager.BATTERY_PLUGGED_USB,
            health = BatteryManager.BATTERY_HEALTH_GOOD,
            hasTemperature = true,
            rawTempTenthsCelsius = 315,
            powerSaveMode = true,
            networkTransport = DeviceNetworkTransports.WIFI
        )
        assertEquals("SM-A166P", full.deviceName)
        assertEquals(42, full.batteryPercent)
        assertEquals(DeviceChargingStates.CHARGING, full.chargingState)
        assertEquals(DevicePowerSources.USB, full.powerSource)
        assertEquals(DeviceBatteryHealthStates.GOOD, full.batteryHealth)
        assertEquals(31.5, full.batteryTemperatureCelsius!!, 0.01)
        assertEquals(true, full.powerSaveMode)

        val batteryless = AndroidDeviceInfoProvider.mapRawBatteryMetrics(
            deviceName = "Android TV",
            manufacturer = "Generic",
            model = "Emulator",
            androidVersion = "15",
            sdkInt = 35,
            hasBatteryIntent = true,
            batteryPresentExtra = false,
            level = 50,
            scale = 100,
            status = BatteryManager.BATTERY_STATUS_UNKNOWN,
            plugged = BatteryManager.BATTERY_PLUGGED_AC,
            health = BatteryManager.BATTERY_HEALTH_UNKNOWN,
            hasTemperature = true,
            rawTempTenthsCelsius = -999,
            powerSaveMode = null,
            networkTransport = DeviceNetworkTransports.ETHERNET
        )
        assertEquals(false, batteryless.batteryPresent)
        assertNull(batteryless.batteryPercent)
        assertNull(batteryless.batteryTemperatureCelsius)
        assertEquals(DeviceChargingStates.UNKNOWN, batteryless.chargingState)
        assertEquals(DevicePowerSources.AC, batteryless.powerSource)
        assertEquals(DeviceBatteryHealthStates.UNKNOWN, batteryless.batteryHealth)

        val weirdScale = AndroidDeviceInfoProvider.mapRawBatteryMetrics(
            deviceName = "Device",
            manufacturer = null,
            model = null,
            androidVersion = "14",
            sdkInt = 34,
            hasBatteryIntent = true,
            batteryPresentExtra = null,
            level = -1,
            scale = 0,
            status = 999,
            plugged = 0,
            health = 999,
            hasTemperature = false,
            rawTempTenthsCelsius = 0,
            powerSaveMode = false,
            networkTransport = DeviceNetworkTransports.NONE
        )
        assertNull(weirdScale.batteryPercent)
        assertNull(weirdScale.batteryTemperatureCelsius)
        assertEquals(DevicePowerSources.NONE, weirdScale.powerSource)
        assertEquals(DeviceBatteryHealthStates.UNKNOWN, weirdScale.batteryHealth)
    }

    @Test
    fun lifecycleSendsSnapshotCoalescesThermalJitterAndCleansUpOnDisconnect() {
        val f = ReporterFixture()
        val peer1 = DeviceTelemetryPeer("host-1", session = 1L, supported = true)
        f.peer = peer1
        f.reporter.onSessionChanged(peer1)

        assertTrue(f.observation.active)
        assertEquals(1, f.sentEnvelopes.size)
        val snapEnv = f.sentEnvelopes[0].second
        assertEquals(MessageTypes.DEVICE_INFO_SNAPSHOT, snapEnv.type)
        val snapPayload = ProtocolJson.json.decodeFromJsonElement<DeviceInfoPayload>(snapEnv.payload!!)
        assertEquals(1L, snapPayload.sequenceNumber)
        assertEquals(82, snapPayload.batteryPercent)

        // Thermal micro-jitter (< 0.5C) must not wake radio or transmit
        f.clockMs += 5_000L
        f.currentSnapshot = f.currentSnapshot.copy(batteryTemperatureCelsius = 30.4)
        f.observation.fireChanged()
        assertEquals(1, f.sentEnvelopes.size)

        // Thermal >= 0.5C shift after cooldown sends immediately
        f.currentSnapshot = f.currentSnapshot.copy(batteryTemperatureCelsius = 30.5)
        f.observation.fireChanged()
        assertEquals(2, f.sentEnvelopes.size)
        val tempEnv = f.sentEnvelopes[1].second
        assertEquals(MessageTypes.DEVICE_INFO_UPDATE, tempEnv.type)

        // Rapid discrete change within 2s cooldown schedules single trailing flush
        f.clockMs += 500L
        f.currentSnapshot = f.currentSnapshot.copy(batteryPercent = 83, chargingState = DeviceChargingStates.CHARGING)
        f.observation.fireChanged()
        assertEquals(2, f.sentEnvelopes.size)

        f.clockMs += 1_500L
        assertTrue(f.scheduler.runNextPending())
        assertEquals(3, f.sentEnvelopes.size)
        val updateEnv = f.sentEnvelopes[2].second
        assertEquals(MessageTypes.DEVICE_INFO_UPDATE, updateEnv.type)
        val updatePayload = ProtocolJson.json.decodeFromJsonElement<DeviceInfoPayload>(updateEnv.payload!!)
        assertEquals(3L, updatePayload.sequenceNumber)
        assertEquals(83, updatePayload.batteryPercent)

        // Disconnect tears down OS observation immediately and resets session state
        f.peer = null
        f.reporter.onSessionChanged(null)
        assertFalse(f.observation.active)
        assertEquals(DeviceInfoStatuses.DISABLED, f.reporter.uiState.value.status)

        // Reconnect resets sequence back to 1
        val peer2 = DeviceTelemetryPeer("host-1", session = 2L, supported = true)
        f.peer = peer2
        f.reporter.onSessionChanged(peer2)
        assertTrue(f.observation.active)
        assertEquals(4, f.sentEnvelopes.size)
        val reconnectPayload = ProtocolJson.json.decodeFromJsonElement<DeviceInfoPayload>(f.sentEnvelopes[3].second.payload!!)
        assertEquals(1L, reconnectPayload.sequenceNumber)
    }

    @Test
    fun manualRefreshCorrelatesReplyToRespectsCooldownAndFailedSendDoesNotAdvanceSequence() {
        val f = ReporterFixture()
        val peer = DeviceTelemetryPeer("host-1", session = 1L, supported = true)
        f.peer = peer
        f.reporter.onSessionChanged(peer)
        assertEquals(1, f.sentEnvelopes.size)

        // Manual refresh succeeds with replyTo
        f.clockMs += 1_000L
        f.currentSnapshot = f.currentSnapshot.copy(batteryPercent = 85)
        f.reporter.handleIncomingControlMessage(
            peer = peer,
            type = MessageTypes.DEVICE_INFO_REQUEST,
            envelopeId = "req-101",
            payload = ProtocolJson.json.encodeToJsonElement(DeviceInfoRequestPayload("manual_refresh"))
        )
        assertEquals(2, f.sentEnvelopes.size)
        assertEquals("req-101", f.sentEnvelopes[1].second.replyTo)

        // Within 3s cooldown is dropped cleanly
        f.clockMs += 1_500L
        f.reporter.handleIncomingControlMessage(
            peer = peer,
            type = MessageTypes.DEVICE_INFO_REQUEST,
            envelopeId = "req-102",
            payload = ProtocolJson.json.encodeToJsonElement(DeviceInfoRequestPayload("manual_refresh"))
        )
        assertEquals(2, f.sentEnvelopes.size)

        // After cooldown, failed send must not advance sequenceNumber
        f.clockMs += 3_000L
        f.sendShouldSucceed = false
        f.currentSnapshot = f.currentSnapshot.copy(batteryPercent = 86)
        f.reporter.handleIncomingControlMessage(
            peer = peer,
            type = MessageTypes.DEVICE_INFO_REQUEST,
            envelopeId = "req-103",
            payload = ProtocolJson.json.encodeToJsonElement(DeviceInfoRequestPayload("manual_refresh"))
        )
        assertEquals(2, f.sentEnvelopes.size)

        // Next successful send allocates seq 3 (no skipped/corrupted sequence or lost telemetry)
        f.clockMs += 3_100L
        f.sendShouldSucceed = true
        f.reporter.handleIncomingControlMessage(
            peer = peer,
            type = MessageTypes.DEVICE_INFO_REQUEST,
            envelopeId = "req-104",
            payload = ProtocolJson.json.encodeToJsonElement(DeviceInfoRequestPayload("manual_refresh"))
        )
        assertEquals(3, f.sentEnvelopes.size)
        val recoveredPayload = ProtocolJson.json.decodeFromJsonElement<DeviceInfoPayload>(f.sentEnvelopes[2].second.payload!!)
        assertEquals(3L, recoveredPayload.sequenceNumber)
        assertEquals(86, recoveredPayload.batteryPercent)
    }

    @Test
    fun privacyOptOutPersistsPerHostAcrossRestartAndCleansUpOnForgetWithoutBreakingFeature9() {
        val prefsBackend = InMemorySharedPreferences()
        val prefs = AutoConnectPrefs(prefsBackend)
        prefs.setNotificationMirrorForHost("host-a", true)
        prefs.setNotificationMirrorForHost("host-b", true)
        prefs.setDeviceTelemetryEnabledForHost("host-a", false)
        assertTrue(prefsBackend.commitCount >= 1)
        assertFalse(prefs.isDeviceTelemetryEnabledForHost("host-a"))
        assertTrue(prefs.isDeviceTelemetryEnabledForHost("host-b"))

        // Recreate AutoConnectPrefs simulating full app restart
        val reloadedPrefs = AutoConnectPrefs(prefsBackend)
        assertFalse(reloadedPrefs.isDeviceTelemetryEnabledForHost("host-a"))
        assertTrue(reloadedPrefs.isDeviceTelemetryEnabledForHost("host-b"))

        // Opted-out host must never start OS listeners or leak telemetry
        val sent = mutableListOf<ProtocolEnvelope>()
        val obs = FakeObservation()
        var active: DeviceTelemetryPeer? = DeviceTelemetryPeer("host-a", 10L, supported = true)
        val reporter = DeviceInfoReporter(
            provider = object : DeviceInfoProvider {
                override fun captureSnapshot() = DeviceTelemetrySnapshot(
                    "Phone", "Mfg", "Model", "15", 35, true, 77,
                    DeviceChargingStates.DISCHARGING, DevicePowerSources.NONE,
                    DeviceBatteryHealthStates.GOOD, 29.0, false, DeviceNetworkTransports.WIFI
                )
            },
            observation = obs,
            activePeer = { active },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(raw))
                true
            },
            isTelemetryEnabledForHost = reloadedPrefs::isDeviceTelemetryEnabledForHost,
            scheduler = ManualScheduledExecutorService()
        )

        reporter.onSessionChanged(active)
        assertFalse(obs.active)
        assertEquals(1, sent.size)
        assertEquals(MessageTypes.DEVICE_INFO_STATUS, sent[0].type)
        val status = ProtocolJson.json.decodeFromJsonElement<DeviceInfoStatusPayload>(sent[0].payload!!)
        assertEquals(DeviceInfoStatuses.DISABLED, status.status)
        assertEquals(DeviceInfoStatusReasons.SESSION_START, status.reason)

        // Incoming refresh request while opted out still refuses to emit battery data
        reporter.handleIncomingControlMessage(
            active!!,
            MessageTypes.DEVICE_INFO_REQUEST,
            "req-optout",
            ProtocolJson.json.encodeToJsonElement(DeviceInfoRequestPayload("manual_refresh"))
        )
        assertEquals(2, sent.size)
        assertEquals(MessageTypes.DEVICE_INFO_STATUS, sent[1].type)

        // Connect to host-b (opted in) -> immediately starts observation and sends snapshot for host-b
        active = DeviceTelemetryPeer("host-b", 11L, supported = true)
        reporter.onSessionChanged(active)
        assertTrue(obs.active)
        assertEquals(3, sent.size)
        assertEquals(MessageTypes.DEVICE_INFO_SNAPSHOT, sent[2].type)

        // Feature 9 NotificationMirrorManager coexistence remains completely isolated & functional
        val notifSent = mutableListOf<ProtocolEnvelope>()
        val notifPeer = NotificationPeer("host-b", 11L, supported = true)
        val notifMgr = NotificationMirrorManager(
            ownPackageName = "com.nexus.android",
            gateway = object : NotificationOsGateway {
                override fun isPermissionGranted() = true
                override fun isListenerBound() = true
                override fun getActiveNotificationsSnapshot(): List<NotificationRecord> = emptyList()
                override fun requestCancelNotification(key: String, activeRecord: NotificationRecord?) = CancelResult.ACCEPTED
                override fun requestRebind() {}
            },
            activePeer = { notifPeer },
            sendSerializedEnvelope = { _, raw ->
                notifSent.add(ProtocolJson.json.decodeFromString(raw))
                true
            },
            isMirroringEnabledForHost = reloadedPrefs::isNotificationMirrorEnabledForHost,
            isPausedProvider = { false },
            isHideContentProvider = { false },
            allowedPackagesProvider = { emptySet() },
            blockedPackagesProvider = { emptySet() },
            executor = ManualScheduledExecutorService(),
            scheduler = ManualScheduledExecutorService()
        )
        notifMgr.onSessionChanged(notifPeer)
        notifMgr.onNotificationPosted(
            NotificationRecord("0|pkg|1|0", "com.demo.app", "Demo", "Hi", "Body", null, 1_700_000_000_000L, true)
        )
        assertTrue(notifSent.any { it.type == MessageTypes.NOTIFICATION_POST })
        val postEnv = notifSent.first { it.type == MessageTypes.NOTIFICATION_POST }
        val postPayload = ProtocolJson.json.decodeFromJsonElement<NotificationPostPayload>(postEnv.payload!!)
        assertEquals(2L, postPayload.sequenceNumber)
        assertEquals(NotificationMirrorStatuses.CONNECTED, notifMgr.uiState.value.status)

        // clearForHost cleans up host-a preference back to default without harming host-b preferences
        reloadedPrefs.clearForHost("host-a")
        assertTrue(reloadedPrefs.isDeviceTelemetryEnabledForHost("host-a"))
        assertTrue(reloadedPrefs.isNotificationMirrorEnabledForHost("host-b"))
        assertNotNull(notifMgr.uiState.value)
    }

    @OptIn(ExperimentalCoroutinesApi::class)
    @Test
    fun androidViewModelProjectsPerHostTelemetryPrivacyAndStateChanges() {
        val dispatcher = UnconfinedTestDispatcher()
        Dispatchers.setMain(dispatcher)
        try {
            runTest(dispatcher) {
                val hosts = listOf(
                    PairedHostRecord("pc-1", "Desktop One", "pk", "AA".repeat(32), listOf("wss://192.168.1.10:5443/ws"), "2026-12-10T00:00:00Z"),
                    PairedHostRecord("pc-2", "Desktop Two", "pk", "BB".repeat(32), listOf("wss://192.168.1.11:5443/ws"), "2026-12-10T00:00:00Z")
                )
                val telemetryFlow = MutableStateFlow(DeviceTelemetryUiState())
                val enabledMap = mutableMapOf("pc-1" to true, "pc-2" to true)
                val gateway = object : NexusRuntimeGateway {
                    override val localDeviceId = "android-1"
                    override val localDeviceName = "SM-A166P"
                    override val sessionSnapshot = MutableStateFlow(SessionSnapshot())
                    override val discoveredHosts = MutableStateFlow(emptyList<DiscoveredHost>())
                    override val isDiscovering = MutableStateFlow(false)
                    override val coordinatorStatus = MutableStateFlow(CoordinatorStatus())
                    override val diagnosticLogs = MutableStateFlow(emptyList<String>())
                    override val incomingMessages = MutableStateFlow<Pair<String, String>?>(null)
                    override var isAutoConnectEnabled = true
                    override val isBackgroundConnectivityEnabled = false
                    override val isStartOnBootEnabled = false
                    override val isCompanionPresenceEnabled = false
                    override val isCompanionSupported = false
                    override var preferredHostDeviceId: String? = "pc-1"
                    override var isManualDisconnectActive = false
                    override var themeMode = ThemeMode.DARK
                    override val deviceTelemetryStatus: StateFlow<DeviceTelemetryUiState> = telemetryFlow.asStateFlow()
                    override fun isDeviceTelemetryEnabledForHost(hostId: String): Boolean = enabledMap[hostId] ?: true
                    override fun setDeviceTelemetryForHost(hostId: String, enabled: Boolean) {
                        enabledMap[hostId] = enabled
                    }
                    override fun listTrustedHosts(): List<PairedHostRecord> = hosts
                    override fun removeTrustedHost(hostDeviceId: String) {}
                    override fun clearPrefsForHost(hostDeviceId: String) { enabledMap.remove(hostDeviceId) }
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
                    override fun sendChatMessage(text: String) = false
                    override fun sendPing() = false
                    override fun appendDiagnosticLog(entry: String) {}
                    override fun clearDiagnosticLogs() {}
                }

                val vm = NexusMainViewModel(gateway, dispatcher)
                val job = launch(dispatcher) { vm.uiState.collect() }

                assertTrue(vm.uiState.value.deviceTelemetryEnabledForActiveHost)
                vm.setDeviceTelemetryForActiveHost(false)
                assertFalse(vm.uiState.value.deviceTelemetryEnabledForActiveHost)
                assertFalse(vm.uiState.value.deviceTelemetryEnabledByHostId["pc-1"] ?: true)
                assertTrue(vm.uiState.value.deviceTelemetryEnabledByHostId["pc-2"] ?: false)

                telemetryFlow.value = DeviceTelemetryUiState(activeHostId = "pc-2", peerSupportsTelemetry = true, isTransmitting = true)
                assertTrue(vm.uiState.value.deviceTelemetryState.isTransmitting)
                job.cancel()
                advanceUntilIdle()
            }
        } finally {
            Dispatchers.resetMain()
        }
    }
}
