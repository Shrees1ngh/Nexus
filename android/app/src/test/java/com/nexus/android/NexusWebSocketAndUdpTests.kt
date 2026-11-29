package com.nexus.android

import com.nexus.android.discovery.DiscoveredHostRegistry
import com.nexus.android.discovery.DiscoverySource
import com.nexus.android.discovery.UdpDiscoveryListener
import com.nexus.android.storage.AutoConnectPrefs
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

class NexusWebSocketAndUdpTests {
    @Test
    fun udpDiscoveryListenerReceivesPacketsDeterministicallyAfterRapidStopStart() {
        val portSocket = DatagramSocket(0)
        val port = portSocket.localPort
        portSocket.close()

        val listeningLatch = AtomicReference(CountDownLatch(1))
        val packetLatch = CountDownLatch(1)
        val received = mutableListOf<Triple<String, String, String>>()
        val logs = mutableListOf<String>()

        val listener = UdpDiscoveryListener(
            port = port,
            onAnnouncement = { id, name, url ->
                received.add(Triple(id, name, url))
                packetLatch.countDown()
            },
            onStatusLog = { logs.add(it) },
            maxRestartAttempts = 2,
            isAllowedSourceAddress = { true },
            validateLanEndpoint = false,
            onListening = { listeningLatch.get().countDown() }
        )

        repeat(3) {
            listeningLatch.set(CountDownLatch(1))
            listener.start()
            assertTrue("Listener must bind deterministically", listeningLatch.get().await(2, TimeUnit.SECONDS))
            listener.stop()
        }

        listeningLatch.set(CountDownLatch(1))
        listener.start()
        assertTrue("Listener must bind on final start", listeningLatch.get().await(2, TimeUnit.SECONDS))

        val json = """{"v":1,"id":"host-udp-1","name":"ASPIRE7","port":5443}""".toByteArray(Charsets.UTF_8)
        DatagramSocket().use { sender ->
            sender.send(DatagramPacket(json, json.size, InetAddress.getByName("127.0.0.1"), port))
        }

        assertTrue("Listener must receive UDP packet deterministically", packetLatch.await(2, TimeUnit.SECONDS))
        assertEquals("host-udp-1", received.first().first)
        assertEquals("ASPIRE7", received.first().second)
        listener.stop()
    }

    @Test
    fun discoveredHostRegistryMergesEndpointsPerSourceAndPrunesIndependently() {
        val registry = DiscoveredHostRegistry()
        registry.upsert(
            serviceName = "ASPIRE7",
            hostDeviceId = "h1",
            hostName = "ASPIRE7",
            endpoints = listOf("wss://192.168.1.10:5443/ws", "wss://192.168.43.10:5443/ws"),
            nowMs = 1_000L,
            source = DiscoverySource.MDNS
        )
        val merged = registry.upsert(
            serviceName = "ASPIRE7",
            hostDeviceId = "h1",
            hostName = "ASPIRE7",
            endpoints = listOf("wss://192.168.43.10:5443/ws"),
            nowMs = 50_000L,
            source = DiscoverySource.UDP
        )
        assertEquals(2, merged.single().endpoints.size)

        // Prune at 55s with 45s TTL -> MDNS (1s) expires, UDP (50s) remains!
        val afterPartialPrune = registry.pruneStale(maxAgeMs = 45_000L, nowMs = 55_000L)
        assertEquals(1, afterPartialPrune.size)
        assertEquals(listOf("wss://192.168.43.10:5443/ws"), afterPartialPrune.single().endpoints)

        // Prune at 100s -> UDP also expires
        val afterFullPrune = registry.pruneStale(maxAgeMs = 45_000L, nowMs = 100_000L)
        assertTrue(afterFullPrune.isEmpty())
    }

    @Test
    fun companionWakeupVerificationExpiresAfterTtlWithFakeClock() {
        var fakeNow = 1_000_000L
        val verifiedAt = fakeNow
        val ttl = 60_000L

        assertTrue(AutoConnectPrefs.isCompanionWakeupWindowValid(true, verifiedAt, fakeNow, ttl))
        fakeNow += 60_000L
        assertTrue(AutoConnectPrefs.isCompanionWakeupWindowValid(true, verifiedAt, fakeNow, ttl))
        fakeNow += 1L
        assertFalse(AutoConnectPrefs.isCompanionWakeupWindowValid(true, verifiedAt, fakeNow, ttl))
        assertFalse(AutoConnectPrefs.isCompanionWakeupWindowValid(false, verifiedAt, 1_000_000L, ttl))
    }
}
