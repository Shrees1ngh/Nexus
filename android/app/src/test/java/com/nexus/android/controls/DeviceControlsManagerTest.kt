package com.nexus.android.controls

import com.nexus.android.protocol.DeviceAudioRoutes
import com.nexus.android.protocol.DeviceControlAckStatuses
import com.nexus.android.protocol.DeviceControlActions
import com.nexus.android.protocol.DeviceControlTargets
import com.nexus.android.protocol.DeviceControlsCommandAckPayload
import com.nexus.android.protocol.DeviceControlsCommandPayload
import com.nexus.android.protocol.DeviceControlsRequestPayload
import com.nexus.android.protocol.DeviceControlsRequestReasons
import com.nexus.android.protocol.DeviceControlsSharingStatuses
import com.nexus.android.protocol.DeviceControlsStatePayload
import com.nexus.android.protocol.DeviceControlsStatusPayload
import com.nexus.android.protocol.DeviceControlsStatusReasons
import com.nexus.android.protocol.DeviceRingModes
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

class DeviceControlsManagerTest {

    private val cleanups = mutableListOf<() -> Unit>()

    @After
    fun tearDown() {
        cleanups.forEach { runCatching { it() } }
        cleanups.clear()
    }

    private class FakeControlsGateway : DeviceControlsOsGateway {
        var writeSettingsGranted = false
        var dndAccessGranted = false
        var inCallRoutingSupported = false
        var torchSupported = true
        var torchAvailable = true
        var observing = false
        var mediaVolume = 7
        var mediaVolumeMax = 15
        var mediaMuted = false
        var brightnessPercent: Int? = 50
        var brightnessAuto: Boolean? = false
        var audioRoute = DeviceAudioRoutes.SPEAKER
        var dndEnabled = false
        var torchEnabled = false
        var ringMode = DeviceRingModes.NORMAL
        private var observerCallback: (() -> Unit)? = null
        val executedCommands = mutableListOf<String>()

        override fun isWriteSettingsGranted() = writeSettingsGranted
        override fun isDndAccessGranted() = dndAccessGranted

        override fun startObserving(onUpdated: () -> Unit): Boolean {
            observing = true
            observerCallback = onUpdated
            return true
        }

        override fun stopObserving() {
            observing = false
            observerCallback = null
        }

        fun fireOsChange() {
            observerCallback?.invoke()
        }

        override fun readState(): OsDeviceControlsSnapshot = OsDeviceControlsSnapshot(
            mediaVolume = mediaVolume,
            mediaVolumeMax = mediaVolumeMax,
            mediaMuted = mediaMuted,
            brightnessPercent = brightnessPercent,
            brightnessAuto = brightnessAuto,
            brightnessWritable = writeSettingsGranted,
            audioRoute = audioRoute,
            inCallRoutingSupported = inCallRoutingSupported,
            dndEnabled = dndEnabled,
            dndAccessGranted = dndAccessGranted,
            torchSupported = torchSupported,
            torchAvailable = torchAvailable,
            torchEnabled = torchEnabled,
            ringMode = ringMode
        )

