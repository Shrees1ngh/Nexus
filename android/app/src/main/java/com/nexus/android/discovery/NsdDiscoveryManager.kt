package com.nexus.android.discovery

import android.content.Context
import android.net.ConnectivityManager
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
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors

/**
 * Discovers _nexus._tcp.local. hosts using Android's native NsdManager.
 * Uses registerServiceInfoCallback on API 34+ and serialized resolveService fallback on API 26-33.
 * All callbacks run on a dedicated worker executor; MulticastLock is acquired only when needed and released reliably.
 */
class NsdDiscoveryManager(
    context: Context,
    private val onStatusLog: (String) -> Unit = {},
    private val onNetworkAvailable: () -> Unit = {},
    private val onNetworkLost: () -> Unit = {}
) {
    companion object {
        const val SERVICE_TYPE = "_nexus._tcp."
    }

    private val appContext = context.applicationContext
    private val nsdManager = appContext.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val wifiManager = appContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val connectivityManager = appContext.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager

    private val registry = DiscoveredHostRegistry()
    private val _hosts = MutableStateFlow<List<DiscoveredHost>>(emptyList())
    val hosts: StateFlow<List<DiscoveredHost>> = _hosts.asStateFlow()

    private val _isDiscovering = MutableStateFlow(false)
    val isDiscovering: StateFlow<Boolean> = _isDiscovering.asStateFlow()

    private var worker: ExecutorService? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var discoveryListener: NsdManager.DiscoveryListener? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private val serviceInfoCallbacks = ConcurrentHashMap<String, Any>()
    private val resolveQueue = ArrayDeque<NsdServiceInfo>()
    private var isResolvingLegacy = false
    private val lock = Any()

    fun start() {
        synchronized(lock) {
            if (_isDiscovering.value) return
            _isDiscovering.value = true
            worker = Executors.newSingleThreadExecutor { r -> Thread(r, "nexus-nsd-worker").apply { isDaemon = true } }
            acquireMulticastLockIfNeeded()
            registerWifiCallback()
            startNsdDiscovery()
        }
    }

    fun stop() {
        synchronized(lock) {
            if (!_isDiscovering.value) return
            _isDiscovering.value = false

            unregisterWifiCallback()
            stopNsdDiscovery()
            releaseMulticastLock()
            resolveQueue.clear()
            isResolvingLegacy = false
            _hosts.value = registry.clear()

            worker?.shutdownNow()
            worker = null
        }
    }

    fun refresh() {
        stop()
        start()
    }

    private fun startNsdDiscovery() {
        val listener = object : NsdManager.DiscoveryListener {
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {
                onStatusLog("mDNS discovery start failed (code $errorCode).")
                runOnWorker {
                    synchronized(lock) {
                        _isDiscovering.value = false
                        releaseMulticastLock()
                    }
                }
            }

            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {
                onStatusLog("mDNS discovery stop failed (code $errorCode).")
            }

            override fun onDiscoveryStarted(serviceType: String) {
                onStatusLog("mDNS discovery active for _nexus._tcp.local.")
            }

            override fun onDiscoveryStopped(serviceType: String) {
                // Expected on stop()
            }

            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                runOnWorker {
                    if (!_isDiscovering.value) return@runOnWorker
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                        registerModernCallback(serviceInfo)
                    } else {
                        enqueueLegacyResolve(serviceInfo)
                    }
                }
            }

            override fun onServiceLost(serviceInfo: NsdServiceInfo) {
                runOnWorker {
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
    private fun registerModernCallback(serviceInfo: NsdServiceInfo) {
        val name = serviceInfo.serviceName
        if (serviceInfoCallbacks.containsKey(name)) return
        val exec = worker ?: return

        val callback = object : NsdManager.ServiceInfoCallback {
            override fun onServiceInfoCallbackRegistrationFailed(errorCode: Int) {
                serviceInfoCallbacks.remove(name)
            }

            override fun onServiceUpdated(updatedInfo: NsdServiceInfo) {
                handleResolvedService(updatedInfo)
            }

            override fun onServiceLost() {
                serviceInfoCallbacks.remove(name)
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
    private fun enqueueLegacyResolve(serviceInfo: NsdServiceInfo) {
        synchronized(lock) {
            if (!_isDiscovering.value) return
            resolveQueue.addLast(serviceInfo)
            if (!isResolvingLegacy) {
                processNextLegacyResolve()
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun processNextLegacyResolve() {
        val next = synchronized(lock) {
            if (!_isDiscovering.value || resolveQueue.isEmpty()) {
                isResolvingLegacy = false
                return
            }
            isResolvingLegacy = true
            resolveQueue.removeFirst()
        }

        runCatching {
            nsdManager.resolveService(next, object : NsdManager.ResolveListener {
                override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {
                    runOnWorker { processNextLegacyResolve() }
                }

                override fun onServiceResolved(serviceInfo: NsdServiceInfo) {
                    runOnWorker {
                        handleResolvedService(serviceInfo)
                        processNextLegacyResolve()
                    }
                }
            })
        }.onFailure {
            runOnWorker { processNextLegacyResolve() }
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

        _hosts.value = registry.upsert(
            serviceName = info.serviceName,
            hostDeviceId = deviceId,
            hostName = hostName,
            endpoints = endpoints
        )
    }

    private fun registerWifiCallback() {
        if (networkCallback != null) return
        // Do not require NET_CAPABILITY_INTERNET so LAN-only Wi-Fi and hotspot networks work.
        val req = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .build()
        var lastLinkSignature: String? = null
        val cb = object : ConnectivityManager.NetworkCallback() {
            override fun onLost(network: Network) {
                runOnWorker {
                    lastLinkSignature = null
                    _hosts.value = registry.clear()
                    onStatusLog("Wi-Fi disconnected; cleared discovered hosts.")
                    onNetworkLost()
                }
            }

            override fun onAvailable(network: Network) {
                runOnWorker {
                    if (_isDiscovering.value) {
                        onStatusLog("Wi-Fi connected; refreshing mDNS discovery.")
                        stopNsdDiscovery()
                        _hosts.value = registry.clear()
                        startNsdDiscovery()
                        onNetworkAvailable()
                    }
                }
            }

            override fun onLinkPropertiesChanged(network: Network, linkProperties: android.net.LinkProperties) {
                val sig = linkProperties.linkAddresses.joinToString(",") { it.address?.hostAddress ?: "" }
                runOnWorker {
                    if (lastLinkSignature != null && lastLinkSignature != sig && _isDiscovering.value) {
                        onStatusLog("Wi-Fi link properties changed; refreshing mDNS discovery.")
                        stopNsdDiscovery()
                        _hosts.value = registry.clear()
                        startNsdDiscovery()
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

    private fun runOnWorker(block: () -> Unit) {
        val exec = worker ?: return
        if (!exec.isShutdown) {
            runCatching { exec.execute(block) }
        }
    }
}
