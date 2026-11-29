package com.nexus.android.discovery

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean

@Serializable
private data class UdpHostAnnouncement(
    val v: Int = 1,
    val id: String = "",
    val name: String = "",
    val port: Int = 0,
    val instanceId: String = ""
)

/**
 * Bounded, rate-limited UDP listener (port 5444) complementing NsdManager mDNS discovery.
 * Particularly effective over Android Mobile Hotspot where mDNS multicast may be filtered.
 * All received metadata is treated as untrusted and filtered to private RFC 1918 IPv4 endpoints.
 */
class UdpDiscoveryListener(
    private val port: Int = ANNOUNCEMENT_PORT,
    private val onAnnouncement: (hostDeviceId: String, hostName: String, endpointUrl: String) -> Unit = { _, _, _ -> },
    private val onStatusLog: (String) -> Unit = {},
    private val maxRestartAttempts: Int = 3,
    private val isAllowedSourceAddress: (InetAddress) -> Boolean = DiscoveredHostRegistry::isPrivateLanIpv4,
    private val validateLanEndpoint: Boolean = true,
    private val onListening: () -> Unit = {},
    private val onInstanceAnnouncement: ((hostDeviceId: String, hostName: String, endpointUrl: String, instanceId: String?) -> Unit)? = null,
    private val onTerminalFailure: (String) -> Unit = {}
) {
    companion object {
        const val ANNOUNCEMENT_PORT = 5444
        private const val MAX_PACKET_BYTES = 1024
        private const val MIN_INTERVAL_PER_IP_MS = 1000L
        private const val MAX_TRACKED_IPS = 64
        private val json = Json { ignoreUnknownKeys = true }
    }

    private val running = AtomicBoolean(false)
    private val generation = java.util.concurrent.atomic.AtomicLong(0L)
    private var socket: DatagramSocket? = null
    private var thread: Thread? = null
    private val lastSeenByIp = ConcurrentHashMap<String, Long>()

    fun start() {
        val prevThread: Thread?
        val gen: Long
        synchronized(this) {
            if (running.get() && thread?.isAlive == true) return
            prevThread = thread
            gen = generation.incrementAndGet()
            running.set(true)
        }
        runCatching { prevThread?.join(250) }
        val newThread = Thread({
            var attempt = 0
            while (running.get() && gen == generation.get()) {
                var sock: DatagramSocket? = null
                try {
                    val bindPort = this@UdpDiscoveryListener.port
                    sock = DatagramSocket(null as java.net.SocketAddress?).apply {
                        reuseAddress = true
                        soTimeout = 2000
                        bind(InetSocketAddress(InetAddress.getByName("0.0.0.0"), bindPort))
                    }
                    synchronized(this) {
                        if (gen != generation.get() || !running.get()) {
                            runCatching { sock.close() }
                            return@Thread
                        }
                        socket = sock
                    }
                    onListening()
                    val buf = ByteArray(MAX_PACKET_BYTES)
                    while (running.get() && gen == generation.get()) {
                        val packet = DatagramPacket(buf, buf.size)
                        try {
                            sock.receive(packet)
                            attempt = 0
                            handlePacket(packet)
                        } catch (_: java.net.SocketTimeoutException) {
                            // Periodic loop check
                            attempt = 0
                        } catch (rxEx: Exception) {
                            if (!running.get() || gen != generation.get()) break
                            onStatusLog("UDP discovery receive error: ${rxEx.message ?: "socket closed"}")
                            break
                        }
                    }
                } catch (ex: Exception) {
                    if (gen == generation.get() && running.get()) {
                        onStatusLog("UDP discovery listener error (port=$port, attempt ${attempt + 1}): ${ex.message ?: "bind error"} @ ${ex.stackTrace.firstOrNull()}")
                    }
                } finally {
                    runCatching { sock?.close() }
                    synchronized(this) {
                        if (gen == generation.get() && socket === sock) {
                            socket = null
                        }
                    }
                }

                if (!running.get() || gen != generation.get()) break
                attempt++
                if (attempt > maxRestartAttempts) {
                    val failureMsg = "UDP discovery listener exhausted restart attempts."
                    onStatusLog(failureMsg)
                    onTerminalFailure(failureMsg)
                    break
                }
                runCatching { Thread.sleep((attempt * 1000L).coerceAtMost(3000L)) }
            }
            synchronized(this) {
                if (gen == generation.get()) {
                    socket = null
                    running.set(false)
                    thread = null
                }
            }
        }, "nexus-udp-discovery-$gen").apply {
            isDaemon = true
        }
        synchronized(this) {
            if (gen == generation.get() && running.get()) {
                thread = newThread
                newThread.start()
            }
        }
    }

    fun stop() {
        val threadToJoin: Thread?
        synchronized(this) {
            generation.incrementAndGet()
            running.set(false)
            runCatching { socket?.close() }
            socket = null
            threadToJoin = thread
            thread = null
        }
        runCatching { threadToJoin?.join(250) }
        lastSeenByIp.clear()
    }

    private fun handlePacket(packet: DatagramPacket) {
        val addr = packet.address as? Inet4Address ?: return
        if (!isAllowedSourceAddress(addr)) return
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
        if (validateLanEndpoint && !DiscoveredHostRegistry.isValidLanWssEndpoint(endpoint)) {
            return
        }
        val hostId = msg.id.trim()
        val hostName = msg.name.trim().ifBlank { "Windows Host" }
        val instanceId = msg.instanceId.trim().takeIf { it.isNotBlank() }
        onAnnouncement(hostId, hostName, endpoint)
        onInstanceAnnouncement?.invoke(hostId, hostName, endpoint, instanceId)
    }
}
