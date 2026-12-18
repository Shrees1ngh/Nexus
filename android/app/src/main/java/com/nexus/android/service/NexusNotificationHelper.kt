package com.nexus.android.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.core.app.NotificationCompat
import com.nexus.android.MainActivity
import com.nexus.android.R
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.transport.SessionSnapshot

data class NexusNotificationContent(
    val title: String,
    val text: String,
    val showSendClipboard: Boolean = false
)

object NexusNotificationHelper {
    const val CHANNEL_ID = "nexus_connection_channel"
    const val NOTIFICATION_ID = 4001
    const val REQUEST_CODE_OPEN = 1001
    const val REQUEST_CODE_DISCONNECT = 1002
    const val REQUEST_CODE_SEND_CLIPBOARD = 1003

    fun buildOpenIntent(context: Context): Intent =
        Intent(context, MainActivity::class.java).apply {
            `package` = context.packageName
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }

    fun buildSendClipboardIntent(context: Context): Intent =
        Intent(context, com.nexus.android.clipboard.ClipboardSendActivity::class.java).apply {
            `package` = context.packageName
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_NO_ANIMATION
        }

    fun buildDisconnectIntent(context: Context): Intent =
        Intent(context, NexusNotificationActionReceiver::class.java).apply {
            `package` = context.packageName
            action = NexusNotificationActionReceiver.ACTION_NOTIFICATION_DISCONNECT
        }

    fun ensureChannel(context: Context) {
        val manager = context.getSystemService(NotificationManager::class.java) ?: return
        val existing = manager.getNotificationChannel(CHANNEL_ID)
        if (existing != null) return

        val channel = NotificationChannel(
            CHANNEL_ID,
            "Nexus Connection",
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = "Shows active Windows link status while background connectivity is enabled."
            setShowBadge(false)
            enableLights(false)
            enableVibration(false)
            setSound(null, null)
        }
        manager.createNotificationChannel(channel)
    }

    fun buildContent(
        snapshot: SessionSnapshot,
        isDiscovering: Boolean,
        preferredHostName: String?
    ): NexusNotificationContent {
        return when (snapshot.state) {
            ConnectionState.PairedReady -> NexusNotificationContent(
                title = "Nexus",
                text = "${snapshot.activeHostName ?: "PC"} is online",
                showSendClipboard = true
            )
            ConnectionState.Revoked -> NexusNotificationContent(
                title = "Nexus",
                text = "Access revoked — open Nexus to review"
            )
            ConnectionState.Disconnected -> if (snapshot.hostIntentionallyStopped) {
                NexusNotificationContent(
                    title = "Nexus",
                    text = "${preferredHostName ?: "PC"} is offline"
                )
            } else {
                NexusNotificationContent(
                    title = "Nexus",
                    text = if (preferredHostName != null) {
                        "Waiting for $preferredHostName"
                    } else {
                        "Waiting for paired PC"
                    }
                )
            }
            ConnectionState.Connecting,
            ConnectionState.PinningVerified,
            ConnectionState.Authenticating,
            ConnectionState.Reconnecting,
            ConnectionState.Discovering,
            ConnectionState.Failed -> NexusNotificationContent(
                title = "Nexus",
                text = if (preferredHostName != null) {
                    "Waiting for $preferredHostName"
                } else {
                    "Waiting for paired PC"
                }
            )
        }
    }

    fun buildNotification(
        context: Context,
        content: NexusNotificationContent
    ): Notification {
        ensureChannel(context)

        val openPendingIntent = PendingIntent.getActivity(
            context,
            REQUEST_CODE_OPEN,
            buildOpenIntent(context),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val disconnectPendingIntent = PendingIntent.getBroadcast(
            context,
            REQUEST_CODE_DISCONNECT,
            buildDisconnectIntent(context),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val builder = NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nexus_notification)
            .setContentTitle(content.title)
            .setContentText(content.text)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setSilent(true)
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
            .setContentIntent(openPendingIntent)
            .addAction(0, "Open Nexus", openPendingIntent)

        if (content.showSendClipboard) {
            val sendClipPendingIntent = PendingIntent.getActivity(
                context,
                REQUEST_CODE_SEND_CLIPBOARD,
                buildSendClipboardIntent(context),
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            builder.addAction(0, "Send clipboard", sendClipPendingIntent)
        }

        return builder
            .addAction(0, "Disconnect", disconnectPendingIntent)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .build()
    }

    fun showFileTransferNotification(context: Context, title: String, text: String, notificationId: Int = 4002) {
        ensureChannel(context)
        val manager = context.getSystemService(NotificationManager::class.java) ?: return
        val openPendingIntent = PendingIntent.getActivity(
            context,
            REQUEST_CODE_OPEN,
            buildOpenIntent(context),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val notification = NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nexus_notification)
            .setContentTitle(title)
            .setContentText(text)
            .setAutoCancel(true)
            .setOnlyAlertOnce(true)
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
            .setContentIntent(openPendingIntent)
            .build()
        runCatching { manager.notify(notificationId, notification) }
    }
}
