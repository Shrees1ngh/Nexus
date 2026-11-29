package com.nexus.android

import com.nexus.android.discovery.DiscoveredHostRegistry
import com.nexus.android.discovery.UdpDiscoveryListener
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

class NexusWebSocketAndUdpTests {
    @Test
    fun udpDiscoveryListenerReceivesPacketsAfterRapidStopStartAndBindConflictRecovery() {
        val blocker = DatagramSocket(0, InetAddress.getByName("127.0.0.1"))
        val port = blocker.localPort
        assertTrue("Expected valid ephemeral port, got $port", port > 0)
        val logs = mutableListOf<String>()
        val received = mutableListOf<Triple<String, String, String>>()
        val latch = CountDownLatch(1)

        val listener = UdpDiscoveryListener(
            port = port,
            onAnnouncement = { id, name, url ->
                received.add(Triple(id, name, url))
                latch.countDown()
            },
            onStatusLog = { logs.add(it) },
            maxRestartAttempts = 3,
            isAllowedSourceAddress = { true }
        )

        // Start while port is blocked -> fails bind, then recovers once blocker closes
        listener.start()
        Thread.sleep(200)
        blocker.close()
        Thread.sleep(1300)

        // Rapid stop/start cycles then leave running and deliver a real UDP packet
        repeat(4) {
            listener.start()
            listener.stop()
        }
        listener.start()

        val json = """{"v":1,"id":"host-udp-1","name":"ASPIRE7","port":5443}""".toByteArray(Charsets.UTF_8)
        DatagramSocket().use { sender ->
            val deadline = System.currentTimeMillis() + 2000L
            while (latch.count > 0 && System.currentTimeMillis() < deadline) {
                sender.send(DatagramPacket(json, json.size, InetAddress.getByName("127.0.0.1"), port))
                if (latch.await(100, TimeUnit.MILLISECONDS)) break
            }
        }

        assertTrue("Listener must receive UDP packet after rapid stop/start; logs=$logs", latch.await(2, TimeUnit.SECONDS))
        assertEquals("host-udp-1", received.first().first)
        assertEquals("ASPIRE7", received.first().second)
        listener.stop()
    }

    @Test
    fun discoveredHostRegistryExpiresStaleHosts() {
        val registry = DiscoveredHostRegistry()
        registry.upsert("ASPIRE7", "h1", "ASPIRE7", listOf("wss://192.168.43.10:5443/ws"), nowMs = 1_000L)
        registry.upsert("FRESH", "h2", "FRESH", listOf("wss://192.168.43.11:5443/ws"), nowMs = 50_000L)

        val remaining = registry.pruneStale(maxAgeMs = 45_000L, nowMs = 55_000L)
        assertEquals(1, remaining.size)
        assertEquals("h2", remaining.first().hostDeviceId)
    }
}
