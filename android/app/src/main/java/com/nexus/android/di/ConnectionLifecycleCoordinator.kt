package com.nexus.android.di

import com.nexus.android.protocol.ConnectionState
import com.nexus.android.transport.DisconnectReason
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.util.concurrent.Executor
import java.util.concurrent.Executors

enum class CompanionPresenceState {
    UNKNOWN,
    PRESENT,
    ABSENT
}

data class DiscoveredHostSnapshot(
    val hostDeviceId: String,
    val instanceId: String? = null
)

data class CoordinatorStatus(
    val isUiVisible: Boolean = false,
    val isBackgroundEnabled: Boolean = false,
    val isServiceRunning: Boolean = false,
    val isConnectivityActive: Boolean = false,
    val isDiscoveryActive: Boolean = false,
    val isPassiveDiscoveryActive: Boolean = false,
    val companionPresence: CompanionPresenceState = CompanionPresenceState.UNKNOWN,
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
    fun disconnectTransport(reason: DisconnectReason) = disconnectTransport(reason == DisconnectReason.USER)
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
    },
    private val clockMs: () -> Long = { System.currentTimeMillis() }
) {
    companion object {
        const val REMOTE_DISCONNECT_ABSENCE_THRESHOLD_MS = 25_000L
    }

    private val lock = Any()
    private val _status = MutableStateFlow(
        CoordinatorStatus(isBackgroundEnabled = initialBackgroundEnabled)
    )
    val status: StateFlow<CoordinatorStatus> = _status.asStateFlow()

    private var isShareTransferActive = false
    fun setShareTransferActive(active: Boolean) {
        executor.execute {
            synchronized(lock) {
                isShareTransferActive = active
                reconcileLocked(allowServiceStart = false, triggerAutoConnect = false)
            }
        }
    }

    private var isUiVisible = false
    private var isBackgroundEnabled = initialBackgroundEnabled
    private var isServiceRunning = false
    private var isConnectivityActive = false
    private var isDiscoveryActive = false
    private var isPassiveDiscoveryActive = false
    private var isExplicitDiscoveryRequested = false
    private var companionPresence = CompanionPresenceState.UNKNOWN
    private var remoteDisconnectInstanceId: String? = null
    private var remoteDisconnectAbsentSinceMs: Long? = null
    private var wasHostAbsentLongEnough = false
    private var latestDiscoveredInstances: Map<String, String?> = emptyMap()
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
        onDiscoveredHostsUpdated(discoveredHostIds.map { DiscoveredHostSnapshot(it) })
    }

    fun onDiscoveredHostsUpdated(hosts: List<DiscoveredHostSnapshot>) {
        executor.execute {
            synchronized(lock) {
                val now = clockMs()
                latestDiscoveredInstances = hosts.associate {
                    it.hostDeviceId to it.instanceId?.takeIf { id -> id.isNotBlank() }
                }
                val prefId = target.preferredHostDeviceId ?: return@execute
                val host = hosts.firstOrNull { it.hostDeviceId == prefId }

                if (target.isRemoteDisconnectActive) {
                    if (host == null) {
                        if (remoteDisconnectAbsentSinceMs == null) {
                            remoteDisconnectAbsentSinceMs = now
                        } else if (now - remoteDisconnectAbsentSinceMs!! >= REMOTE_DISCONNECT_ABSENCE_THRESHOLD_MS) {
                            wasHostAbsentLongEnough = true
                        }
                        return@execute
                    }

                    remoteDisconnectAbsentSinceMs = null
                    val newInstanceId = host.instanceId?.takeIf { it.isNotBlank() }
                    if (remoteDisconnectInstanceId == null && newInstanceId != null && !wasHostAbsentLongEnough) {
                        // Discovery is suspended while PairedReady in background; baseline the still-running
                        // host's instanceId on its first post-disconnect announcement without reconnecting.
                        remoteDisconnectInstanceId = newInstanceId
                        return@execute
                    }
                    val instanceChanged = newInstanceId != null &&
                        remoteDisconnectInstanceId != null &&
                        newInstanceId != remoteDisconnectInstanceId

                    if (!instanceChanged && !wasHostAbsentLongEnough) {
                        // Still-running host periodic announcement: keep remote-disconnect suppression active.
                        return@execute
                    }

                    target.setRemoteDisconnectActive(false)
                    remoteDisconnectInstanceId = null
                    remoteDisconnectAbsentSinceMs = null
                    wasHostAbsentLongEnough = false
                    if (!target.isAutoConnectEnabled || target.isManualDisconnectActive || target.isTerminalSecurityFailure) {
                        reconcileLocked(allowServiceStart = isUiVisible, triggerAutoConnect = false)
                        return@execute
                    }
                    reconcileLocked(allowServiceStart = isUiVisible || isBackgroundEnabled, triggerAutoConnect = true)
                    return@execute
                }

                if (host == null) return@execute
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
                remoteDisconnectInstanceId = null
                remoteDisconnectAbsentSinceMs = null
                wasHostAbsentLongEnough = false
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
                target.disconnectTransport(DisconnectReason.USER)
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
                remoteDisconnectInstanceId = target.preferredHostDeviceId?.let { latestDiscoveredInstances[it] }
                remoteDisconnectAbsentSinceMs = null
                wasHostAbsentLongEnough = false
                target.setRemoteDisconnectActive(true)
                target.disconnectTransport(DisconnectReason.REMOTE)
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
                val companionMatchesPreferred = target.companionAssociatedHostId != null &&
                    target.companionAssociatedHostId == target.preferredHostDeviceId
                val useQuietStandby = target.isCompanionWakeupVerified &&
                    companionMatchesPreferred &&
                    companionPresence != CompanionPresenceState.PRESENT
                reconcileLocked(
                    allowServiceStart = !useQuietStandby,
                    triggerAutoConnect = !useQuietStandby
                )
            }
        }
    }

    fun onCompanionPresenceDetected(associatedHostId: String? = null) {
        executor.execute {
            synchronized(lock) {
                val wasAbsent = companionPresence == CompanionPresenceState.ABSENT
                companionPresence = CompanionPresenceState.PRESENT
                if (wasAbsent && target.isRemoteDisconnectActive) {
                    target.setRemoteDisconnectActive(false)
                    remoteDisconnectInstanceId = null
                    remoteDisconnectAbsentSinceMs = null
                    wasHostAbsentLongEnough = false
                }
                if (!isBackgroundEnabled || !target.isAutoConnectEnabled ||
                    target.isManualDisconnectActive || target.isRemoteDisconnectActive ||
                    target.isTerminalSecurityFailure
                ) {
                    publishLocked()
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
                companionPresence = CompanionPresenceState.ABSENT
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
                companionPresence = CompanionPresenceState.UNKNOWN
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
        val localManualDisconnect = target.isManualDisconnectActive
        val remoteDisconnect = target.isRemoteDisconnectActive

        val companionMatchesPreferred = target.companionAssociatedHostId != null &&
            target.companionAssociatedHostId == target.preferredHostDeviceId

        // Quiet companion standby is only safe when the companion is NOT currently known to be present
        // on a recoverable LAN failure; while BLE reports PRESENT, keep recovery active.
        val canUseQuietCompanionStandby = !isUiVisible &&
            !allowServiceStart &&
            target.isCompanionWakeupVerified &&
            companionMatchesPreferred &&
            companionPresence != CompanionPresenceState.PRESENT &&
            (connState == ConnectionState.Disconnected ||
                connState == ConnectionState.Failed ||
                target.isHostIntentionallyStopped)

        val effectiveAllowServiceStart = allowServiceStart ||
            (isBackgroundEnabled &&
                companionPresence == CompanionPresenceState.PRESENT &&
                !localManualDisconnect &&
                !remoteDisconnect &&
                !isTerminal &&
                !target.isHostIntentionallyStopped &&
                (connState == ConnectionState.Disconnected || connState == ConnectionState.Failed))

        val shouldServiceRun = isBackgroundEnabled && !localManualDisconnect && !isTerminal &&
            !canUseQuietCompanionStandby &&
            (isServiceRunning || effectiveAllowServiceStart)

        if (shouldServiceRun && !isServiceRunning && effectiveAllowServiceStart) {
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

        val shouldConnectivityBeActive = isUiVisible || (isShareTransferActive && !localManualDisconnect && !remoteDisconnect && !isTerminal) ||
            (isBackgroundEnabled && isServiceRunning && !localManualDisconnect && !remoteDisconnect && !isTerminal)

        if (shouldConnectivityBeActive && !isConnectivityActive) {
            isConnectivityActive = true
            target.setTransportConnectivityActive(true)
        } else if (!shouldConnectivityBeActive && isConnectivityActive) {
            isConnectivityActive = false
            target.setTransportConnectivityActive(false)
        }

        // Discovery battery optimization:
        // - Run full discovery when explicitly requested in UI, or when UI is visible without manual/remote disconnect.
        // - In background, suspend active mDNS/MulticastLock when PairedReady or host intentionally stopped,
        //   but retain lightweight passive UDP listening while waiting for a stopped or remotely-disconnected host.
        val shouldDiscover = (isExplicitDiscoveryRequested && isUiVisible) ||
            (isUiVisible && !localManualDisconnect && !remoteDisconnect && !isTerminal) ||
            (shouldConnectivityBeActive &&
                connState != ConnectionState.PairedReady &&
                !target.isHostIntentionallyStopped &&
                !localManualDisconnect &&
                !remoteDisconnect &&
                !isTerminal)

        val shouldPassiveDiscover = !shouldDiscover &&
            !localManualDisconnect &&
            !isTerminal &&
            target.isAutoConnectEnabled &&
            ((remoteDisconnect && (isUiVisible || isBackgroundEnabled)) ||
                (shouldConnectivityBeActive && target.isHostIntentionallyStopped))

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
            target.isAutoConnectEnabled && !localManualDisconnect && !remoteDisconnect &&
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
            isPassiveDiscoveryActive = isPassiveDiscoveryActive,
            companionPresence = companionPresence,
            lastServiceStartError = lastServiceStartError
        )
    }
}