        override fun executeCommand(
            target: String,
            action: String,
            intValue: Int?,
            boolValue: Boolean?,
            modeValue: String?
        ): DeviceControlExecutionResult {
            executedCommands.add("$target:$action")
            return when (target) {
                DeviceControlTargets.MEDIA_VOLUME -> {
                    when (action) {
                        DeviceControlActions.SET_PERCENT -> {
                            mediaVolume = ((intValue ?: 0) * mediaVolumeMax + 50) / 100
                            mediaMuted = mediaVolume == 0
                        }
                        DeviceControlActions.SET_BOOL -> mediaMuted = boolValue == true
                    }
                    DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                }
                DeviceControlTargets.BRIGHTNESS -> {
                    if (!writeSettingsGranted) {
                        DeviceControlExecutionResult(DeviceControlAckStatuses.PERMISSION_DENIED, "Modify system settings required.")
                    } else {
                        brightnessAuto = false
                        brightnessPercent = intValue
                        DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                    }
                }
                DeviceControlTargets.AUDIO_ROUTE -> {
                    if (!inCallRoutingSupported) {
                        DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Audio route switching requires an active call.")
                    } else {
                        audioRoute = if (audioRoute == DeviceAudioRoutes.SPEAKER) DeviceAudioRoutes.EARPIECE else DeviceAudioRoutes.SPEAKER
                        DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                    }
                }
                DeviceControlTargets.DND -> {
                    if (!dndAccessGranted) {
                        DeviceControlExecutionResult(DeviceControlAckStatuses.PERMISSION_DENIED, "Do Not Disturb access required.")
                    } else {
                        dndEnabled = if (action == DeviceControlActions.TOGGLE) !dndEnabled else (boolValue == true)
                        DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                    }
                }
                DeviceControlTargets.TORCH -> {
                    when {
                        !torchSupported -> DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "No camera flash")
                        !torchAvailable -> DeviceControlExecutionResult(DeviceControlAckStatuses.BUSY, "Camera flash is in use.")
                        else -> {
                            torchEnabled = if (action == DeviceControlActions.TOGGLE) !torchEnabled else (boolValue == true)
                            DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                        }
                    }
                }
                DeviceControlTargets.RING_MODE -> {
                    val targetMode = if (action == DeviceControlActions.SET_MODE) {
                        modeValue!!
                    } else {
                        when (ringMode) {
                            DeviceRingModes.NORMAL -> DeviceRingModes.VIBRATE
                            DeviceRingModes.VIBRATE -> if (dndAccessGranted) DeviceRingModes.SILENT else DeviceRingModes.NORMAL
                            else -> DeviceRingModes.NORMAL
                        }
                    }
                    if (targetMode == DeviceRingModes.SILENT && !dndAccessGranted) {
                        DeviceControlExecutionResult(DeviceControlAckStatuses.PERMISSION_DENIED, "Do Not Disturb access required for Silent.")
                    } else {
                        ringMode = targetMode
                        DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                    }
                }
                else -> DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)
            }
        }
    }

    private fun awaitTrue(timeoutMs: Long = 2000L, condition: () -> Boolean) {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (condition()) return
            Thread.sleep(20L)
        }
        assertTrue("Condition timed out after ${timeoutMs}ms", condition())
    }

    @Test
    fun defaultOptOutBlocksCommandsAndDoesNotObserveUntilEnabled() {
        val gw = FakeControlsGateway()
        val exec = Executors.newSingleThreadScheduledExecutor()
        val sent = CopyOnWriteArrayList<ProtocolEnvelope>()
        val enabled = AtomicBoolean(false)
        val peer = DeviceControlsPeer("pc-1", 10L, supported = true)
        val mgr = DeviceControlsManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { enabled.get() },
            scheduler = exec
        )
        cleanups.add { mgr.shutdown(); exec.shutdownNow() }

        mgr.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)

        assertFalse("Must not observe OS controls while opt-in is false", gw.observing)
        assertEquals(1, sent.size)
        val st = ProtocolJson.json.decodeFromJsonElement(DeviceControlsStatusPayload.serializer(), sent[0].payload!!)
        assertEquals(DeviceControlsSharingStatuses.DISABLED, st.status)

        // Command received while disabled returns DISABLED ack without invoking gateway
        val cmdPayload = ProtocolJson.json.encodeToJsonElement(
            DeviceControlsCommandPayload(DeviceControlTargets.TORCH, DeviceControlActions.TOGGLE)
        )
        mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_CONTROLS_COMMAND, "cmd-disabled", cmdPayload)
        exec.submit {}.get(3, TimeUnit.SECONDS)

        assertTrue(gw.executedCommands.isEmpty())
        val ackEnv = sent.last { it.type == MessageTypes.DEVICE_CONTROLS_COMMAND_ACK }
        assertEquals("cmd-disabled", ackEnv.replyTo)
        val ack = ProtocolJson.json.decodeFromJsonElement(DeviceControlsCommandAckPayload.serializer(), ackEnv.payload!!)
        assertEquals(DeviceControlAckStatuses.DISABLED, ack.status)

        // Enabling pushes enabled status + initial state
        enabled.set(true)
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)

        assertTrue(gw.observing)
        val enabledStatus = ProtocolJson.json.decodeFromJsonElement(
            DeviceControlsStatusPayload.serializer(),
            sent.last { it.type == MessageTypes.DEVICE_CONTROLS_STATUS }.payload!!
        )
        assertEquals(DeviceControlsSharingStatuses.ENABLED, enabledStatus.status)
        assertEquals(DeviceControlsStatusReasons.USER_ENABLED, enabledStatus.reason)
        assertTrue(sent.any { it.type == MessageTypes.DEVICE_CONTROLS_STATE })
    }

    @Test
    fun enforcesPermissionsCallAudioBusyTorchRingModesAndCoalescedSequences() {
        val gw = FakeControlsGateway().apply {
            writeSettingsGranted = false
            dndAccessGranted = false
            inCallRoutingSupported = false
            torchAvailable = true
        }
        val exec = Executors.newSingleThreadScheduledExecutor()
        val sent = CopyOnWriteArrayList<ProtocolEnvelope>()
        val peer = DeviceControlsPeer("pc-1", 11L, supported = true)
        var clockMs = 1_765_800_000_000L
        val mgr = DeviceControlsManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { true },
            nowMs = { clockMs },
            scheduler = exec
        )
        cleanups.add { mgr.shutdown(); exec.shutdownNow() }

        mgr.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)

        fun sendCmd(id: String, cmd: DeviceControlsCommandPayload): DeviceControlsCommandAckPayload {
            mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_CONTROLS_COMMAND, id, ProtocolJson.json.encodeToJsonElement(cmd))
            exec.submit {}.get(3, TimeUnit.SECONDS)
            val env = sent.last { it.type == MessageTypes.DEVICE_CONTROLS_COMMAND_ACK && it.replyTo == id }
            return ProtocolJson.json.decodeFromJsonElement(DeviceControlsCommandAckPayload.serializer(), env.payload!!)
        }

        // Media volume works immediately
        val volAck = sendCmd("c1", DeviceControlsCommandPayload(DeviceControlTargets.MEDIA_VOLUME, DeviceControlActions.SET_PERCENT, intValue = 80))
        assertEquals(DeviceControlAckStatuses.EXECUTED, volAck.status)
        assertEquals(12, gw.mediaVolume)

        // Brightness denied without WRITE_SETTINGS, then allowed once granted
        val brightDenied = sendCmd("c2", DeviceControlsCommandPayload(DeviceControlTargets.BRIGHTNESS, DeviceControlActions.SET_PERCENT, intValue = 70))
        assertEquals(DeviceControlAckStatuses.PERMISSION_DENIED, brightDenied.status)

        gw.writeSettingsGranted = true
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val brightOk = sendCmd("c3", DeviceControlsCommandPayload(DeviceControlTargets.BRIGHTNESS, DeviceControlActions.SET_PERCENT, intValue = 70))
        assertEquals(DeviceControlAckStatuses.EXECUTED, brightOk.status)
        assertEquals(70, gw.brightnessPercent)

        // Non-call audio route switch reports unsupported; active call toggles speaker
        val audioUnsupported = sendCmd("c4", DeviceControlsCommandPayload(DeviceControlTargets.AUDIO_ROUTE, DeviceControlActions.TOGGLE))
        assertEquals(DeviceControlAckStatuses.UNSUPPORTED, audioUnsupported.status)
        gw.inCallRoutingSupported = true
        val audioOk = sendCmd("c5", DeviceControlsCommandPayload(DeviceControlTargets.AUDIO_ROUTE, DeviceControlActions.TOGGLE))
        assertEquals(DeviceControlAckStatuses.EXECUTED, audioOk.status)
        assertEquals(DeviceAudioRoutes.EARPIECE, gw.audioRoute)

        // Silent mode & DND gated on NotificationPolicyAccess
        val silentDenied = sendCmd("c6", DeviceControlsCommandPayload(DeviceControlTargets.RING_MODE, DeviceControlActions.SET_MODE, modeValue = DeviceRingModes.SILENT))
        assertEquals(DeviceControlAckStatuses.PERMISSION_DENIED, silentDenied.status)
        val dndDenied = sendCmd("c7", DeviceControlsCommandPayload(DeviceControlTargets.DND, DeviceControlActions.TOGGLE))
        assertEquals(DeviceControlAckStatuses.PERMISSION_DENIED, dndDenied.status)

        gw.dndAccessGranted = true
        val dndOk = sendCmd("c8", DeviceControlsCommandPayload(DeviceControlTargets.DND, DeviceControlActions.SET_BOOL, boolValue = true))
        assertEquals(DeviceControlAckStatuses.EXECUTED, dndOk.status)
        assertTrue(gw.dndEnabled)

        // Torch busy while camera holds flash
        gw.torchAvailable = false
        val torchBusy = sendCmd("c9", DeviceControlsCommandPayload(DeviceControlTargets.TORCH, DeviceControlActions.TOGGLE))
        assertEquals(DeviceControlAckStatuses.BUSY, torchBusy.status)

        // Rapid OS observer bursts coalesce after 120ms and preserve strictly increasing sequenceNumber
        val stateCountBefore = sent.count { it.type == MessageTypes.DEVICE_CONTROLS_STATE }
        gw.mediaVolume = 3
        gw.fireOsChange()
        gw.mediaVolume = 4
        gw.fireOsChange()
        awaitTrue { sent.count { it.type == MessageTypes.DEVICE_CONTROLS_STATE } > stateCountBefore }
        val coalescedState = ProtocolJson.json.decodeFromJsonElement(
            DeviceControlsStatePayload.serializer(),
            sent.last { it.type == MessageTypes.DEVICE_CONTROLS_STATE }.payload!!
        )
        assertEquals(4, coalescedState.mediaVolume)

        // Verify strictly monotonic sequenceNumber across all outbound status/state/ack frames
        val seqs = sent.mapNotNull { env ->
            when (env.type) {
                MessageTypes.DEVICE_CONTROLS_STATUS -> ProtocolJson.json.decodeFromJsonElement(DeviceControlsStatusPayload.serializer(), env.payload!!).sequenceNumber
                MessageTypes.DEVICE_CONTROLS_STATE -> ProtocolJson.json.decodeFromJsonElement(DeviceControlsStatePayload.serializer(), env.payload!!).sequenceNumber
                MessageTypes.DEVICE_CONTROLS_COMMAND_ACK -> ProtocolJson.json.decodeFromJsonElement(DeviceControlsCommandAckPayload.serializer(), env.payload!!).sequenceNumber
                else -> null
            }
        }
        assertTrue(seqs.zipWithNext().all { (a, b) -> b > a })

        // Manual refresh cooldown (2s) drops duplicate manual_refresh inside window, accepts after +2.5s
        val reqCountBefore = sent.count { it.type == MessageTypes.DEVICE_CONTROLS_STATE }
        mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_CONTROLS_REQUEST, "req-1", ProtocolJson.json.encodeToJsonElement(DeviceControlsRequestPayload(DeviceControlsRequestReasons.MANUAL_REFRESH)))
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val reqCountAfterFirst = sent.count { it.type == MessageTypes.DEVICE_CONTROLS_STATE }
        assertEquals(reqCountBefore + 1, reqCountAfterFirst)

        clockMs += 500L
        mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_CONTROLS_REQUEST, "req-2", ProtocolJson.json.encodeToJsonElement(DeviceControlsRequestPayload(DeviceControlsRequestReasons.MANUAL_REFRESH)))
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertEquals(reqCountAfterFirst, sent.count { it.type == MessageTypes.DEVICE_CONTROLS_STATE })

        clockMs += 2_500L
        mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_CONTROLS_REQUEST, "req-3", ProtocolJson.json.encodeToJsonElement(DeviceControlsRequestPayload(DeviceControlsRequestReasons.MANUAL_REFRESH)))
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertEquals(reqCountAfterFirst + 1, sent.count { it.type == MessageTypes.DEVICE_CONTROLS_STATE })

        // Disconnect stops observing
        mgr.onSessionChanged(null)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertFalse(gw.observing)
    }
}
