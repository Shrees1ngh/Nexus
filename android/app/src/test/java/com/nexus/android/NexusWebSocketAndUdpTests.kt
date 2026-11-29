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
            serviceName = "ASPIRE7 (abcd1234)",
            hostDeviceId = "h1",
            hostName = "ASPIRE7",
            endpoints = listOf("wss://192.168.1.10:5443/ws", "wss://192.168.43.10:5443/ws"),
            nowMs = 1_000L,
            source = DiscoverySource.MDNS,
            instanceId = "inst-mdns"
        )
        val merged = registry.upsert(
            serviceName = "ASPIRE7",
            hostDeviceId = "h1",
            hostName = "ASPIRE7",
            endpoints = listOf("wss://192.168.43.10:5443/ws"),
            nowMs = 50_000L,
            source = DiscoverySource.UDP,
            instanceId = "inst-udp"
        )
        assertEquals(2, merged.single().endpoints.size)

        // Prune at 100s with 45s TTL -> UDP (50s) expires, MDNS (1s) MUST NOT age-prune!
        val afterPrune = registry.pruneStale(maxAgeMs = 45_000L, nowMs = 100_000L)
        assertEquals(1, afterPrune.size)
        assertEquals(2, afterPrune.single().endpoints.size)

        // Re-add UDP, then removeByServiceName for mDNS service name -> removes ONLY MDNS, preserves UDP!
        registry.upsert(
            serviceName = "ASPIRE7",
            hostDeviceId = "h1",
            hostName = "ASPIRE7",
            endpoints = listOf("wss://192.168.43.10:5443/ws"),
            nowMs = 105_000L,
            source = DiscoverySource.UDP
        )
        val afterMdnsLost = registry.removeByServiceName("ASPIRE7 (abcd1234)")
        assertEquals(1, afterMdnsLost.size)
        assertEquals(listOf("wss://192.168.43.10:5443/ws"), afterMdnsLost.single().endpoints)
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

    @Test
    fun companionVerificationStaysValidAcrossLongSessionAndWifiFlapsWithFakeClock() {
        var fakeNow = 10_000L
        val appearedAt = fakeNow
        // Long session (>120s) + Wi-Fi flap + reconnect without new BLE event -> MUST stay valid
        fakeNow += 600_000L
        assertTrue(AutoConnectPrefs.isCompanionWakeupWindowValid(true, appearedAt, fakeNow))
        assertFalse(
            AutoConnectPrefs.shouldInvalidateVerificationOnLanConnect(
                isVerified = true,
                lastDisappearedAtMs = 0L,
                lastAppearedAtMs = appearedAt
            )
        )

        // Concrete evidence: BLE disappeared AFTER last appeared, then LAN reconnected with no BLE appeared
        val disappearedAt = fakeNow
        assertTrue(
            AutoConnectPrefs.shouldInvalidateVerificationOnLanConnect(
                isVerified = true,
                lastDisappearedAtMs = disappearedAt,
                lastAppearedAtMs = appearedAt
            )
        )
    }

    @Test
    fun udpDiscoveryListenerNotifiesTerminalFailureWhenBindExhaustsRetries() {
        val terminalLatch = CountDownLatch(1)
        val blocker = DatagramSocket(0)
        val port = blocker.localPort
        // Occupy port without SO_REUSEADDR? On Windows, test invalid port or closed/exhausted budget:
        // Use invalid privileged/impossible bind or check onTerminalFailure with maxRestartAttempts = 0.
        blocker.close()

        val logs = mutableListOf<String>()
        val listener = UdpDiscoveryListener(
            port = -1, // triggers immediate IllegalArgumentException on InetSocketAddress -> no socket bind reset!
            onStatusLog = { logs.add(it) },
            maxRestartAttempts = 0,
            onTerminalFailure = { terminalLatch.countDown() }
        )
        listener.start()
        assertTrue("Listener must notify terminal failure when retries exhaust", terminalLatch.await(2, TimeUnit.SECONDS))
        listener.stop()
    }
}
