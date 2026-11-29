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
 * Pure-Kotlin bounded registry for mDNS-discovered hosts, handling deduplication,
 * strict numeric LAN-only IPv4 filtering (without DNS resolution), and service removal.
 */
class DiscoveredHostRegistry(
    private val maxEntries: Int = MAX_DISCOVERED_HOSTS
) {
    private val entries = LinkedHashMap<String, DiscoveredHost>()

    companion object {
        const val MAX_DISCOVERED_HOSTS = 32
        const val DEFAULT_STALE_HOST_MS = 45_000L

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

        fun isPrivateLanIpv4Literal(host: String?): Boolean {
            if (host.isNullOrBlank()) return false
            val parts = host.split('.')
            if (parts.size != 4) return false
            val octets = IntArray(4)
            for (i in 0 until 4) {
                val p = parts[i]
                if (p.isEmpty() || p.length > 3 || (p.length > 1 && p.startsWith('0'))) return false
                val v = p.toIntOrNull() ?: return false
                if (v !in 0..255) return false
                octets[i] = v
            }
            val a = octets[0]
            val b = octets[1]
            return a == 10
                || (a == 172 && b in 16..31)
                || (a == 192 && b == 168)
        }

        fun isValidLanWssEndpoint(endpoint: String): Boolean {
            val uri = runCatching { URI(endpoint) }.getOrNull() ?: return false
            if (!uri.scheme.equals("wss", ignoreCase = true)) return false
            if (uri.port !in 1..65535) return false
            val path = uri.rawPath ?: ""
            if (path.isNotEmpty() && path != "/ws") return false
            return isPrivateLanIpv4Literal(uri.host)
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
        val iter = entries.entries.iterator()
        while (iter.hasNext()) {
            val existing = iter.next()
            if (existing.key != key && existing.value.serviceName == serviceName) {
                iter.remove()
            }
        }

        if (!entries.containsKey(key) && entries.size >= maxEntries) {
            val oldestKey = entries.values.minByOrNull { it.lastSeenAtMs }?.key
            if (oldestKey != null) {
                entries.remove(oldestKey)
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
    fun pruneStale(
        maxAgeMs: Long = DEFAULT_STALE_HOST_MS,
        nowMs: Long = System.currentTimeMillis()
    ): List<DiscoveredHost> {
        val cutoff = nowMs - maxAgeMs
        val iter = entries.entries.iterator()
        while (iter.hasNext()) {
            if (iter.next().value.lastSeenAtMs < cutoff) {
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
