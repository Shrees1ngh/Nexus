package com.nexus.android.discovery

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import androidx.annotation.RequiresApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.net.InetAddress
import java.net.NetworkInterface
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

enum class DiscoveryMode {
    STOPPED,
    PASSIVE_UDP_ONLY,
    ACTIVE_FULL
}

/**
 * Discovers _nexus._tcp.local. hosts using Android's native NsdManager with lifecycle-generation
 * protection, bounded resolution queues, and reliable MulticastLock / callback cleanup.
 */
class NsdDiscoveryManager(
    context: Context,
    private val onStatusLog: (String) -> Unit = {},
    private val onNetworkAvailable: () -> Unit = {},
    private val onNetworkLost: () -> Unit = {},
    private val onTerminalDiscoveryFailure: (String) -> Unit = {}
) {
    companion object {
        const val SERVICE_TYPE = "_nexus._tcp."
        const val MAX_RESOLVE_QUEUE = 32
    }

    private val appContext = context.applicationContext
    private val nsdManager = appContext.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val wifiManager = appContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val connectivityManager = appContext.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager

    private val registry = DiscoveredHostRegistry()
    private val udpListener = UdpDiscoveryListener(
        onStatusLog = onStatusLog,
        onInstanceAnnouncement = { hostDeviceId, hostName, endpointUrl, instanceId ->
            runOnWorker {
                if (currentMode == DiscoveryMode.STOPPED) return@runOnWorker
                registry.pruneStale()
                _hosts.value = registry.upsert(
                    serviceName = hostName,
                    hostDeviceId = hostDeviceId,
                    hostName = hostName,
                    endpoints = listOf(endpointUrl),
                    source = DiscoverySource.UDP,
                    instanceId = instanceId
                )
            }
        },
        onTerminalFailure = onTerminalDiscoveryFailure
    )
    private val _hosts = MutableStateFlow<List<DiscoveredHost>>(emptyList())
    val hosts: StateFlow<List<DiscoveredHost>> = _hosts.asStateFlow()

    private val _isDiscovering = MutableStateFlow(false)
    val isDiscovering: StateFlow<Boolean> = _isDiscovering.asStateFlow()

    private val discoveryGeneration = AtomicLong(0L)
    private val callbackGeneration = AtomicLong(0L)
    private val worker: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "nexus-nsd-worker").apply { isDaemon = true }
    }
    private var pruneFuture: ScheduledFuture<*>? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var discoveryListener: NsdManager.DiscoveryListener? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private val serviceInfoCallbacks = ConcurrentHashMap<String, Any>()
    private val resolveQueue = ArrayDeque<NsdServiceInfo>()
    private val activeWifiNetworks = HashSet<Network>()
    private var isResolvingLegacy = false
    @Volatile
    private var currentMode = DiscoveryMode.STOPPED
    private val lock = Any()

    fun start() {
        val gen = discoveryGeneration.incrementAndGet()
        runCatching {
            worker.execute { startInternal(gen) }
        }
    }

    fun startPassive() {
        val gen = discoveryGeneration.incrementAndGet()
        _isDiscovering.value = false
        runCatching {
            worker.execute { startPassiveInternal(gen) }
        }
    }

    fun stop() {
        val gen = discoveryGeneration.incrementAndGet()
        _isDiscovering.value = false
        runCatching {
            worker.execute { stopInternal(gen) }
        }
    }

    fun refresh() {
        val gen = discoveryGeneration.incrementAndGet()
        _isDiscovering.value = false
        runCatching {
            worker.execute {
                stopInternal(gen)
                startInternal(gen)
            }
        }
    }

    private fun startInternal(gen: Long) {
        synchronized(lock) {
            if (gen != discoveryGeneration.get()) return
            if (currentMode == DiscoveryMode.ACTIVE_FULL && discoveryListener != null) return
            currentMode = DiscoveryMode.ACTIVE_FULL
            _isDiscovering.value = true
            acquireMulticastLockIfNeeded()
            registerWifiCallback()
            if (discoveryListener == null) {
                startNsdDiscovery(gen)
            }
            udpListener.start()
            ensurePruneTimerLocked()
        }
    }

    private fun startPassiveInternal(gen: Long) {
        synchronized(lock) {
            if (gen != discoveryGeneration.get()) return
            if (currentMode == DiscoveryMode.PASSIVE_UDP_ONLY) return
            currentMode = DiscoveryMode.PASSIVE_UDP_ONLY
            _isDiscovering.value = false
            stopNsdDiscovery()
            releaseMulticastLock()
            resolveQueue.clear()
            isResolvingLegacy = false
            _hosts.value = registry.clear()
            registerWifiCallback()
            udpListener.start()
            ensurePruneTimerLocked()
        }
    }

    private fun stopInternal(gen: Long) {
        synchronized(lock) {
            if (gen != discoveryGeneration.get()) return
            currentMode = DiscoveryMode.STOPPED
            _isDiscovering.value = false
            pruneFuture?.cancel(false)
            pruneFuture = null
            udpListener.stop()
            unregisterWifiCallback()
            stopNsdDiscovery()
            releaseMulticastLock()
            resolveQueue.clear()
            activeWifiNetworks.clear()
            isResolvingLegacy = false
            _hosts.value = registry.clear()
        }
    }

    private fun ensurePruneTimerLocked() {
        if (pruneFuture != null) return
        pruneFuture = worker.scheduleWithFixedDelay({
            if (currentMode != DiscoveryMode.STOPPED) {
                _hosts.value = registry.pruneStale()
            }
        }, 15L, 15L, TimeUnit.SECONDS)
    }

    private fun startNsdDiscovery(gen: Long) {
        val listener = object : NsdManager.DiscoveryListener {
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {
                runOnWorker(gen) {
                    synchronized(lock) {
                        if (gen != discoveryGeneration.get()) return@runOnWorker
                        _isDiscovering.value = false
                        releaseMulticastLock()
                    }
                    onStatusLog("mDNS discovery start failed (code $errorCode).")
                }
            }

            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {
                if (gen == discoveryGeneration.get()) {
                    onStatusLog("mDNS discovery stop failed (code $errorCode).")
                }
            }

            override fun onDiscoveryStarted(serviceType: String) {
                if (_isDiscovering.value && gen == discoveryGeneration.get()) {
                    onStatusLog("mDNS discovery active for _nexus._tcp.local.")
                }
            }

            override fun onDiscoveryStopped(serviceType: String) {
                // Expected on stop()
            }

            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                runOnWorker(gen) {
                    if (!_isDiscovering.value || gen != discoveryGeneration.get()) return@runOnWorker
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                        registerModernCallback(gen, serviceInfo)
                    } else {
                        enqueueLegacyResolve(gen, serviceInfo)
                    }
                }
            }

            override fun onServiceLost(serviceInfo: NsdServiceInfo) {
                runOnWorker(gen) {
                    if (gen != discoveryGeneration.get()) return@runOnWorker
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                        unregisterModernCallback(serviceInfo.serviceName)
                    }
                    _hosts.value = registry.removeByServiceName(serviceInfo.serviceName)
                }
            }
        }

        discoveryListener = listener
        runCatching {
            nsdManager.discoverServices(SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
        }.onFailure { ex ->
            onStatusLog("Could not start mDNS discovery: ${ex.message}")
            discoveryListener = null
            _isDiscovering.value = false
            releaseMulticastLock()
        }
    }

    private fun stopNsdDiscovery() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            for ((_, cb) in serviceInfoCallbacks) {
                runCatching {
                    @Suppress("UNCHECKED_CAST")
                    nsdManager.unregisterServiceInfoCallback(cb as NsdManager.ServiceInfoCallback)
                }
            }
            serviceInfoCallbacks.clear()
        }

        discoveryListener?.let { listener ->
            runCatching { nsdManager.stopServiceDiscovery(listener) }
        }
        discoveryListener = null
    }

    @RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
    private fun registerModernCallback(gen: Long, serviceInfo: NsdServiceInfo) {
        val name = serviceInfo.serviceName
        if (serviceInfoCallbacks.containsKey(name)) return
        val exec = worker ?: return

        val callback = object : NsdManager.ServiceInfoCallback {
            override fun onServiceInfoCallbackRegistrationFailed(errorCode: Int) {
                serviceInfoCallbacks.remove(name)
            }

            override fun onServiceUpdated(updatedInfo: NsdServiceInfo) {
                if (gen != discoveryGeneration.get() || !_isDiscovering.value) return
                handleResolvedService(updatedInfo)
            }

            override fun onServiceLost() {
                serviceInfoCallbacks.remove(name)
                if (gen != discoveryGeneration.get() || !_isDiscovering.value) return
                _hosts.value = registry.removeByServiceName(name)
            }

            override fun onServiceInfoCallbackUnregistered() {
                serviceInfoCallbacks.remove(name)
            }
        }

        serviceInfoCallbacks[name] = callback
        runCatching {
            nsdManager.registerServiceInfoCallback(serviceInfo, exec, callback)
        }.onFailure {
            serviceInfoCallbacks.remove(name)
        }
    }

    @RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
    private fun unregisterModernCallback(serviceName: String) {
        val cb = serviceInfoCallbacks.remove(serviceName) as? NsdManager.ServiceInfoCallback ?: return
        runCatching { nsdManager.unregisterServiceInfoCallback(cb) }
    }

    @Suppress("DEPRECATION")
    private fun enqueueLegacyResolve(gen: Long, serviceInfo: NsdServiceInfo) {
        synchronized(lock) {
            if (!_isDiscovering.value || gen != discoveryGeneration.get()) return
            if (resolveQueue.size >= MAX_RESOLVE_QUEUE) {
                resolveQueue.removeFirst()
            }
            resolveQueue.addLast(serviceInfo)
            if (!isResolvingLegacy) {
                processNextLegacyResolve(gen)
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun processNextLegacyResolve(gen: Long) {
        val next = synchronized(lock) {
            if (!_isDiscovering.value || gen != discoveryGeneration.get() || resolveQueue.isEmpty()) {
                isResolvingLegacy = false
                return
            }
            isResolvingLegacy = true
            resolveQueue.removeFirst()
        }

        runCatching {
            nsdManager.resolveService(next, object : NsdManager.ResolveListener {
                override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {
                    runOnWorker(gen) { processNextLegacyResolve(gen) }
                }

                override fun onServiceResolved(serviceInfo: NsdServiceInfo) {
                    runOnWorker(gen) {
                        if (gen == discoveryGeneration.get() && _isDiscovering.value) {
                            handleResolvedService(serviceInfo)
                        }
                        processNextLegacyResolve(gen)
                    }
                }
            })
        }.onFailure {
            runOnWorker(gen) { processNextLegacyResolve(gen) }
        }
    }

    private fun handleResolvedService(info: NsdServiceInfo) {
        val port = info.port
        if (port !in 1..65535) return

        val addresses: List<InetAddress> = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            info.hostAddresses
        } else {
            @Suppress("DEPRECATION")
            listOfNotNull(info.host)
        }

        val endpoints = addresses
            .filter { DiscoveredHostRegistry.isPrivateLanIpv4(it) }
            .mapNotNull { it.hostAddress }
            .map { "wss://$it:$port/ws" }

        if (endpoints.isEmpty()) return

        val attrs = info.attributes
        val deviceId = attrs["id"]?.toString(Charsets.UTF_8)?.trim()
        val hostName = attrs["name"]?.toString(Charsets.UTF_8)?.trim() ?: info.serviceName
        val instanceId = attrs["instanceId"]?.toString(Charsets.UTF_8)?.trim()?.takeIf { it.isNotBlank() }

        _hosts.value = registry.upsert(
            serviceName = info.serviceName,
            hostDeviceId = deviceId,
            hostName = hostName,
            endpoints = endpoints,
            source = DiscoverySource.MDNS,
            instanceId = instanceId
        )
        onStatusLog("mDNS resolved $hostName: ${endpoints.joinToString()}")
    }

    private fun registerWifiCallback() {
        if (networkCallback != null) return
        val cbGen = callbackGeneration.incrementAndGet()
        val req = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .build()
        var lastLinkSignature: String? = null
        val cb = object : ConnectivityManager.NetworkCallback() {
            override fun onLost(network: Network) {
                runOnWorker {
                    if (cbGen != callbackGeneration.get() || currentMode == DiscoveryMode.STOPPED) return@runOnWorker
                    activeWifiNetworks.remove(network)
                    if (activeWifiNetworks.isNotEmpty() || hasActiveHotspotOrLanInterface()) {
                        if (hasActiveHotspotOrLanInterface()) {
                            onNetworkAvailable()
                        }
                        return@runOnWorker
                    }
                    lastLinkSignature = null
                    _hosts.value = registry.clear()
                    onStatusLog("Wi-Fi disconnected; cleared discovered hosts.")
                    onNetworkLost()
                }
            }

            override fun onAvailable(network: Network) {
                runOnWorker {
                    if (cbGen != callbackGeneration.get() || currentMode == DiscoveryMode.STOPPED) return@runOnWorker
                    activeWifiNetworks.add(network)
                    if (currentMode == DiscoveryMode.ACTIVE_FULL) {
                        onStatusLog("Wi-Fi connected; refreshing mDNS discovery.")
                        val discGen = discoveryGeneration.incrementAndGet()
                        stopNsdDiscovery()
                        _hosts.value = registry.clear()
                        startNsdDiscovery(discGen)
                    }
                    onNetworkAvailable()
                }
            }

            override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                val sig = linkProperties.linkAddresses.joinToString(",") { it.address?.hostAddress ?: "" }
                runOnWorker {
                    if (cbGen != callbackGeneration.get() || currentMode == DiscoveryMode.STOPPED) return@runOnWorker
                    if (lastLinkSignature != null && lastLinkSignature != sig) {
                        if (currentMode == DiscoveryMode.ACTIVE_FULL) {
                            onStatusLog("Wi-Fi link properties changed; refreshing mDNS discovery.")
                            val discGen = discoveryGeneration.incrementAndGet()
                            stopNsdDiscovery()
                            _hosts.value = registry.clear()
                            startNsdDiscovery(discGen)
                        }
                        onNetworkAvailable()
                    }
                    lastLinkSignature = sig
                }
            }
        }
        networkCallback = cb
        runCatching { connectivityManager.registerNetworkCallback(req, cb) }
    }

    private fun unregisterWifiCallback() {
        callbackGeneration.incrementAndGet()
        networkCallback?.let { cb ->
            runCatching { connectivityManager.unregisterNetworkCallback(cb) }
        }
        networkCallback = null
    }

    private fun acquireMulticastLockIfNeeded() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            return
        }
        if (multicastLock == null) {
            multicastLock = wifiManager.createMulticastLock("nexus_mdns_discovery").apply {
                setReferenceCounted(false)
            }
        }
        runCatching {
            if (multicastLock?.isHeld == false) {
                multicastLock?.acquire()
            }
        }
    }

    private fun releaseMulticastLock() {
        runCatching {
            if (multicastLock?.isHeld == true) {
                multicastLock?.release()
            }
        }
    }

    private fun hasActiveHotspotOrLanInterface(): Boolean {
        return runCatching {
            val ifaces = NetworkInterface.getNetworkInterfaces() ?: return false
            while (ifaces.hasMoreElements()) {
                val nif = ifaces.nextElement()
                if (!nif.isUp || nif.isLoopback || nif.isVirtual) continue
                val addrs = nif.inetAddresses
                while (addrs.hasMoreElements()) {
                    if (DiscoveredHostRegistry.isPrivateLanIpv4(addrs.nextElement())) {
                        return true
                    }
                }
            }
            false
        }.getOrDefault(false)
    }

    private fun runOnWorker(block: () -> Unit) {
        if (!worker.isShutdown) {
            runCatching { worker.execute(block) }
        }
    }

    private fun runOnWorker(gen: Long, block: () -> Unit) {
        if (!worker.isShutdown && gen == discoveryGeneration.get()) {
            runCatching { worker.execute(block) }
        }
    }
}
