package com.nexus.android.findphone

import com.nexus.android.protocol.FindPhoneAckStatuses
import com.nexus.android.protocol.FindPhoneActions
import com.nexus.android.protocol.FindPhoneCommandAckPayload
import com.nexus.android.protocol.FindPhoneCommandPayload
import com.nexus.android.protocol.FindPhonePeer
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class FindPhoneManagerTest {
    private class FakeAlarmGateway : FindPhoneAlarmGateway {
        var startCalls = 0
        var stopCalls = 0
        var active = false

        override fun startAlarm(flashTorch: Boolean): Boolean {
            startCalls++
            active = true
            return true
        }

        override fun stopAlarm() {
            stopCalls++
            active = false
        }
    }

    @Test
    fun `ring starts alarm, acks executed, and stop stops cleanly`() {
        val gw = FakeAlarmGateway()
        val peer = FindPhonePeer("pc-1", 1L, true)
        val sent = mutableListOf<ProtocolEnvelope>()
        val mgr = FindPhoneManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, json ->
                sent.add(ProtocolJson.json.decodeFromString(json))
                true
            },
            isEnabledForHost = { true }
        )

        val ringPayload = ProtocolJson.json.encodeToJsonElement(
            FindPhoneCommandPayload("s1", FindPhoneActions.RING, 45, true, "c1")
        )
        mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_FIND_COMMAND, "env-1", ringPayload)
        Thread.sleep(150)

        assertTrue(gw.active)
        assertEquals(1, gw.startCalls)
        assertTrue(mgr.uiState.value.isRinging)
        val ack = sent.firstOrNull { it.type == MessageTypes.DEVICE_FIND_COMMAND_ACK }
            ?.payload?.let { ProtocolJson.json.decodeFromJsonElement<FindPhoneCommandAckPayload>(it) }
        assertEquals(FindPhoneAckStatuses.EXECUTED, ack?.status)
        assertTrue(ack?.isRinging == true)

        val stopPayload = ProtocolJson.json.encodeToJsonElement(
            FindPhoneCommandPayload("s1", FindPhoneActions.STOP, 45, false, "c2")
        )
        mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_FIND_COMMAND, "env-2", stopPayload)
        Thread.sleep(150)

        assertFalse(gw.active)
        assertFalse(mgr.uiState.value.isRinging)
        mgr.shutdown()
    }

    @Test
    fun `ring rejected when host is opted out`() {
        val gw = FakeAlarmGateway()
        val peer = FindPhonePeer("pc-1", 1L, true)
        val sent = mutableListOf<ProtocolEnvelope>()
        val mgr = FindPhoneManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, json ->
                sent.add(ProtocolJson.json.decodeFromString(json))
                true
            },
            isEnabledForHost = { false }
        )

        val ringPayload = ProtocolJson.json.encodeToJsonElement(
            FindPhoneCommandPayload("s1", FindPhoneActions.RING, 30, false, "c1")
        )
        mgr.handleIncomingControlMessage(peer, MessageTypes.DEVICE_FIND_COMMAND, "env-1", ringPayload)
        Thread.sleep(150)

        assertEquals(0, gw.startCalls)
        val ack = sent.firstOrNull { it.type == MessageTypes.DEVICE_FIND_COMMAND_ACK }
            ?.payload?.let { ProtocolJson.json.decodeFromJsonElement<FindPhoneCommandAckPayload>(it) }
        assertEquals(FindPhoneAckStatuses.DISABLED, ack?.status)
        assertFalse(ack?.isRinging ?: true)
        mgr.shutdown()
    }
}
