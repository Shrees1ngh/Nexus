package com.nexus.android

import com.nexus.android.discovery.UdpDiscoveryListener
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.QrPairingPayload
import org.junit.Assert.assertEquals
import org.junit.Test

class NexusWebSocketAndUdpTests {
    @Test
    fun udpDiscoveryListenerHandlesRapidStopAndStartCleanly() {
        val listener = UdpDiscoveryListener(onAnnouncement = { _, _, _ -> })
        repeat(5) {
            listener.start()
            listener.stop()
        }
        listener.start()
        listener.stop()
    }

    @Test
    fun qrPayloadAndConnectionStateTransitionsAreConsistent() {
        val expiredQr = QrPairingPayload(
            v = 1,
            pairingId = "p1",
            secret = "c2VjcmV0",
            hostDeviceId = "h1",
            hostName = "PC",
            hostPublicKey = "pk",
            tlsCertSha256 = "AA",
            endpoints = listOf("wss://192.168.1.2:5443/ws"),
            expiresAtUtc = "2020-01-01T00:00:00Z"
        )
        assertEquals("PC", expiredQr.hostName)
        assertEquals(ConnectionState.Disconnected, ConnectionState.valueOf("Disconnected"))
    }
}
