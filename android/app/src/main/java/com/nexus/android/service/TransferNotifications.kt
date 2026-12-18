package com.nexus.android.service

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import com.nexus.android.R
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.transfers.FileTransferSnapshot

class TransferNotifications(private val context: Context) {
    companion object {
        private const val CHANNEL = "nexus_files"
        private const val FLAGS = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        fun openApp(context: Context): PendingIntent = PendingIntent.getActivity(context, 4012,
            NexusNotificationHelper.buildOpenIntent(context).putExtra("openFiles", true), FLAGS)
    }
    private val manager = context.getSystemService(NotificationManager::class.java)
    private val shown = mutableMapOf<String, String>()

    private fun action(op: String, id: String): PendingIntent {
        val intent = Intent(context, NexusNotificationActionReceiver::class.java)
            .setAction(op).setData(Uri.Builder().scheme("nexus-transfer").authority("action").appendPath(id).build())
        return PendingIntent.getBroadcast(context, 0, intent, FLAGS)
    }

    fun update(items: List<FileTransferSnapshot>) {
        val userFiles = items.filter { it.clipboardAction.isNullOrEmpty() }
        val batches = userFiles.groupBy { it.batchId ?: it.transferId }
        (shown.keys - batches.keys).forEach { manager.cancel(it, 1); shown.remove(it) }
        if (batches.isEmpty() || !NotificationManagerCompat.from(context).areNotificationsEnabled()) return
        manager.createNotificationChannel(NotificationChannel(CHANNEL, "File transfers", NotificationManager.IMPORTANCE_DEFAULT))
        for ((batch, files) in batches) {
            val active = files.firstOrNull { it.state in listOf(FileTransferState.Offered, FileTransferState.Accepted,
                FileTransferState.Transferring, FileTransferState.Verifying) } ?: files.firstOrNull { it.state == FileTransferState.Queued }
            val item = active ?: files.first()
            val incoming = item.direction == FileTransferDirection.WindowsToAndroid && item.state == FileTransferState.Offered
            val done = files.count { it.state == FileTransferState.Completed }
            val total = maxOf(files.size, item.totalInBatch)
            val step = if (item.totalBytes > 0) (10.0 * item.bytesTransferred / item.totalBytes).toInt().coerceIn(0,10) else 0
            val signature = "${item.transferId}/${item.state}/$step/$done/$total"
            if (shown[batch] == signature) continue
            shown[batch] = signature
            val title = when {
                incoming -> "Incoming file request"
                active != null -> "File transfer · ${item.queuePosition}/$total"
                files.any { it.state == FileTransferState.Failed || it.state == FileTransferState.Interrupted } -> "File transfer failed"
                files.any { it.state == FileTransferState.Cancelled || it.state == FileTransferState.Rejected } -> "File transfer stopped"
                done == total -> "Transfer complete"
                else -> "File received"
            }
            val builder = NotificationCompat.Builder(context, CHANNEL).setSmallIcon(R.drawable.ic_nexus_notification)
                .setOnlyAlertOnce(true).setContentTitle(title).setContentText(if (active == null && total > 1) "$done of $total completed" else item.fileName)
                .setContentIntent(openApp(context)).setAutoCancel(true).setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
                .setTimeoutAfter(if (active == null) 300_000L else 3_600_000L)
            if (incoming) {
                builder.addAction(0, "Accept", action("accept", item.transferId)).addAction(0, "Reject", action("reject", item.transferId))
            } else if (active != null) {
                builder.setProgress(10, step, item.state != FileTransferState.Transferring)
                    .addAction(0, "Cancel", action("cancel", item.transferId))
            } else if (item.state == FileTransferState.Completed && item.savedContentUri?.startsWith("content://") == true) {
                val view = Intent(Intent.ACTION_VIEW).setDataAndType(Uri.parse(item.savedContentUri), item.mimeType ?: "*/*")
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                builder.addAction(0, "Open file", PendingIntent.getActivity(context, 0, view, FLAGS))
            }
            runCatching { manager.notify(batch, 1, builder.build()) }
        }
    }
}
