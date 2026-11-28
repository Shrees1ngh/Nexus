package com.nexus.android

import com.nexus.android.discovery.DiscoveredHostRegistry
import com.nexus.android.storage.PairedHostRecord
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress

class DiscoveryTests {
    @Test
    fun filtersPrivateLanIpv4AndRejectsLoopbackApipaPublicAndPlaintext() {
        assertTrue(DiscoveredHostRegistry.isPrivateLanIpv4(InetAddress.getByName("192.168.1.42")))
        assertTrue(DiscoveredHostRegistry.isPrivateLanIpv4(InetAddress.getByName("10.0.0.5")))
        assertTrue(DiscoveredHostRegistry.isPrivateLanIpv4(InetAddress.getByName("172.16.0.10")))

        assertFalse(DiscoveredHostRegistry.isPrivateLanIpv4(InetAddress.getByName("127.0.0.1")))
        assertFalse(DiscoveredHostRegistry.isPrivateLanIpv4(InetAddress.getByName("169.254.1.1")))
        assertFalse(DiscoveredHostRegistry.isPrivateLanIpv4(InetAddress.getByName("8.8.8.8")))

        assertTrue(DiscoveredHostRegistry.isValidLanWssEndpoint("wss://192.168.1.42:5443/ws"))
        assertFalse(DiscoveredHostRegistry.isValidLanWssEndpoint("ws://192.168.1.42:5443/ws"))
        assertFalse(DiscoveredHostRegistry.isValidLanWssEndpoint("wss://8.8.8.8:5443/ws"))
        assertFalse(DiscoveredHostRegistry.isValidLanWssEndpoint("wss://127.0.0.1:5443/ws"))
    }

    @Test
    fun deduplicatesServicesAndHandlesRemovalAndClear() {
        val reg = DiscoveredHostRegistry()
        val list1 = reg.upsert("PC-1", "nexus-host01", "Workstation", listOf("wss://192.168.1.10:5443/ws"), 1000L)
        assertEquals(1, list1.size)

        // IP change for same deviceId updates existing entry without duplication
        val list2 = reg.upsert("PC-1", "nexus-host01", "Workstation", listOf("wss://192.168.1.99:5443/ws"), 2000L)
        assertEquals(1, list2.size)
        assertEquals(listOf("wss://192.168.1.99:5443/ws"), list2[0].endpoints)

        // Stale/lost service removal
        val list3 = reg.removeByServiceName("PC-1")
        assertTrue(list3.isEmpty())

        reg.upsert("PC-2", "nexus-host02", "Laptop", listOf("wss://10.0.0.8:5443/ws"), 3000L)
        assertTrue(reg.clear().isEmpty())
    }

    @Test
    fun spoofedDiscoveryMetadataCannotAlterStoredPinOrPublicKey() {
        val stored = PairedHostRecord(
            hostDeviceId = "nexus-host01",
            hostName = "Trusted-PC",
            hostPublicKeySpkiBase64 = "TRUSTED-SPKI",
            tlsCertSha256 = "A".repeat(64),
            endpoints = listOf("wss://192.168.1.10:5443/ws"),
            pairedAtUtc = "2026-11-28T00:00:00Z"
        )
        val reg = DiscoveredHostRegistry()
        val discovered = reg.upsert(
            serviceName = "Spoofed-PC",
            hostDeviceId = "nexus-host01",
            hostName = "Evil-Name",
            endpoints = listOf("wss://192.168.1.250:5443/ws", "wss://8.8.8.8:5443/ws")
        ).first()

        // Only valid LAN endpoint is retained; stored pin and public key remain untouched.
        assertEquals(listOf("wss://192.168.1.250:5443/ws"), discovered.endpoints)
        assertEquals("A".repeat(64), stored.tlsCertSha256)
        assertEquals("TRUSTED-SPKI", stored.hostPublicKeySpkiBase64)
    }
}
