package com.nexus.android.discovery

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean

@Serializable
private data class UdpHostAnnouncement(
    val v: Int = 1,
    val id: String = "",
    val name: String = "",
    val port: Int = 0
)

/**
 * Bounded, rate-limited UDP listener (port 5444) complementing NsdManager mDNS discovery.
 * Particularly effective over Android Mobile Hotspot where mDNS multicast may be filtered.
 * All received metadata is treated as untrusted and filtered to private RFC 1918 IPv4 endpoints.
 */
class UdpDiscoveryListener(
    private val onAnnouncement: (hostDeviceId: String, hostName: String, endpointUrl: String) -> Unit,
    private val onStatusLog: (String) -> Unit = {}
) {
    companion object {
        const val ANNOUNCEMENT_PORT = 5444
        private const val MAX_PACKET_BYTES = 1024
        private const val MIN_INTERVAL_PER_IP_MS = 1000L
        private val json = Json { ignoreUnknownKeys = true }
    }

    private val running = AtomicBoolean(false)
    private var socket: DatagramSocket? = null
    private var thread: Thread? = null
    private val lastSeenByIp = ConcurrentHashMap<String, Long>()

    fun start() {
        if (!running.compareAndSet(false, true)) return
        thread = Thread({
            var sock: DatagramSocket? = null
            try {
                sock = DatagramSocket(null).apply {
                    reuseAddress = true
                    soTimeout = 2000
                    bind(InetSocketAddress(ANNOUNCEMENT_PORT))
                }
                socket = sock
                val buf = ByteArray(MAX_PACKET_BYTES)
                while (running.get()) {
                    val packet = DatagramPacket(buf, buf.size)
                    try {
                        sock.receive(packet)
                        handlePacket(packet)
                    } catch (_: java.net.SocketTimeoutException) {
                        // Periodic loop check
                    } catch (_: Exception) {
                        if (!running.get()) break
                    }
                }
            } catch (ex: Exception) {
                onStatusLog("UDP discovery listener unavailable: ${ex.message ?: "bind error"}")
            } finally {
                runCatching { sock?.close() }
                socket = null
                running.set(false)
            }
        }, "nexus-udp-discovery").apply {
            isDaemon = true
            start()
        }
    }

    fun stop() {
        running.set(false)
        runCatching { socket?.close() }
        socket = null
        thread = null
        lastSeenByIp.clear()
    }

    private fun handlePacket(packet: DatagramPacket) {
        val addr = packet.address as? Inet4Address ?: return
        if (!DiscoveredHostRegistry.isPrivateLanIpv4(addr)) return
        val ip = addr.hostAddress ?: return

        val now = System.currentTimeMillis()
        val prev = lastSeenByIp[ip]
        if (prev != null && now - prev < MIN_INTERVAL_PER_IP_MS) return
        lastSeenByIp[ip] = now
        if (lastSeenByIp.size > 64) {
            lastSeenByIp.entries.removeIf { now - it.value > 30_000L }
        }

        val raw = String(packet.data, 0, packet.length, Charsets.UTF_8)
        val msg = runCatching { json.decodeFromString<UdpHostAnnouncement>(raw) }.getOrNull() ?: return
        if (msg.v != 1 || msg.id.isBlank() || msg.port !in 1..65535) return

        val endpoint = "wss://$ip:${msg.port}/ws"
        if (!DiscoveredHostRegistry.isValidLanWssEndpoint(endpoint)) return
        onAnnouncement(msg.id.trim(), msg.name.trim().ifBlank { "Windows Host" }, endpoint)
    }
}
