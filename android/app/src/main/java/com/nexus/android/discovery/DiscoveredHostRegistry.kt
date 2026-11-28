package com.nexus.android.discovery

import java.net.Inet4Address
import java.net.InetAddress
import java.net.URI

data class DiscoveredHost(
    val key: String,
    val serviceName: String,
    val hostDeviceId: String?,
    val hostName: String,
    val endpoints: List<String>,
    val lastSeenAtMs: Long
)

/**
 * Pure-Kotlin registry for mDNS-discovered hosts, handling deduplication,
 * strict LAN-only IPv4 filtering, and service removal without relying on blind timers.
 */
class DiscoveredHostRegistry {
    private val entries = LinkedHashMap<String, DiscoveredHost>()

    companion object {
        fun isPrivateLanIpv4(address: InetAddress?): Boolean {
            if (address !is Inet4Address) return false
            if (address.isLoopbackAddress || address.isLinkLocalAddress || address.isMulticastAddress || address.isAnyLocalAddress) {
                return false
            }
            val b = address.address
            val first = b[0].toInt() and 0xFF
            val second = b[1].toInt() and 0xFF
            return first == 10
                || (first == 172 && second in 16..31)
                || (first == 192 && second == 168)
        }

        fun isValidLanWssEndpoint(endpoint: String): Boolean {
            val uri = runCatching { URI(endpoint) }.getOrNull() ?: return false
            if (!uri.scheme.equals("wss", ignoreCase = true)) return false
            val host = uri.host ?: return false
            val addr = runCatching { InetAddress.getByName(host) }.getOrNull() ?: return false
            return isPrivateLanIpv4(addr)
        }
    }

    @Synchronized
    fun upsert(
        serviceName: String,
        hostDeviceId: String?,
        hostName: String,
        endpoints: List<String>,
        nowMs: Long = System.currentTimeMillis()
    ): List<DiscoveredHost> {
        val validEndpoints = endpoints.distinct().filter { isValidLanWssEndpoint(it) }
        if (validEndpoints.isEmpty()) return snapshot()

        val key = if (!hostDeviceId.isNullOrBlank()) hostDeviceId else "svc:$serviceName"
        // Remove any prior entry with same serviceName under a different key (deduplication)
        val iter = entries.entries.iterator()
        while (iter.hasNext()) {
            val existing = iter.next()
            if (existing.key != key && existing.value.serviceName == serviceName) {
                iter.remove()
            }
        }

        entries[key] = DiscoveredHost(
            key = key,
            serviceName = serviceName,
            hostDeviceId = hostDeviceId?.takeIf { it.isNotBlank() },
            hostName = hostName.ifBlank { serviceName },
            endpoints = validEndpoints,
            lastSeenAtMs = nowMs
        )
        return snapshot()
    }

    @Synchronized
    fun removeByServiceName(serviceName: String): List<DiscoveredHost> {
        val iter = entries.entries.iterator()
        while (iter.hasNext()) {
            if (iter.next().value.serviceName == serviceName) {
                iter.remove()
            }
        }
        return snapshot()
    }

    @Synchronized
    fun clear(): List<DiscoveredHost> {
        entries.clear()
        return emptyList()
    }

    @Synchronized
    fun snapshot(): List<DiscoveredHost> = entries.values.toList()
}
