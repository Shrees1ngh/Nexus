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
    val isTerminalSecurityFailure: Boolean
    val isHostIntentionallyStopped: Boolean
        get() = false
    val isCompanionWakeupVerified: Boolean
        get() = false
    val companionAssociatedHostId: String?
        get() = null
    val isAutoConnectEnabled: Boolean
    val preferredHostDeviceId: String?
    val isManualDisconnectActive: Boolean
    fun setManualDisconnectActive(active: Boolean)
    val isRemoteDisconnectActive: Boolean
        get() = false
    fun setRemoteDisconnectActive(active: Boolean) {}

    fun setTransportConnectivityActive(active: Boolean)
    fun disconnectTransport(userInitiated: Boolean)
    fun attemptPreferredAutoConnect()
    fun attemptAutoConnectToHost(hostDeviceId: String) = attemptPreferredAutoConnect()
    fun startDiscovery()
    fun startPassiveDiscovery() {}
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
    private var isPassiveDiscoveryActive = false
    private var isExplicitDiscoveryRequested = false
    private var serviceGeneration = 0L
    private var lastServiceStartError: String? = null

    fun onUiVisibilityChanged(visible: Boolean) {
        executor.execute {
            synchronized(lock) {
                isUiVisible = visible
                if (!visible) {
                    isExplicitDiscoveryRequested = false
                }
                reconcileLocked(allowServiceStart = visible, triggerAutoConnect = visible)
            }
        }
    }

    fun setExplicitDiscoveryRequested(requested: Boolean) {
        executor.execute {
            synchronized(lock) {
                isExplicitDiscoveryRequested = requested
                reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = false)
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
                if (state == ConnectionState.Revoked || (state == ConnectionState.Failed && target.isTerminalSecurityFailure)) {
                    // Terminal security failures stop background service retries cleanly.
                    reconcileLocked(allowServiceStart = false, triggerAutoConnect = false)
                } else {
                    reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = false)
                }
            }
        }
    }

    fun onDiscoveredHostsChanged(discoveredHostIds: Set<String>) {
        executor.execute {
            synchronized(lock) {
                val prefId = target.preferredHostDeviceId ?: return@execute
                if (!discoveredHostIds.contains(prefId)) return@execute
                if (!target.isAutoConnectEnabled || target.isManualDisconnectActive) return@execute
                if (target.isTerminalSecurityFailure) return@execute
                val state = target.currentConnectionState
                if (isConnectivityActive && (state == ConnectionState.Disconnected || state == ConnectionState.Failed)) {
                    target.attemptPreferredAutoConnect()
                }
            }
        }
    }

    fun onExplicitConnectRequested() {
        executor.execute {
            synchronized(lock) {
                target.setManualDisconnectActive(false)
                target.setRemoteDisconnectActive(false)
                lastServiceStartError = null
                reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = false)
            }
        }
    }

    fun onExplicitDisconnectRequested() {
        executor.execute {
            synchronized(lock) {
                isExplicitDiscoveryRequested = false
                target.setManualDisconnectActive(true)
                target.disconnectTransport(userInitiated = true)
                serviceGeneration++
                isServiceRunning = false
                target.stopBackgroundService()
                reconcileLocked(allowServiceStart = false, triggerAutoConnect = false)
            }
        }
    }

    fun onRemoteExplicitDisconnectRequested() {
        executor.execute {
            synchronized(lock) {
                isExplicitDiscoveryRequested = false
                target.setRemoteDisconnectActive(true)
                target.disconnectTransport(userInitiated = true)
                serviceGeneration++
                isServiceRunning = false
                target.stopBackgroundService()
                reconcileLocked(allowServiceStart = false, triggerAutoConnect = false)
            }
        }
    }

    fun onBootRequested() {
        executor.execute {
            synchronized(lock) {
                if (!isBackgroundEnabled || !target.isAutoConnectEnabled ||
                    target.isManualDisconnectActive || target.isRemoteDisconnectActive ||
                    target.isTerminalSecurityFailure
                ) {
                    return@execute
                }
                reconcileLocked(allowServiceStart = true, triggerAutoConnect = true)
            }
        }
    }

    fun onCompanionPresenceDetected(associatedHostId: String? = null) {
        executor.execute {
            synchronized(lock) {
                if (!isBackgroundEnabled || !target.isAutoConnectEnabled ||
                    target.isManualDisconnectActive || target.isRemoteDisconnectActive ||
                    target.isTerminalSecurityFailure
                ) {
                    return@execute
                }
                reconcileLocked(allowServiceStart = true, triggerAutoConnect = false)
                val state = target.currentConnectionState
                val canRecover = state == ConnectionState.Disconnected ||
                    (state == ConnectionState.Failed && !target.isTerminalSecurityFailure)
                val targetHostId = associatedHostId ?: target.preferredHostDeviceId
                if (isConnectivityActive && canRecover && targetHostId != null) {
                    target.attemptAutoConnectToHost(targetHostId)
                }
            }
        }
    }

    fun onCompanionDisappeared() {
        executor.execute {
            synchronized(lock) {
                reconcileLocked(
                    allowServiceStart = isUiVisible,
                    triggerAutoConnect = false
                )
            }
        }
    }

    fun onCompanionUnavailable() {
        executor.execute {
            synchronized(lock) {
                reconcileLocked(
                    allowServiceStart = isUiVisible || isBackgroundEnabled,
                    triggerAutoConnect = false
                )
            }
        }
    }

    fun onAutoConnectPreferencesChanged() {
        executor.execute {
            synchronized(lock) {
                reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = isUiVisible)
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
        val isTerminal = connState == ConnectionState.Revoked ||
            (connState == ConnectionState.Failed && target.isTerminalSecurityFailure)
        val manualDisconnect = target.isManualDisconnectActive || target.isRemoteDisconnectActive

        val companionMatchesPreferred = target.companionAssociatedHostId != null &&
            target.companionAssociatedHostId == target.preferredHostDeviceId

        val canUseQuietCompanionStandby = !isUiVisible &&
            !allowServiceStart &&
            target.isCompanionWakeupVerified &&
            companionMatchesPreferred &&
            (connState == ConnectionState.Disconnected ||
                connState == ConnectionState.Failed ||
                target.isHostIntentionallyStopped)

        val shouldServiceRun = isBackgroundEnabled && !manualDisconnect && !isTerminal &&
            !canUseQuietCompanionStandby &&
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
        // - Run full discovery when explicitly requested in UI, or when UI is visible without manual disconnect.
        // - In background, suspend active mDNS/MulticastLock when PairedReady or host intentionally stopped,
        //   but retain lightweight passive UDP listening while waiting for a stopped host to start again.
        val shouldDiscover = (isExplicitDiscoveryRequested && isUiVisible) ||
            (isUiVisible && !manualDisconnect && !isTerminal) ||
            (shouldConnectivityBeActive &&
                connState != ConnectionState.PairedReady &&
                !target.isHostIntentionallyStopped &&
                !manualDisconnect &&
                !isTerminal)

        val shouldPassiveDiscover = !shouldDiscover &&
            shouldConnectivityBeActive &&
            target.isHostIntentionallyStopped &&
            target.isAutoConnectEnabled &&
            !manualDisconnect &&
            !isTerminal

        if (shouldDiscover && !isDiscoveryActive) {
            isDiscoveryActive = true
            isPassiveDiscoveryActive = false
            target.startDiscovery()
        } else if (shouldPassiveDiscover && !isPassiveDiscoveryActive) {
            isDiscoveryActive = false
            isPassiveDiscoveryActive = true
            target.startPassiveDiscovery()
        } else if (!shouldDiscover && !shouldPassiveDiscover && (isDiscoveryActive || isPassiveDiscoveryActive)) {
            isDiscoveryActive = false
            isPassiveDiscoveryActive = false
            target.stopDiscovery()
        }

        val canAutoConnectFromState = connState == ConnectionState.Disconnected ||
            (connState == ConnectionState.Failed && !isTerminal)
        if (triggerAutoConnect && shouldConnectivityBeActive &&
            target.isAutoConnectEnabled && !manualDisconnect &&
            canAutoConnectFromState && target.preferredHostDeviceId != null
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
