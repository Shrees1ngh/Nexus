package com.nexus.android.service

import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import com.nexus.android.NexusApplication
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.launch

/**
 * Non-exported connectedDevice foreground service anchoring Nexus background connectivity.
 * Owns no networking or storage; delegates lifecycle and disconnect actions to NexusAppContainer.
 */
class NexusConnectionService : Service() {
    companion object {
        const val ACTION_START = "com.nexus.android.action.START_BACKGROUND"
        const val ACTION_DISCONNECT = "com.nexus.android.action.DISCONNECT"
    }

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private var observerJob: Job? = null
    private var serviceGeneration: Long? = null
    private var lastContent: NexusNotificationContent? = null
    @Volatile
    private var isDisconnectingOrStopping = false

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val container = (application as NexusApplication).container
        val notificationManager = getSystemService(NotificationManager::class.java)

        if (intent?.action == ACTION_DISCONNECT) {
            isDisconnectingOrStopping = true
            observerJob?.cancel()
            observerJob = null
            container.onDisconnectRequestedFromNotification()
            stopForeground(STOP_FOREGROUND_REMOVE)
            notificationManager?.cancel(NexusNotificationHelper.NOTIFICATION_ID)
            stopSelf()
            return START_NOT_STICKY
        }

        val initialContent = NexusNotificationHelper.buildContent(
            snapshot = container.sessionSnapshot.value,
            isDiscovering = container.isDiscovering.value,
            preferredHostName = container.preferredHostName()
        )
        lastContent = initialContent
        val initialNotification = NexusNotificationHelper.buildNotification(this, initialContent)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(
                NexusNotificationHelper.NOTIFICATION_ID,
                initialNotification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
            )
        } else {
            startForeground(NexusNotificationHelper.NOTIFICATION_ID, initialNotification)
        }

        if (container.isManualDisconnectActive ||
            !container.isBackgroundConnectivityEnabled ||
            container.isTerminalSecurityFailure
        ) {
            isDisconnectingOrStopping = true
            observerJob?.cancel()
            observerJob = null
            stopForeground(STOP_FOREGROUND_REMOVE)
            notificationManager?.cancel(NexusNotificationHelper.NOTIFICATION_ID)
            stopSelf()
            return START_NOT_STICKY
        }

        isDisconnectingOrStopping = false
        serviceGeneration = container.onServiceStarted()
        startObservingState()
        return START_NOT_STICKY
    }

    private fun startObservingState() {
        if (observerJob != null) return
        val container = (application as NexusApplication).container
        val notificationManager = getSystemService(NotificationManager::class.java)

        observerJob = serviceScope.launch {
            combine(
                container.sessionSnapshot,
                container.isDiscovering
            ) { snapshot, discovering ->
                NexusNotificationHelper.buildContent(
                    snapshot = snapshot,
                    isDiscovering = discovering,
                    preferredHostName = container.preferredHostName()
                )
            }
                .distinctUntilChanged()
                .collect { content ->
                    if (isDisconnectingOrStopping || container.isManualDisconnectActive) {
                        return@collect
                    }
                    if (content != lastContent) {
                        lastContent = content
                        val notification = NexusNotificationHelper.buildNotification(
                            this@NexusConnectionService,
                            content
                        )
                        if (!isDisconnectingOrStopping && !container.isManualDisconnectActive) {
                            notificationManager?.notify(
                                NexusNotificationHelper.NOTIFICATION_ID,
                                notification
                            )
                        }
                    }
                }
        }
    }

    override fun onDestroy() {
        isDisconnectingOrStopping = true
        observerJob?.cancel()
        observerJob = null
        serviceScope.cancel()
        val container = (application as? NexusApplication)?.container
        if (container == null ||
            container.isManualDisconnectActive ||
            !container.isBackgroundConnectivityEnabled ||
            container.isTerminalSecurityFailure
        ) {
            runCatching { stopForeground(STOP_FOREGROUND_REMOVE) }
            getSystemService(NotificationManager::class.java)?.cancel(NexusNotificationHelper.NOTIFICATION_ID)
        }
        container?.onServiceDestroyedFromSystem(serviceGeneration)
        super.onDestroy()
    }
}
