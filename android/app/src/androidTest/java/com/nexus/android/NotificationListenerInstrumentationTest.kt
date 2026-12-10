package com.nexus.android

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Person
import android.app.RemoteInput
import android.content.Intent
import android.os.Build
import android.os.UserHandle
import android.provider.Settings
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.nexus.android.notifications.CancelResult
import com.nexus.android.notifications.NexusNotificationListenerService
import com.nexus.android.notifications.NotificationMirrorManager
import com.nexus.android.notifications.NotificationOsGateway
import com.nexus.android.notifications.NotificationPeer
import com.nexus.android.notifications.NotificationRecord
import com.nexus.android.protocol.NotificationMirrorStatuses
import com.nexus.android.protocol.NotificationPostPayload
import com.nexus.android.protocol.NotificationRemoveReasons
import com.nexus.android.protocol.NotificationStatusPayload
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.decodeFromString
import kotlinx.serialization.json.decodeFromJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class NotificationListenerInstrumentationTest {

    @Test
    fun extractsRealAndroidStatusBarNotificationsAndMapsOsRemovalReasons() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val channelId = "nexus_inst_test_channel"
        val nm = context.getSystemService(NotificationManager::class.java)!!
        nm.createNotificationChannel(
            NotificationChannel(channelId, "Nexus Test", NotificationManager.IMPORTANCE_DEFAULT)
        )

        val built = Notification.Builder(context, channelId)
            .setSmallIcon(android.R.drawable.ic_dialog_info)
            .setContentTitle("Alice via Instrumentation")
            .setContentText("Meet at 5pm")
            .setSubText("Work")
            .setStyle(Notification.BigTextStyle().bigText("Meet at 5pm in Building 3"))
            .setWhen(1_765_000_000_000L)
            .build()

        @Suppress("DEPRECATION")
        val sbn = StatusBarNotification(
            "com.example.chat",
            "com.example.chat",
            101,
            "thread-1",
            1000,
            0,
            0,
            built,
            UserHandle.getUserHandleForUid(context.applicationInfo.uid),
            1_765_000_000_000L
        )

        val extracted = NexusNotificationListenerService.extractRecord(sbn) { "Chat App" }
        assertNotNull(extracted)
        assertEquals("Chat App", extracted!!.appName)
        assertEquals("Alice via Instrumentation", extracted.title)
        assertEquals("Meet at 5pm in Building 3", extracted.text)
        assertEquals("Work", extracted.subText)
        assertTrue(extracted.isClearable)
        assertFalse(extracted.isGroupSummary)

        val ongoingNotif = Notification.Builder(context, channelId)
            .setSmallIcon(android.R.drawable.ic_dialog_info)
            .setContentTitle("Playing track")
            .setOngoing(true)
            .setGroupSummary(true)
            .build()
        @Suppress("DEPRECATION")
        val ongoingSbn = StatusBarNotification(
            "com.example.music",
            "com.example.music",
            202,
            null,
            1001,
            0,
            0,
            ongoingNotif,
            UserHandle.getUserHandleForUid(context.applicationInfo.uid),
            1_765_000_005_000L
        )
        val ongoingRecord = NexusNotificationListenerService.extractRecord(ongoingSbn) { "Music" }!!
        assertFalse(ongoingRecord.isClearable)
        assertTrue(ongoingRecord.isGroupSummary)

        assertEquals(
            NotificationRemoveReasons.USER_DISMISSED,
            NexusNotificationListenerService.mapAndroidRemovalReason(NotificationListenerService.REASON_CANCEL)
        )
        assertEquals(
            NotificationRemoveReasons.EXPIRED,
            NexusNotificationListenerService.mapAndroidRemovalReason(NotificationListenerService.REASON_TIMEOUT)
        )
        assertEquals(
            NotificationRemoveReasons.CANCELED,
            NexusNotificationListenerService.mapAndroidRemovalReason(NotificationListenerService.REASON_LISTENER_CANCEL)
        )

        val selfUser = Person.Builder().setName("You").build()
        val contact = Person.Builder().setName("Alice Contact").build()
        val messagingNotif = Notification.Builder(context, channelId)
            .setSmallIcon(android.R.drawable.ic_dialog_email)
            .setContentTitle("Alice Contact")
            .setContentText("3 new messages")
            .setStyle(
                Notification.MessagingStyle(selfUser)
                    .addMessage("Hey", 1_765_000_010_000L, contact)
                    .addMessage("Where are you?", 1_765_000_011_000L, contact)
                    .addMessage("Call me", 1_765_000_012_000L, contact)
            )
            .build()
        @Suppress("DEPRECATION")
        val messagingSbn = StatusBarNotification(
            "com.whatsapp",
            "com.whatsapp",
            303,
            "chat-1",
            1002,
            0,
            0,
            messagingNotif,
            UserHandle.getUserHandleForUid(context.applicationInfo.uid),
            1_765_000_012_000L
        )
        val messagingRecord = NexusNotificationListenerService.extractRecord(messagingSbn) { "WhatsApp" }!!
        assertEquals("WhatsApp", messagingRecord.appName)
        assertEquals("Alice Contact", messagingRecord.title)
        assertEquals("Hey\nWhere are you?\nCall me", messagingRecord.text)
        assertEquals("3 new messages", messagingRecord.subText)

        // Verify semantic Mark-as-read Broadcast action is preferred over Reply RemoteInput and Activity intents
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        val broadcastIntent = PendingIntent.getBroadcast(context, 1, Intent("com.nexus.test.MARK_READ"), flags)
        val activityIntent = PendingIntent.getActivity(context, 2, Intent("com.nexus.test.OPEN_CHAT"), flags)
        val replyAction = Notification.Action.Builder(
            android.R.drawable.ic_menu_send,
            "Reply",
            broadcastIntent
        ).addRemoteInput(RemoteInput.Builder("reply_key").build())
            .apply {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                    setSemanticAction(Notification.Action.SEMANTIC_ACTION_REPLY)
                }
            }
            .build()
        val markReadAction = Notification.Action.Builder(
            android.R.drawable.ic_menu_view,
            "Mark as read",
            broadcastIntent
        ).apply {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                setSemanticAction(Notification.Action.SEMANTIC_ACTION_MARK_AS_READ)
            }
        }.build()
        val activityMarkAction = Notification.Action.Builder(
            android.R.drawable.ic_menu_view,
            "Mark as read",
            activityIntent
        ).build()
        val actionDescriptors = listOf(replyAction, activityMarkAction, markReadAction).map { act ->
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = act.actionIntent != null,
                isActivityIntent = Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && act.actionIntent.isActivity,
                hasRemoteInputs = !act.remoteInputs.isNullOrEmpty(),
                semanticAction = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) act.semanticAction else 0,
                title = act.title?.toString()
            )
        }
        assertEquals(2, NexusNotificationListenerService.selectMarkAsReadActionIndex(actionDescriptors))
    }

    @Test
    fun notificationListenerAttachmentAndPermissionLauncherWorkUnderAndroidRuntime() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val accessIntent = NexusNotificationListenerService.createNotificationAccessIntent()
        assertEquals(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS, accessIntent.action)
        // Verify permission helper does not crash when Notification Access isn't granted in CI/test runner.
        NexusNotificationListenerService.isPermissionGranted(context)

        val active = mutableListOf<NotificationRecord>()
        val envelopes = mutableListOf<ProtocolEnvelope>()
        val postLatch = CountDownLatch(1)
        val gateway = object : NotificationOsGateway {
            override fun isPermissionGranted(): Boolean = true
            override fun isListenerBound(): Boolean = true
            override fun getActiveNotificationsSnapshot(): List<NotificationRecord> = active.toList()
            override fun requestCancelNotification(key: String, activeRecord: NotificationRecord?): CancelResult = CancelResult.ACCEPTED
            override fun requestRebind() {}
        }

        val peer = NotificationPeer("win-inst-1", 1L, true)
        val manager = NotificationMirrorManager(
            ownPackageName = context.packageName,
            gateway = gateway,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                val env = ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw)
                envelopes.add(env)
                if (env.type == com.nexus.android.protocol.MessageTypes.NOTIFICATION_POST) {
                    postLatch.countDown()
                }
                true
            },
            isMirroringEnabledForHost = { true },
            isPausedProvider = { false },
            isHideContentProvider = { false },
            allowedPackagesProvider = { emptySet() },
            blockedPackagesProvider = { emptySet() }
        )

        try {
            NexusNotificationListenerService.attachManager(manager)
            manager.onSessionChanged(peer)
            val record = NotificationRecord(
                key = "0|com.inst.demo|1|tag",
                packageName = "com.inst.demo",
                appName = "InstDemo",
                title = "Hello from Instrumentation",
                text = "Verified",
                subText = null,
                postTimeMs = System.currentTimeMillis(),
                isClearable = true
            )
            active.add(record)
            manager.onNotificationPosted(record)
            assertTrue("Expected serialized notification.post on background executor", postLatch.await(5, TimeUnit.SECONDS))

            val status = ProtocolJson.json.decodeFromJsonElement<NotificationStatusPayload>(
                envelopes.first { it.type == com.nexus.android.protocol.MessageTypes.NOTIFICATION_STATUS }.payload!!
            )
            assertEquals(NotificationMirrorStatuses.CONNECTED, status.status)
            val post = ProtocolJson.json.decodeFromJsonElement<NotificationPostPayload>(
                envelopes.last { it.type == com.nexus.android.protocol.MessageTypes.NOTIFICATION_POST }.payload!!
            )
            assertEquals("Hello from Instrumentation", post.title)
        } finally {
            NexusNotificationListenerService.attachManager(null)
            manager.shutdown()
        }
    }
}
