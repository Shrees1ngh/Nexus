package com.nexus.android.webcam

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import com.nexus.android.MainActivity
import com.nexus.android.R

/**
 * Dedicated camera foreground service keeping an explicitly user-authorized
 * webcam session alive while minimizing the app (where Android allows).
 * Stopping this service releases the camera and encoder without affecting
 * unrelated Nexus background connectivity.
 */
class WebcamForegroundService : Service() {
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                WebcamSessionController.getInstance(applicationContext).stopCapture()
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_DECLINE_REQUEST -> {
                val reqId = intent.getStringExtra(EXTRA_REQUEST_ID).orEmpty()
                WebcamSessionController.getInstance(applicationContext).declineStartRequest(reqId)
                dismissApprovalNotification(applicationContext)
                return START_NOT_STICKY
            }
            ACTION_APPROVE_REQUEST -> {
                dismissApprovalNotification(applicationContext)
                val openIntent = Intent(applicationContext, MainActivity::class.java).apply {
                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
                    putExtra("openWebcamApproval", true)
                }
                runCatching { startActivity(openIntent) }
                WebcamSessionController.getInstance(applicationContext).approvePendingStartRequest()
                return START_NOT_STICKY
            }
            ACTION_PAUSE_TOGGLE -> {
                WebcamSessionController.getInstance(applicationContext).togglePauseFromLocal()
                return START_NOT_STICKY
            }
            else -> {
                ensureChannel()
                val label = intent?.getStringExtra(EXTRA_CAMERA_LABEL) ?: "Camera active"
                val notification = buildNotification(label)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    startForeground(
                        NOTIFICATION_ID,
                        notification,
                        ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA
                    )
                } else {
                    startForeground(NOTIFICATION_ID, notification)
                }
            }
        }
        return START_NOT_STICKY
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        // Mandatory privacy requirement: swiping Nexus away from Recents terminates webcam capture immediately.
        WebcamSessionController.getInstance(applicationContext).stopFromSystem("Nexus removed from Recents.")
        dismissApprovalNotification(applicationContext)
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
        super.onTaskRemoved(rootIntent)
    }

    override fun onDestroy() {
        WebcamSessionController.getInstance(applicationContext).stopFromSystem("Webcam service stopped.")
        super.onDestroy()
    }

    private fun ensureChannel() {
        val manager = getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
        val channel = NotificationChannel(
            CHANNEL_ID,
            "Wireless Webcam",
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = "Shown while Nexus is capturing your phone camera."
            setShowBadge(false)
        }
        manager.createNotificationChannel(channel)
    }

    private fun buildNotification(cameraLabel: String): Notification {
        val openIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = PendingIntent.getService(
            this,
            1,
            Intent(this, WebcamForegroundService::class.java).apply { action = ACTION_STOP },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nexus_notification)
            .setContentTitle("Nexus Webcam active")
            .setContentText("$cameraLabel • Streaming active • Tap Stop Camera to end")
            .setOngoing(true)
            .setContentIntent(openIntent)
            .addAction(0, "Stop Camera", stopIntent)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .build()
    }

    companion object {
        const val CHANNEL_ID = "nexus_webcam_capture"
        const val NOTIFICATION_ID = 4102
        const val ACTION_START = "com.nexus.android.webcam.START"
        const val ACTION_STOP = "com.nexus.android.webcam.STOP"
        const val ACTION_APPROVE_REQUEST = "com.nexus.android.webcam.APPROVE_REQUEST"
        const val ACTION_DECLINE_REQUEST = "com.nexus.android.webcam.DECLINE_REQUEST"
        const val ACTION_PAUSE_TOGGLE = "com.nexus.android.webcam.PAUSE_TOGGLE"
        const val EXTRA_CAMERA_LABEL = "camera_label"
        const val EXTRA_REQUEST_ID = "request_id"
        const val APPROVAL_NOTIFICATION_ID = 4103
        const val APPROVAL_CHANNEL_ID = "nexus_webcam_approval_channel"

        fun showStartApprovalNotification(context: Context, pcName: String, requestId: String) {
            val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            // Dedicated HIGH-importance channel so Android actually displays a heads-up pop-up
            // notification (including on the lock screen) with Accept / Reject buttons.
            val channel = NotificationChannel(
                APPROVAL_CHANNEL_ID,
                "Webcam Requests",
                NotificationManager.IMPORTANCE_HIGH
            ).apply {
                description = "Pop-up alerts when a trusted PC requests your webcam."
                enableVibration(true)
                lockscreenVisibility = android.app.Notification.VISIBILITY_PUBLIC
            }
            manager.createNotificationChannel(channel)

            val approveIntent = PendingIntent.getService(
                context,
                10,
                Intent(context, WebcamForegroundService::class.java).apply {
                    action = ACTION_APPROVE_REQUEST
                    putExtra(EXTRA_REQUEST_ID, requestId)
                },
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            val declineIntent = PendingIntent.getService(
                context,
                11,
                Intent(context, WebcamForegroundService::class.java).apply {
                    action = ACTION_DECLINE_REQUEST
                    putExtra(EXTRA_REQUEST_ID, requestId)
                },
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            val openIntent = PendingIntent.getActivity(
                context,
                12,
                Intent(context, MainActivity::class.java).apply {
                    flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
                    putExtra("openWebcamApproval", true)
                    putExtra("webcamRequestId", requestId)
                    putExtra("webcamPcName", pcName)
                },
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )

            val requestActivityIntent = PendingIntent.getActivity(
                context,
                14,
                Intent(context, WebcamRequestActivity::class.java).apply {
                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    putExtra(WebcamRequestActivity.EXTRA_REQUEST_ID, requestId)
                    putExtra(WebcamRequestActivity.EXTRA_PC_NAME, pcName)
                },
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            // Tapping the notification's Accept button directly triggers unlock (if locked)
            // and starts the webcam immediately — ZERO duplicate Accept prompt!
            val directAcceptIntent = PendingIntent.getActivity(
                context,
                15,
                Intent(context, WebcamRequestActivity::class.java).apply {
                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    putExtra(WebcamRequestActivity.EXTRA_REQUEST_ID, requestId)
                    putExtra(WebcamRequestActivity.EXTRA_PC_NAME, pcName)
                    putExtra(WebcamRequestActivity.EXTRA_AUTO_ACCEPT, true)
                },
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )

            val notif = NotificationCompat.Builder(context, APPROVAL_CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_nexus_notification)
                .setContentTitle("Webcam request")
                .setContentText("Start webcam on $pcName")
                .setPriority(NotificationCompat.PRIORITY_HIGH)
                .setCategory(NotificationCompat.CATEGORY_CALL)
                .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
                .setAutoCancel(true)
                .setContentIntent(requestActivityIntent)
                .setFullScreenIntent(requestActivityIntent, true)
                .addAction(0, "Accept", directAcceptIntent)
                .addAction(0, "Decline", declineIntent)
                .build()
            manager.notify(APPROVAL_NOTIFICATION_ID, notif)
        }

        fun dismissApprovalNotification(context: Context) {
            val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            manager.cancel(APPROVAL_NOTIFICATION_ID)
        }

        fun start(context: Context, cameraLabel: String) {
            val intent = Intent(context, WebcamForegroundService::class.java).apply {
                action = ACTION_START
                putExtra(EXTRA_CAMERA_LABEL, cameraLabel)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun stop(context: Context) {
            val intent = Intent(context, WebcamForegroundService::class.java).apply {
                action = ACTION_STOP
            }
            runCatching { context.stopService(intent) }
        }
    }
}
