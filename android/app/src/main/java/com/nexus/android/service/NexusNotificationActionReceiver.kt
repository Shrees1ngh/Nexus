package com.nexus.android.service

import android.app.NotificationManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.nexus.android.NexusApplication

/**
 * Non-exported BroadcastReceiver handling notification action buttons reliably even when
 * the app UI is closed or the device screen is locked, avoiding background service start
 * restrictions on PendingIntent.getService().
 */
class NexusNotificationActionReceiver : BroadcastReceiver() {
    companion object {
        const val ACTION_NOTIFICATION_DISCONNECT = "com.nexus.android.action.NOTIFICATION_DISCONNECT"
    }

    override fun onReceive(context: Context, intent: Intent?) {
        val id = intent?.data?.lastPathSegment
        if (id != null) {
            val container = (context.applicationContext as NexusApplication).container
            when (intent.action) {
                "accept" -> container.acceptFileTransfer(id)
                "reject" -> container.rejectFileTransfer(id)
                "cancel" -> container.cancelFileTransfer(id)
            }
            return
        }
        if (intent?.action != ACTION_NOTIFICATION_DISCONNECT) return
        val app = context.applicationContext as? NexusApplication
        app?.container?.onDisconnectRequestedFromNotification()
        runCatching {
            context.stopService(Intent(context, NexusConnectionService::class.java))
        }
        context.getSystemService(NotificationManager::class.java)
            ?.cancel(NexusNotificationHelper.NOTIFICATION_ID)
    }
}
