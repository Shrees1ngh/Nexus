package com.nexus.android.di

import com.nexus.android.protocol.ConnectionState
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.util.concurrent.Executor
import java.util.concurrent.Executors

data class CoordinatorStatus(
    val isUiVisible: Boolean = false,
    val isBackgroundEnabled: Boolean = false,
    val isServiceRunning: Boolean = false,
    val isConnectivityActive: Boolean = false,
    val isDiscoveryActive: Boolean = false,
    val lastServiceStartError: String? = null
)

interface ConnectivityTarget {
    val currentConnectionState: ConnectionState
    val isAutoConnectEnabled: Boolean
    val preferredHostDeviceId: String?
    val isManualDisconnectActive: Boolean
    fun setManualDisconnectActive(active: Boolean)

    fun setTransportConnectivityActive(active: Boolean)
    fun disconnectTransport(userInitiated: Boolean)
    fun attemptPreferredAutoConnect()
    fun startDiscovery()
    fun stopDiscovery()
    fun startBackgroundService(): Boolean
    fun stopBackgroundService()
}

/**
 * Serializes UI visibility, background service ownership, discovery, and transport
 * connectivity onto a single coordinator without duplicating WebSocket or NSD instances.
 */
class ConnectionLifecycleCoordinator(
    private val target: ConnectivityTarget,
    initialBackgroundEnabled: Boolean,
    private val executor: Executor = Executors.newSingleThreadExecutor { r ->
        Thread(r, "nexus-lifecycle-coord").apply { isDaemon = true }
    }
) {
    private val lock = Any()
    private val _status = MutableStateFlow(
        CoordinatorStatus(isBackgroundEnabled = initialBackgroundEnabled)
    )
    val status: StateFlow<CoordinatorStatus> = _status.asStateFlow()

    private var isUiVisible = false
    private var isBackgroundEnabled = initialBackgroundEnabled
    private var isServiceRunning = false
    private var isConnectivityActive = false
    private var isDiscoveryActive = false
    private var serviceGeneration = 0L
    private var lastServiceStartError: String? = null

    fun onUiVisibilityChanged(visible: Boolean) {
        executor.execute {
            synchronized(lock) {
                isUiVisible = visible
                reconcileLocked(allowServiceStart = visible, triggerAutoConnect = visible)
            }
        }
    }

    fun setBackgroundEnabled(enabled: Boolean) {
        executor.execute {
            synchronized(lock) {
                isBackgroundEnabled = enabled
                if (enabled) {
                    lastServiceStartError = null
                }
                reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = enabled && isUiVisible)
            }
        }
    }

    fun onConnectionStateChanged(state: ConnectionState) {
        executor.execute {
            synchronized(lock) {
                if (state == ConnectionState.Revoked || state == ConnectionState.Failed) {
                    // Terminal failures stop background service retries cleanly.
                    reconcileLocked(allowServiceStart = false, triggerAutoConnect = false)
                } else {
                    reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = false)
                }
            }
        }
    }

    fun onExplicitConnectRequested() {
        executor.execute {
            synchronized(lock) {
                target.setManualDisconnectActive(false)
                lastServiceStartError = null
                reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = false)
            }
        }
    }

    fun onExplicitDisconnectRequested() {
        executor.execute {
            synchronized(lock) {
                target.setManualDisconnectActive(true)
                target.disconnectTransport(userInitiated = true)
                if (isServiceRunning) {
                    serviceGeneration++
                    isServiceRunning = false
                    target.stopBackgroundService()
                }
                reconcileLocked(allowServiceStart = false, triggerAutoConnect = false)
            }
        }
    }

    fun onServiceStarted(): Long {
        synchronized(lock) {
            isServiceRunning = true
            lastServiceStartError = null
            publishLocked()
            return serviceGeneration
        }
    }

    fun onServiceDestroyed(generation: Long? = null) {
        executor.execute {
            synchronized(lock) {
                if (generation != null && generation != serviceGeneration) {
                    return@execute
                }
                isServiceRunning = false
                reconcileLocked(allowServiceStart = false, triggerAutoConnect = false)
            }
        }
    }

    private fun reconcileLocked(allowServiceStart: Boolean, triggerAutoConnect: Boolean) {
        val connState = target.currentConnectionState
        val isTerminal = connState == ConnectionState.Revoked || connState == ConnectionState.Failed
        val manualDisconnect = target.isManualDisconnectActive

        val shouldServiceRun = isBackgroundEnabled && !manualDisconnect && !isTerminal &&
            (isServiceRunning || allowServiceStart)

        if (shouldServiceRun && !isServiceRunning && allowServiceStart) {
            val started = target.startBackgroundService()
            if (started) {
                serviceGeneration++
                isServiceRunning = true
                lastServiceStartError = null
            } else {
                lastServiceStartError = "Background service could not be started."
            }
        } else if (!shouldServiceRun && isServiceRunning) {
            serviceGeneration++
            isServiceRunning = false
            target.stopBackgroundService()
        }

        val shouldConnectivityBeActive = isUiVisible || (isBackgroundEnabled && isServiceRunning && !manualDisconnect && !isTerminal)

        if (shouldConnectivityBeActive && !isConnectivityActive) {
            isConnectivityActive = true
            target.setTransportConnectivityActive(true)
        } else if (!shouldConnectivityBeActive && isConnectivityActive) {
            isConnectivityActive = false
            target.setTransportConnectivityActive(false)
        }

        // Discovery battery optimization:
        // - Always discover while UI is visible.
        // - In background, only discover while not already PairedReady so endpoints can be recovered if needed.
        val shouldDiscover = isUiVisible ||
            (shouldConnectivityBeActive && connState != ConnectionState.PairedReady && !manualDisconnect && !isTerminal)

        if (shouldDiscover && !isDiscoveryActive) {
            isDiscoveryActive = true
            target.startDiscovery()
        } else if (!shouldDiscover && isDiscoveryActive) {
            isDiscoveryActive = false
            target.stopDiscovery()
        }

        if (triggerAutoConnect && shouldConnectivityBeActive &&
            target.isAutoConnectEnabled && !manualDisconnect &&
            connState == ConnectionState.Disconnected && target.preferredHostDeviceId != null
        ) {
            target.attemptPreferredAutoConnect()
        }

        publishLocked()
    }

    private fun publishLocked() {
        _status.value = CoordinatorStatus(
            isUiVisible = isUiVisible,
            isBackgroundEnabled = isBackgroundEnabled,
            isServiceRunning = isServiceRunning,
            isConnectivityActive = isConnectivityActive,
            isDiscoveryActive = isDiscoveryActive,
            lastServiceStartError = lastServiceStartError
        )
    }
}
