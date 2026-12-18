package com.nexus.android.service

import android.app.Service
import android.content.Intent
import android.os.IBinder
import androidx.core.app.NotificationCompat
import com.nexus.android.NexusApplication
import com.nexus.android.R
import com.nexus.android.sharing.ShareStaging
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first

/** A user-initiated share owns connectivity only until its last staged source is released. */
class ShareTransferService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var watch: Job? = null
    override fun onBind(intent: Intent?): IBinder? = null
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val gateway = (application as NexusApplication).container
        NexusNotificationHelper.ensureChannel(this)
        val notification = NotificationCompat.Builder(this, NexusNotificationHelper.CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nexus_notification).setContentTitle("Sharing with Nexus")
            .setContentText("Finishing your file selection").setSilent(true).setOngoing(true)
            .setContentIntent(TransferNotifications.openApp(this)).build()
        startForeground(4010, notification)
        watch?.cancel()
        watch = scope.launch {
            gateway.fileTransfers.first { items -> items.none { it.sourceUri?.let(ShareStaging::isStaged) == true } }
            stopSelfResult(startId)
        }
        return START_NOT_STICKY
    }
    override fun onDestroy() {
        scope.cancel()
        (application as NexusApplication).container.setShareTransferActive(false)
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }
}
