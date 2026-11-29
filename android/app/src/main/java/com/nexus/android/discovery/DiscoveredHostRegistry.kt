package com.nexus.android.discovery

import java.net.Inet4Address
import java.net.InetAddress
import java.net.URI

enum class DiscoverySource {
    MDNS,
    UDP
}

data class DiscoveredHost(
    val key: String,
    val serviceName: String,
    val hostDeviceId: String?,
    val hostName: String,
    val endpoints: List<String>,
    val lastSeenAtMs: Long,
    val instanceId: String? = null
)

/**
 * Pure-Kotlin bounded registry for mDNS/UDP-discovered hosts, handling per-source endpoint
 * merging, independent per-source service names and lifetimes (UDP age-pruned, mDNS removed onServiceLost),
 * deduplication, and strict numeric LAN-only IPv4 filtering.
 */
class DiscoveredHostRegistry(
    private val maxEntries: Int = MAX_DISCOVERED_HOSTS
) {
    private data class HostEntryState(
        val key: String,
        val serviceName: String,
        val hostDeviceId: String?,
        val hostName: String,
        val endpointsBySource: MutableMap<DiscoverySource, List<String>> = mutableMapOf(),
        val lastSeenBySource: MutableMap<DiscoverySource, Long> = mutableMapOf(),
        val serviceNameBySource: MutableMap<DiscoverySource, String> = mutableMapOf(),
        val instanceIdBySource: MutableMap<DiscoverySource, String> = mutableMapOf()
    ) {
        fun toDiscoveredHost(): DiscoveredHost {
            val merged = (endpointsBySource[DiscoverySource.MDNS].orEmpty() +
                endpointsBySource[DiscoverySource.UDP].orEmpty()).distinct()
            val latestSeen = lastSeenBySource.values.maxOrNull() ?: 0L
            val latestSource = lastSeenBySource.maxByOrNull { it.value }?.key
            val resolvedInstanceId = latestSource?.let { instanceIdBySource[it] }
                ?: instanceIdBySource[DiscoverySource.UDP]
                ?: instanceIdBySource[DiscoverySource.MDNS]
            val resolvedServiceName = serviceNameBySource[DiscoverySource.MDNS]
                ?: serviceNameBySource[DiscoverySource.UDP]
                ?: serviceName
            return DiscoveredHost(
                key = key,
                serviceName = resolvedServiceName,
                hostDeviceId = hostDeviceId,
                hostName = hostName,
                endpoints = merged,
                lastSeenAtMs = latestSeen,
                instanceId = resolvedInstanceId
            )
        }
    }

    private val entries = LinkedHashMap<String, HostEntryState>()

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
        nowMs: Long = System.currentTimeMillis(),
        source: DiscoverySource = DiscoverySource.MDNS,
        instanceId: String? = null
    ): List<DiscoveredHost> {
        val validEndpoints = endpoints.distinct().filter { isValidLanWssEndpoint(it) }
        if (validEndpoints.isEmpty()) return snapshot()

        val key = if (!hostDeviceId.isNullOrBlank()) hostDeviceId else "svc:$serviceName"
        val iter = entries.entries.iterator()
        while (iter.hasNext()) {
            val existing = iter.next()
            if (existing.key != key &&
                (existing.value.serviceNameBySource[source] == serviceName || existing.value.serviceName == serviceName)
            ) {
                iter.remove()
            }
        }

        if (!entries.containsKey(key) && entries.size >= maxEntries) {
            val oldestKey = entries.values.minByOrNull { it.lastSeenBySource.values.maxOrNull() ?: 0L }?.key
            if (oldestKey != null) {
                entries.remove(oldestKey)
            }
        }

        val current = entries[key]
        val state = if (current != null) {
            HostEntryState(
                key = key,
                serviceName = if (source == DiscoverySource.MDNS) serviceName else current.serviceName,
                hostDeviceId = hostDeviceId?.takeIf { it.isNotBlank() } ?: current.hostDeviceId,
                hostName = hostName.ifBlank { current.hostName },
                endpointsBySource = current.endpointsBySource.toMutableMap(),
                lastSeenBySource = current.lastSeenBySource.toMutableMap(),
                serviceNameBySource = current.serviceNameBySource.toMutableMap(),
                instanceIdBySource = current.instanceIdBySource.toMutableMap()
            )
        } else {
            HostEntryState(
                key = key,
                serviceName = serviceName,
                hostDeviceId = hostDeviceId?.takeIf { it.isNotBlank() },
                hostName = hostName.ifBlank { serviceName }
            )
        }
        state.endpointsBySource[source] = validEndpoints
        state.lastSeenBySource[source] = nowMs
        state.serviceNameBySource[source] = serviceName
        val cleanInstanceId = instanceId?.trim()?.takeIf { it.isNotBlank() }
        if (cleanInstanceId != null) {
            state.instanceIdBySource[source] = cleanInstanceId
        }
        entries[key] = state
        return snapshot()
    }

    @Synchronized
    fun removeByServiceName(serviceName: String): List<DiscoveredHost> {
        val iter = entries.entries.iterator()
        while (iter.hasNext()) {
            val state = iter.next().value
            val matchesMdns = state.serviceNameBySource[DiscoverySource.MDNS] == serviceName ||
                (!state.serviceNameBySource.containsKey(DiscoverySource.MDNS) && state.serviceName == serviceName)
            if (matchesMdns) {
                state.endpointsBySource.remove(DiscoverySource.MDNS)
                state.lastSeenBySource.remove(DiscoverySource.MDNS)
                state.serviceNameBySource.remove(DiscoverySource.MDNS)
                state.instanceIdBySource.remove(DiscoverySource.MDNS)
                if (state.endpointsBySource.isEmpty()) {
                    iter.remove()
                }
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
            val state = iter.next().value
            // mDNS entries are removed explicitly via onServiceLost; only age-prune UDP entries.
            val expiredSources = state.lastSeenBySource
                .filter { (src, ts) -> src != DiscoverySource.MDNS && ts < cutoff }
                .keys
                .toList()
            for (src in expiredSources) {
                state.lastSeenBySource.remove(src)
                state.endpointsBySource.remove(src)
                state.serviceNameBySource.remove(src)
                state.instanceIdBySource.remove(src)
            }
            if (state.endpointsBySource.isEmpty()) {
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
    fun snapshot(): List<DiscoveredHost> = entries.values.map { it.toDiscoveredHost() }
}
