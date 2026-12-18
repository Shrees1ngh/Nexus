package com.nexus.android

import com.nexus.android.notifications.CancelResult
import com.nexus.android.notifications.MarkReadResult
import com.nexus.android.notifications.NexusNotificationListenerService
import com.nexus.android.notifications.NotificationMirrorManager
import com.nexus.android.notifications.NotificationOsGateway
import com.nexus.android.notifications.NotificationPeer
import com.nexus.android.notifications.NotificationRecord
import com.nexus.android.notifications.ReplyResult
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.NotificationDismissAckPayload
import com.nexus.android.protocol.NotificationDismissAckStatuses
import com.nexus.android.protocol.NotificationDismissAllPayload
import com.nexus.android.protocol.NotificationDismissPayload
import com.nexus.android.protocol.NotificationMirrorStatuses
import com.nexus.android.protocol.NotificationPostPayload
import com.nexus.android.protocol.NotificationRemovePayload
import com.nexus.android.protocol.NotificationRemoveReasons
import com.nexus.android.protocol.NotificationReplyAckPayload
import com.nexus.android.protocol.NotificationReplyAckStatuses
import com.nexus.android.protocol.NotificationReplyPayload
import com.nexus.android.protocol.NotificationStatusPayload
import com.nexus.android.protocol.NotificationSyncActions
import com.nexus.android.protocol.NotificationSyncPayload
import com.nexus.android.protocol.NotificationSyncStages
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolNegotiator
import kotlinx.serialization.decodeFromString
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.AbstractExecutorService
import java.util.concurrent.Callable
import java.util.concurrent.Delayed
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

class NotificationMirrorManagerTests {

    private class DirectExecutorService : AbstractExecutorService() {
        override fun shutdown() {}
        override fun shutdownNow(): MutableList<Runnable> = mutableListOf()
        override fun isShutdown(): Boolean = false
        override fun isTerminated(): Boolean = false
        override fun awaitTermination(timeout: Long, unit: TimeUnit): Boolean = true
        override fun execute(command: Runnable) = command.run()
    }

    private class ManualScheduledExecutorService : AbstractExecutorService(), ScheduledExecutorService {
        data class ScheduledTask(val delayMs: Long, val command: Runnable, var cancelled: Boolean = false) : ScheduledFuture<Any?> {
            override fun compareTo(other: Delayed?): Int = 0
            override fun getDelay(unit: TimeUnit): Long = delayMs
            override fun cancel(mayInterruptIfRunning: Boolean): Boolean {
                cancelled = true
                return true
            }
            override fun isCancelled(): Boolean = cancelled
            override fun isDone(): Boolean = cancelled
            override fun get(): Any? = null
            override fun get(timeout: Long, unit: TimeUnit): Any? = null
        }

        val tasks = mutableListOf<ScheduledTask>()
        override fun shutdown() {}
        override fun shutdownNow(): MutableList<Runnable> = mutableListOf()
        override fun isShutdown(): Boolean = false
        override fun isTerminated(): Boolean = false
        override fun awaitTermination(timeout: Long, unit: TimeUnit): Boolean = true
        override fun execute(command: Runnable) = command.run()

        override fun schedule(command: Runnable, delay: Long, unit: TimeUnit): ScheduledFuture<*> {
            val task = ScheduledTask(unit.toMillis(delay), command)
            tasks.add(task)
            return task
        }

        override fun <V> schedule(callable: Callable<V>, delay: Long, unit: TimeUnit): ScheduledFuture<V> =
            throw UnsupportedOperationException()

        override fun scheduleAtFixedRate(command: Runnable, initialDelay: Long, period: Long, unit: TimeUnit): ScheduledFuture<*> =
            throw UnsupportedOperationException()

        override fun scheduleWithFixedDelay(command: Runnable, initialDelay: Long, delay: Long, unit: TimeUnit): ScheduledFuture<*> =
            throw UnsupportedOperationException()

        fun runNextPending() {
            val task = tasks.firstOrNull { !it.cancelled } ?: return
            tasks.remove(task)
            task.command.run()
        }
    }

    private class Fixture {
        var peer: NotificationPeer? = NotificationPeer("win-host-1", 1L, true)
        var mirroringEnabled = true
        var permissionGranted = true
        var listenerBound = true
        var paused = false
        var hideContent = false
        var now = 1_765_000_000_000L
        val allowedPackages = mutableSetOf<String>()
        val blockedPackages = mutableSetOf<String>()
        val osNotifications = mutableListOf<NotificationRecord>()
        var returnNullSnapshot = false
        var rebindCalls = 0
        var failNextSendCount = 0
        val sentEnvelopes = mutableListOf<ProtocolEnvelope>()
        val diagnosticLogs = mutableListOf<String>()
        val scheduler = ManualScheduledExecutorService()
        var cancelBehavior: (String, NotificationRecord?) -> CancelResult = { key, active ->
            when {
                active == null -> CancelResult.NOT_FOUND
                !active.isClearable -> CancelResult.NOT_CLEARABLE
                else -> CancelResult.ACCEPTED
            }
        }
        var markReadBehavior: (String, NotificationRecord?) -> MarkReadResult = { _, _ ->
            MarkReadResult.NATIVE_ACTION_SENT
        }
        var replyBehavior: (String, String) -> ReplyResult = { _, _ ->
            ReplyResult.NOT_REPLYABLE
        }
        val recordedReplies = mutableListOf<Pair<String, String>>()

        val gateway = object : NotificationOsGateway {
            override fun isPermissionGranted(): Boolean = permissionGranted
            override fun isListenerBound(): Boolean = listenerBound
            override fun getActiveNotificationsSnapshot(): List<NotificationRecord>? =
                if (!listenerBound || !permissionGranted || returnNullSnapshot) null else osNotifications.toList()

            override fun requestCancelNotification(key: String, activeRecord: NotificationRecord?): CancelResult =
                if (!listenerBound) CancelResult.LISTENER_DISCONNECTED else cancelBehavior(key, activeRecord)

            override fun requestMarkAsRead(key: String, activeRecord: NotificationRecord?): MarkReadResult =
                if (!listenerBound) MarkReadResult.LISTENER_DISCONNECTED else markReadBehavior(key, activeRecord)

            override fun requestReply(key: String, replyText: String): ReplyResult {
                if (!listenerBound) return ReplyResult.LISTENER_DISCONNECTED
                recordedReplies.add(key to replyText)
                return replyBehavior(key, replyText)
            }

            override fun requestRebind() {
                rebindCalls++
            }
        }

        val manager = NotificationMirrorManager(
            ownPackageName = "com.nexus.android",
            gateway = gateway,
            activePeer = { peer },
            sendSerializedEnvelope = { _, rawJson ->
                if (failNextSendCount > 0) {
                    failNextSendCount--
                    false
                } else {
                    sentEnvelopes.add(ProtocolJson.json.decodeFromString<ProtocolEnvelope>(rawJson))
                    true
                }
            },
            isMirroringEnabledForHost = { mirroringEnabled },
            isPausedProvider = { paused },
            isHideContentProvider = { hideContent },
            allowedPackagesProvider = { allowedPackages.toSet() },
            blockedPackagesProvider = { blockedPackages.toSet() },
            nowMs = { now },
            onDiagnosticLog = { diagnosticLogs.add(it) },
            executor = DirectExecutorService(),
            scheduler = scheduler
        )

        fun lastStatus(): NotificationStatusPayload =
            ProtocolJson.json.decodeFromJsonElement(sentEnvelopes.last { it.type == MessageTypes.NOTIFICATION_STATUS }.payload!!)

        fun sentPosts(): List<NotificationPostPayload> =
            sentEnvelopes.filter { it.type == MessageTypes.NOTIFICATION_POST }
                .map { ProtocolJson.json.decodeFromJsonElement(it.payload!!) }

        fun sentRemoves(): List<NotificationRemovePayload> =
            sentEnvelopes.filter { it.type == MessageTypes.NOTIFICATION_REMOVE }
                .map { ProtocolJson.json.decodeFromJsonElement(it.payload!!) }

        fun sentSyncs(): List<NotificationSyncPayload> =
            sentEnvelopes.filter { it.type == MessageTypes.NOTIFICATION_SYNC }
                .map { ProtocolJson.json.decodeFromJsonElement(it.payload!!) }

        fun requestSnapshot() {
            manager.handleIncomingControlMessage(
                peer!!,
                MessageTypes.NOTIFICATION_SYNC,
                "req-sync-1",
                null,
                ProtocolJson.json.encodeToJsonElement(NotificationSyncPayload(action = NotificationSyncActions.REQUEST_SNAPSHOT))
            )
        }
    }

    private fun rec(
        idx: Int,
        pkg: String = "com.example.msg",
        app: String = "Messages",
        title: String? = "Title $idx",
        text: String? = "Body $idx",
        postTimeMs: Long = 1_765_000_000_000L + idx * 1_000L,
        clearable: Boolean = true,
        summary: Boolean = false
    ) = NotificationRecord(
        key = "0|$pkg|$idx|tag",
        packageName = pkg,
        appName = app,
        title = title,
        text = text,
        subText = null,
        postTimeMs = postTimeMs,
        isClearable = clearable,
        isGroupSummary = summary
    )

    @Test
    fun statusPrecedenceAndBoundedRebindRecoveryRespectAllInvariants() {
        val f = Fixture()
        f.mirroringEnabled = false
        f.permissionGranted = true
        f.listenerBound = false
        f.paused = true
        f.manager.onSessionChanged(f.peer)
        assertEquals(NotificationMirrorStatuses.DISABLED, f.lastStatus().status)

        f.mirroringEnabled = true
        f.permissionGranted = false
        f.listenerBound = true // Even if flag were stale true, validator requires listenerBound=false when denied
        f.manager.refreshEnvironmentAndSettings()
        assertEquals(NotificationMirrorStatuses.PERMISSION_DENIED, f.lastStatus().status)
        assertFalse(f.lastStatus().listenerBound)

        f.permissionGranted = true
        f.listenerBound = false
        f.paused = true
        f.manager.refreshEnvironmentAndSettings()
        assertEquals(NotificationMirrorStatuses.PAUSED, f.lastStatus().status)

        f.paused = false
        f.manager.onListenerDisconnected()
        assertEquals(NotificationMirrorStatuses.LISTENER_DISCONNECTED, f.lastStatus().status)
        assertEquals(1_000L, f.scheduler.tasks.last().delayMs)
        repeat(NotificationMirrorManager.MAX_REBIND_ATTEMPTS + 2) {
            f.scheduler.runNextPending()
            f.manager.onListenerDisconnected()
        }
        assertEquals(NotificationMirrorManager.MAX_REBIND_ATTEMPTS, f.rebindCalls)

        f.listenerBound = true
        f.manager.onListenerConnected()
        assertEquals(NotificationMirrorStatuses.CONNECTED, f.lastStatus().status)
    }

    @Test
    fun deduplicationRedactionSelfExclusionAndZeroContentLoggingWork() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)

        val selfItem = rec(1, pkg = "com.nexus.android", title = "SecretSelfTitle", text = "SecretSelfBody")
        val summaryItem = rec(2, pkg = "com.chat.app", title = "SummarySecret", summary = true)
        val secretMsg = rec(3, pkg = "com.chat.app", app = "SecretChatApp", title = "PrivateAliceTitle", text = "SensitiveOTP987654")
        f.osNotifications.addAll(listOf(selfItem, summaryItem, secretMsg))
        f.manager.onNotificationPosted(secretMsg)
        // Re-post identical notification -> must deduplicate
        f.manager.onNotificationPosted(secretMsg)
        assertEquals(1, f.sentPosts().size)
        assertEquals("PrivateAliceTitle", f.sentPosts().single().title)
        assertEquals("SensitiveOTP987654", f.sentPosts().single().text)

        // Enable redaction -> re-emits post with null content & updated hash
        f.hideContent = true
        f.manager.refreshEnvironmentAndSettings()
        assertEquals(2, f.sentPosts().size)
        val redacted = f.sentPosts().last()
        assertNull(redacted.title)
        assertNull(redacted.text)

        val logsJoined = f.diagnosticLogs.joinToString("\n")
        assertFalse(logsJoined.contains("PrivateAliceTitle"))
        assertFalse(logsJoined.contains("SensitiveOTP987654"))
        assertFalse(logsJoined.contains("SecretChatApp"))
    }

    @Test
    fun capEvictionPromotionAndMixedReasonGroupingWorkDeterministically() {
        val f = Fixture()
        // Populate 102 notifications (idx 1..102); idx 3..102 are top 100, idx 1..2 are excluded
        for (i in 1..102) {
            f.osNotifications.add(rec(i, pkg = if (i % 2 == 0) "com.app.a" else "com.app.b"))
        }
        f.manager.onSessionChanged(f.peer)
        f.sentEnvelopes.clear()

        // Request snapshot -> captures 100 items, truncatedBeyondCap = true, 4 manifest chunks (25*4)
        f.requestSnapshot()
        val syncs = f.sentSyncs()
        assertEquals(NotificationSyncStages.BEGIN, syncs.first().stage)
        assertEquals(100, syncs.first().totalSnapshotKeys)
        assertEquals(true, syncs.first().truncatedBeyondCap)
        assertEquals(4, syncs.first().totalManifestChunks)
        assertEquals(100, f.sentPosts().count { it.isSnapshot })
        assertEquals(NotificationSyncStages.END, syncs.last().stage)

        // Post #103 (newest) -> evicts #3 (oldest of top 100) with CAP_EVICTED and adds #103
        f.sentEnvelopes.clear()
        val item103 = rec(103, pkg = "com.app.b")
        f.osNotifications.add(item103)
        f.manager.onNotificationPosted(item103)
        assertEquals(NotificationRemoveReasons.CAP_EVICTED, f.sentRemoves().single().reason)
        assertEquals(listOf("0|com.app.b|3|tag"), f.sentRemoves().single().notificationKeys)
        assertEquals(listOf("0|com.app.b|103|tag"), f.sentPosts().map { it.notificationKey })

        // Single rescan removing for mixed reasons: block com.app.a AND user-dismiss #103 -> separates APP_BLOCKED vs USER_DISMISSED
        f.sentEnvelopes.clear()
        f.blockedPackages.add("com.app.a")
        f.osNotifications.removeAll { it.key == item103.key }
        f.manager.onNotificationRemoved(item103.key, NotificationRemoveReasons.USER_DISMISSED)

        val removes = f.sentRemoves()
        assertTrue(removes.any { it.reason == NotificationRemoveReasons.APP_BLOCKED })
        assertTrue(removes.any { it.reason == NotificationRemoveReasons.USER_DISMISSED && it.notificationKeys.contains(item103.key) })
        // Blocking com.app.a promoted eligible com.app.b items (#1 was in excludedByCapKeys)
        assertTrue(f.sentPosts().any { it.notificationKey == "0|com.app.b|1|tag" })

        // Unblock com.app.a -> re-emits com.app.a and evicts oldest com.app.b items back out cleanly
        f.sentEnvelopes.clear()
        f.blockedPackages.clear()
        f.manager.refreshEnvironmentAndSettings()
        assertTrue(f.sentPosts().any { it.packageName == "com.app.a" })
    }

    @Test
    fun missingOsItemDuringFullRescanFallsBackToCanceledWithoutGuessingUserDismissed() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        val n1 = rec(10)
        f.osNotifications.add(n1)
        f.manager.onNotificationPosted(n1)
        f.sentEnvelopes.clear()

        // Remove from OS without onNotificationRemoved callback, trigger settings refresh
        f.osNotifications.clear()
        f.hideContent = true
        f.manager.refreshEnvironmentAndSettings()
        assertEquals(NotificationRemoveReasons.CANCELED, f.sentRemoves().single().reason)
    }

    @Test
    fun pauseSuppressesPostsWhileAllowingRemovalsAndFailedBeginLeavesSequenceConsistent() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        val n1 = rec(1)
        f.osNotifications.add(n1)
        f.manager.onNotificationPosted(n1)
        f.sentEnvelopes.clear()

        f.paused = true
        f.manager.refreshEnvironmentAndSettings()
        val n2 = rec(2)
        f.osNotifications.add(n2)
        f.manager.onNotificationPosted(n2)
        assertTrue("Paused state must suppress new posts", f.sentPosts().isEmpty())

        // Removing existing notification while paused must still emit notification.remove
        f.osNotifications.remove(n1)
        f.manager.onNotificationRemoved(n1.key, NotificationRemoveReasons.USER_DISMISSED)
        assertEquals(listOf(n1.key), f.sentRemoves().single().notificationKeys)

        // Unpause & test failed snapshot begin rolls back sequence cleanly
        f.paused = false
        f.manager.refreshEnvironmentAndSettings()
        val seqBeforeFailedBegin = f.sentEnvelopes.maxOf {
            when (it.type) {
                MessageTypes.NOTIFICATION_STATUS -> ProtocolJson.json.decodeFromJsonElement<NotificationStatusPayload>(it.payload!!).sequenceNumber
                MessageTypes.NOTIFICATION_POST -> ProtocolJson.json.decodeFromJsonElement<NotificationPostPayload>(it.payload!!).sequenceNumber
                MessageTypes.NOTIFICATION_REMOVE -> ProtocolJson.json.decodeFromJsonElement<NotificationRemovePayload>(it.payload!!).sequenceNumber
                MessageTypes.NOTIFICATION_SYNC -> ProtocolJson.json.decodeFromJsonElement<NotificationSyncPayload>(it.payload!!).sequenceNumber ?: 0L
                else -> 0L
            }
        }
        f.sentEnvelopes.clear()
        f.failNextSendCount = 1
        f.requestSnapshot()
        assertTrue("Failed snapshot begin must emit zero partial chunks or end frames", f.sentEnvelopes.isEmpty())

        // Subsequent snapshot starts at exact seqBeforeFailedBegin + 1
        f.requestSnapshot()
        assertEquals(seqBeforeFailedBegin + 1L, f.sentSyncs().first().sequenceNumber)
    }

    @Test
    fun dismissAndDismissAllSplitAndReturnExactReplyToStatuses() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        val clearable = rec(1, clearable = true)
        val ongoing = rec(2, clearable = false)
        f.osNotifications.addAll(listOf(clearable, ongoing))

        // Dismiss clearable + ongoing + absent via DismissAll
        val keys = listOf(clearable.key, ongoing.key, "0|absent|999|tag")
        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_DISMISS_ALL,
            "req-dismiss-all-1",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationDismissAllPayload(keys))
        )

        val ackEnv = f.sentEnvelopes.last { it.type == MessageTypes.NOTIFICATION_DISMISS_ACK }
        assertEquals("req-dismiss-all-1", ackEnv.replyTo)
        val ack = ProtocolJson.json.decodeFromJsonElement<NotificationDismissAckPayload>(ackEnv.payload!!)
        val byKey = ack.results.associateBy { it.notificationKey }
        assertEquals(NotificationDismissAckStatuses.ACCEPTED, byKey[clearable.key]?.status)
        assertEquals(NotificationDismissAckStatuses.NOT_CLEARABLE, byKey[ongoing.key]?.status)
        assertEquals(NotificationDismissAckStatuses.NOT_FOUND, byKey["0|absent|999|tag"]?.status)

        // Single dismiss while paused returns PAUSED
        f.paused = true
        f.manager.refreshEnvironmentAndSettings()
        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_DISMISS,
            "req-dismiss-single-2",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationDismissPayload(clearable.key))
        )
        val pausedAckEnv = f.sentEnvelopes.last { it.type == MessageTypes.NOTIFICATION_DISMISS_ACK }
        assertEquals("req-dismiss-single-2", pausedAckEnv.replyTo)
        val pausedAck = ProtocolJson.json.decodeFromJsonElement<NotificationDismissAckPayload>(pausedAckEnv.payload!!)
        assertEquals(NotificationDismissAckStatuses.PAUSED, pausedAck.results.single().status)

        // New session resets sequence to 1
        val peer2 = NotificationPeer("win-host-1", 2L, true)
        f.peer = peer2
        f.sentEnvelopes.clear()
        f.manager.onSessionChanged(peer2)
        assertEquals(1L, f.lastStatus().sequenceNumber)
    }

    @Test
    fun sessionConnectSeedsBaselineWithoutLivePostFloodSkipsInvalidKeysAndPrechecksLiveRemoval() {
        val f = Fixture()
        val preExisting = rec(10, title = "OldTitle", text = "OldBody")
        val badKeyRecord = NotificationRecord(
            key = "0|com.bad|1\u0007control|tag",
            packageName = "com.bad",
            appName = "BadApp",
            title = "Bad",
            text = "Key",
            subText = null,
            postTimeMs = 1_765_000_050_000L,
            isClearable = true
        )
        f.osNotifications.addAll(listOf(preExisting, badKeyRecord))

        f.manager.onSessionChanged(f.peer)
        assertTrue("onSessionChanged must not flood pre-existing notifications as live posts", f.sentPosts().isEmpty())

        // Removing a seeded baseline item still emits notification.remove accurately
        f.osNotifications.remove(preExisting)
        f.manager.onNotificationRemoved(preExisting.key, NotificationRemoveReasons.USER_DISMISSED)
        assertEquals(listOf(preExisting.key), f.sentRemoves().single().notificationKeys)

        // Live OS missing key returns NOT_FOUND even when stale activeRecord was passed
        assertEquals(
            CancelResult.NOT_FOUND,
            NexusNotificationListenerService.evaluateCancelPrecheck(
                liveArrayPresent = true,
                liveMatchClearable = null,
                activeRecord = preExisting
            )
        )
    }

    @Test
    fun oversizedPrintableKeyStandaloneSummaryAndNullSnapshotHandledCleanly() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        f.sentEnvelopes.clear()

        // 1. OS returns null snapshot -> must NOT transmit empty 0-item snapshot
        f.returnNullSnapshot = true
        f.requestSnapshot()
        assertTrue("Null OS snapshot must not emit BEGIN/END", f.sentSyncs().isEmpty())
        f.returnNullSnapshot = false

        // 2. Oversized printable key (>256 chars) + standalone summary (with no sibling) both mirror cleanly, while control-char keys stay skipped
        val longOsKey = "0|com.example.long|1|" + "a".repeat(280) + "|10234"
        val longRecord = NotificationRecord(
            key = longOsKey,
            packageName = "com.example.long",
            appName = "LongApp",
            title = "Long Title",
            text = "Long Text",
            subText = null,
            postTimeMs = 1_765_000_060_000L,
            isClearable = true
        )
        val controlCharRecord = NotificationRecord(
            key = "0|com.bad|2\u0007control|tag",
            packageName = "com.bad",
            appName = "BadApp",
            title = "Bad",
            text = "Ctrl",
            subText = null,
            postTimeMs = 1_765_000_061_000L,
            isClearable = true
        )
        val standaloneSummary = rec(
            idx = 91,
            pkg = "com.standalone.app",
            app = "StandaloneApp",
            title = "Standalone Summary",
            text = "2 unread items",
            summary = true
        )
        f.osNotifications.addAll(listOf(longRecord, controlCharRecord, standaloneSummary))
        f.requestSnapshot()

        val posts = f.sentPosts()
        assertEquals(2, posts.size)
        val longWireKey = posts.single { it.packageName == "com.example.long" }.notificationKey
        assertTrue("Oversized printable key must deterministically hash on wire", longWireKey.startsWith("ksha256:"))
        assertEquals(2, f.manager.uiState.value.osActiveCount)
        assertEquals(0, f.manager.uiState.value.filteredOutCount)

        // 3. Dismissing hashed wire key invokes OS cancelNotification using the original >256-char OS key
        var canceledOsKey: String? = null
        f.cancelBehavior = { osKey, _ ->
            canceledOsKey = osKey
            CancelResult.ACCEPTED
        }
        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_DISMISS,
            "req-dismiss-long",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationDismissPayload(longWireKey))
        )
        assertEquals(longOsKey, canceledOsKey)

        // 4. Adding a non-summary sibling for com.standalone.app filters out the sibling summary on reconcile
        val child = rec(92, pkg = "com.standalone.app", app = "StandaloneApp", title = "Child", text = "Body", summary = false)
        f.osNotifications.add(child)
        f.sentEnvelopes.clear()
        f.manager.onNotificationPosted(child)
        assertEquals(listOf(standaloneSummary.key), f.sentRemoves().single().notificationKeys)
        assertEquals(1, f.manager.uiState.value.filteredOutCount)
    }

    @Test
    fun messagingAndInboxStylesOverrideCollapsedCountAndPreserveSenderContext() {
        // 1. Messaging app 1-to-1 chat with 6 new messages: MessagingStyle overrides collapsed "6 new messages"
        val directChat = NexusNotificationListenerService.selectNotificationContent(
            rawTitle = "Alice Contact",
            rawText = "6 new messages",
            isGroupConversation = false,
            messagingEntries = (1..6).map { idx ->
                NexusNotificationListenerService.MessagingEntry(
                    sender = "Alice Contact",
                    text = "Message $idx"
                )
            }
        )
        assertEquals("Alice Contact", directChat.title)
        assertEquals(
            "Message 1\nMessage 2\nMessage 3\nMessage 4\nMessage 5\nMessage 6",
            directChat.text
        )
        assertEquals("6 new messages", directChat.subText)

        // 2. Group chat keeps sender prefixes & attachment descriptions
        val groupChat = NexusNotificationListenerService.selectNotificationContent(
            rawTitle = "Family",
            rawConversationTitle = "Family",
            rawText = "3 new messages",
            isGroupConversation = true,
            messagingEntries = listOf(
                NexusNotificationListenerService.MessagingEntry("Mom", "Dinner ready"),
                NexusNotificationListenerService.MessagingEntry("Alice Contact", null, mimeType = "image/jpeg", hasUri = true),
                NexusNotificationListenerService.MessagingEntry("You", "Be right there")
            )
        )
        assertEquals("Family", groupChat.title)
        assertEquals("Mom: Dinner ready\nAlice Contact: [Photo]\nYou: Be right there", groupChat.text)
        assertEquals("3 new messages", groupChat.subText)

        // 3. Single-message subtext does not duplicate when rawText equals extracted text
        val singleMsg = NexusNotificationListenerService.selectNotificationContent(
            rawTitle = "Alice Contact",
            rawText = "Hey",
            messagingEntries = listOf(NexusNotificationListenerService.MessagingEntry("Alice Contact", "Hey"))
        )
        assertEquals("Hey", singleMsg.text)
        assertNull(singleMsg.subText)

        // 4. InboxStyle overrides collapsed summary text
        val inbox = NexusNotificationListenerService.selectNotificationContent(
            rawTitle = "Gmail",
            rawText = "4 new messages",
            inboxLines = listOf("Alice: Invoice", "Bob: Schedule", "Carol: Slides", "Dave: Notes")
        )
        assertEquals("Alice: Invoice\nBob: Schedule\nCarol: Slides\nDave: Notes", inbox.text)
        assertEquals("4 new messages", inbox.subText)

        // 5. Long message list preserves newest message when length exceeds budget
        val longMsgs = NexusNotificationListenerService.selectNotificationContent(
            rawTitle = "Alice Contact",
            rawText = "7 new messages",
            messagingEntries = (1..6).map { idx ->
                NexusNotificationListenerService.MessagingEntry("Alice Contact", "Line-$idx-" + "x".repeat(320))
            }
        )
        assertTrue(longMsgs.text!!.contains("Line-6-"))
    }

    @Test
    fun markAsReadExecutesActionRemovesCardAndStripsOldMessagesFromFuturePosts() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        f.sentEnvelopes.clear()

        val oldItems = (1..12).map { idx ->
            NexusNotificationListenerService.StyleMessageItem(
                sender = "Alice Contact",
                body = if (idx <= 2) "Hi" else "Old-$idx",
                timestampMs = 1_765_000_000_000L + idx * 1_000L
            )
        }
        val initialRec = NotificationRecord(
            key = "0|com.whatsapp|1|chat-alice",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            title = "Alice Contact",
            text = oldItems.takeLast(6).joinToString("\n") { it.body },
            subText = "12 new messages",
            postTimeMs = 1_765_000_012_000L,
            isClearable = true,
            styleItems = oldItems
        )
        f.osNotifications.add(initialRec)
        f.manager.onNotificationPosted(initialRec)
        assertEquals(1, f.sentPosts().size)

        var invokedMarkKey: String? = null
        f.markReadBehavior = { osKey, _ ->
            invokedMarkKey = osKey
            MarkReadResult.NATIVE_ACTION_SENT
        }

        f.sentEnvelopes.clear()
        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_MARK_READ,
            "req-mark-1",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationDismissPayload(initialRec.key))
        )
        assertEquals(initialRec.key, invokedMarkKey)
        val markAck = f.sentEnvelopes
            .filter { it.type == MessageTypes.NOTIFICATION_MARK_READ_ACK }
            .map { it to ProtocolJson.json.decodeFromJsonElement<NotificationDismissAckPayload>(it.payload!!) }
            .single()
        assertEquals("req-mark-1", markAck.first.replyTo)
        assertEquals(NotificationDismissAckStatuses.ACCEPTED, markAck.second.results.single().status)
        val markRemove = f.sentRemoves().single()
        assertEquals(NotificationRemoveReasons.MARKED_READ, markRemove.reason)
        assertEquals(listOf(initialRec.key), markRemove.notificationKeys)

        // Old messages lingering on OS (or snapshot resync) must remain hidden after mark-as-read
        f.sentEnvelopes.clear()
        f.requestSnapshot()
        assertTrue("Marked-read old messages must not reappear in snapshot", f.sentPosts().isEmpty())

        // Even if the app keeps appending old messages alongside new ones (and even if new text repeats "Hi"), ONLY new messages display!
        val newItems = oldItems + listOf(
            NexusNotificationListenerService.StyleMessageItem("Alice Contact", "Hi", 1_765_000_020_000L),
            NexusNotificationListenerService.StyleMessageItem("Alice Contact", "Ok reached", 1_765_000_021_000L)
        )
        val updatedRec = initialRec.copy(
            text = newItems.takeLast(6).joinToString("\n") { it.body },
            subText = "14 new messages",
            postTimeMs = 1_765_000_021_000L,
            styleItems = newItems
        )
        f.osNotifications.clear()
        f.osNotifications.add(updatedRec)
        f.sentEnvelopes.clear()
        f.manager.onNotificationPosted(updatedRec)

        val newPost = f.sentPosts().single()
        assertEquals("Hi\nOk reached", newPost.text)
        assertEquals("2 new messages", newPost.subText)
        assertFalse(newPost.text!!.contains("Old-"))

        // Second mark-as-read advances watermark monotonically; single next message shows without old ones
        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_MARK_READ,
            "req-mark-2",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationDismissPayload(initialRec.key))
        )
        val thirdMsg = NexusNotificationListenerService.StyleMessageItem("Alice Contact", "Call me", 1_765_000_030_000L)
        val thirdList = newItems + thirdMsg
        val thirdRec = updatedRec.copy(
            text = thirdList.takeLast(6).joinToString("\n") { it.body },
            subText = "15 new messages",
            postTimeMs = 1_765_000_030_000L,
            styleItems = thirdList
        )
        f.osNotifications.clear()
        f.osNotifications.add(thirdRec)
        f.sentEnvelopes.clear()
        f.manager.onNotificationPosted(thirdRec)

        val thirdPost = f.sentPosts().single()
        assertEquals("Call me", thirdPost.text)
        assertNull(thirdPost.subText)
    }

    @Test
    fun markAsReadActionSelectionIgnoresActivityAndReplyIntentsAndHandlesInboxWatermark() {
        val replyAndMarkRead = listOf(
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = false,
                hasRemoteInputs = true,
                semanticAction = 1,
                title = "Reply"
            ),
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = true,
                hasRemoteInputs = false,
                semanticAction = 2,
                title = "Mark as read"
            ),
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = false,
                hasRemoteInputs = false,
                semanticAction = 0,
                title = "Mark as read"
            )
        )
        assertEquals(2, NexusNotificationListenerService.selectMarkAsReadActionIndex(replyAndMarkRead))

        val semanticActionFirst = listOf(
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = false,
                hasRemoteInputs = false,
                semanticAction = 0,
                title = "Archive"
            ),
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = false,
                hasRemoteInputs = false,
                semanticAction = 2,
                title = "Read"
            )
        )
        assertEquals(1, NexusNotificationListenerService.selectMarkAsReadActionIndex(semanticActionFirst))

        // Untimestamped InboxStyle watermark strips old lines across sliding window updates & honors PAUSED state
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        val inboxOld = (1..4).map { NexusNotificationListenerService.StyleMessageItem(null, "Mail-$it", 0L) }
        val inboxRec = NotificationRecord(
            key = "0|com.mail|5|inbox",
            packageName = "com.mail",
            appName = "Mail",
            title = "Inbox",
            text = inboxOld.joinToString("\n") { it.body },
            subText = "4 new messages",
            postTimeMs = 1_765_000_005_000L,
            isClearable = false,
            styleItems = inboxOld,
            isInboxStyle = true
        )
        f.osNotifications.add(inboxRec)
        f.manager.onNotificationPosted(inboxRec)

        f.paused = true
        f.manager.refreshEnvironmentAndSettings()
        f.sentEnvelopes.clear()
        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_MARK_READ,
            "req-paused-mark",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationDismissPayload(inboxRec.key))
        )
        val pausedAck = ProtocolJson.json.decodeFromJsonElement<NotificationDismissAckPayload>(
            f.sentEnvelopes.single { it.type == MessageTypes.NOTIFICATION_MARK_READ_ACK }.payload!!
        )
        assertEquals(NotificationDismissAckStatuses.PAUSED, pausedAck.results.single().status)

        f.paused = false
        f.manager.refreshEnvironmentAndSettings()
        f.markReadBehavior = { _, _ -> MarkReadResult.WATERMARK_ONLY }
        f.sentEnvelopes.clear()
        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_MARK_READ,
            "req-ok-mark",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationDismissPayload(inboxRec.key))
        )
        assertTrue(f.sentRemoves().any { it.reason == NotificationRemoveReasons.MARKED_READ })

        // Rolling InboxStyle window drops Mail-1, keeps Mail-2..4, appends Mail-5 -> shows ONLY Mail-5!
        val rolledInbox = listOf("Mail-2", "Mail-3", "Mail-4", "Mail-5").map {
            NexusNotificationListenerService.StyleMessageItem(null, it, 0L)
        }
        val nextInbox = inboxRec.copy(
            text = rolledInbox.joinToString("\n") { it.body },
            subText = "4 new messages",
            postTimeMs = 1_765_000_010_000L,
            styleItems = rolledInbox
        )
        f.osNotifications.clear()
        f.osNotifications.add(nextInbox)
        f.sentEnvelopes.clear()
        f.manager.onNotificationPosted(nextInbox)
        val mailPost = f.sentPosts().single()
        assertEquals("Mail-5", mailPost.text)
    }

    @Test
    fun requestEnableFromPeerSurfacesPendingPromptWithoutSilentlyEnabling() {
        val f = Fixture().apply {
            mirroringEnabled = false
            permissionGranted = true
            listenerBound = true
        }
        f.manager.onSessionChanged(f.peer)
        f.sentEnvelopes.clear()

        f.manager.handleIncomingControlMessage(
            f.peer!!,
            MessageTypes.NOTIFICATION_SYNC,
            "req-enable-1",
            null,
            ProtocolJson.json.encodeToJsonElement(NotificationSyncPayload(action = NotificationSyncActions.REQUEST_ENABLE))
        )

        assertEquals(f.peer!!.id, f.manager.uiState.value.pendingEnableRequestHostId)
        assertFalse(f.manager.uiState.value.mirroringEnabled)
        val statuses = f.sentEnvelopes.filter { it.type == MessageTypes.NOTIFICATION_STATUS }
            .map { ProtocolJson.json.decodeFromJsonElement<NotificationStatusPayload>(it.payload!!) }
        assertTrue(statuses.any { it.status == NotificationMirrorStatuses.DISABLED })

        f.manager.onSessionChanged(null)
        assertNull(f.manager.uiState.value.pendingEnableRequestHostId)
    }

    @Test
    fun emptyExplicitAllowlistMirrorsZeroNotificationsAndMediaOrServiceAreFiltered() {
        var allowlistMode = true
        val f = Fixture()
        val mgr = NotificationMirrorManager(
            ownPackageName = "com.nexus.android",
            gateway = f.gateway,
            activePeer = { f.peer },
            sendSerializedEnvelope = { _, raw ->
                f.sentEnvelopes.add(ProtocolJson.json.decodeFromString(raw))
                true
            },
            isMirroringEnabledForHost = { true },
            isPausedProvider = { false },
            isHideContentProvider = { false },
            allowedPackagesProvider = { emptySet() },
            blockedPackagesProvider = { emptySet() },
            allowlistModeProvider = { allowlistMode },
            nowMs = { f.now },
            executor = DirectExecutorService(),
            scheduler = f.scheduler
        )
        mgr.onSessionChanged(f.peer)

        val chatMsg = NotificationRecord("0|com.whatsapp|1", "com.whatsapp", "WhatsApp", "Alice", "Hi", null, f.now, true)
        mgr.onNotificationPosted(chatMsg)
        assertEquals(0, f.sentPosts().size)

        // Switch to blocklist mode: media & low-value foreground service filtered, real chat delivered
        allowlistMode = false
        mgr.refreshEnvironmentAndSettings()
        f.sentEnvelopes.clear()

        val mediaRec = NotificationRecord("0|com.spotify|1", "com.spotify", "Spotify", "Song", "Artist", null, f.now, false, isMediaSession = true)
        val fgRec = NotificationRecord("0|com.vpn|1", "com.vpn", "VPN", "VPN", "Connected", null, f.now, false, isOngoing = true, category = "service")
        mgr.onNotificationPosted(mediaRec)
        mgr.onNotificationPosted(fgRec)
        assertEquals(0, f.sentPosts().size)

        mgr.onNotificationPosted(chatMsg)
        assertEquals(1, f.sentPosts().size)
    }

    @Test
    fun progressUpdatesAreCoalescedWithinWindowAndMultipleIndependentMessagesArrive() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        f.sentEnvelopes.clear()

        val msg1 = NotificationRecord("0|com.whatsapp|1", "com.whatsapp", "WhatsApp", "Alice", "Hello", null, f.now, true)
        val msg2 = NotificationRecord("0|com.whatsapp|2", "com.whatsapp", "WhatsApp", "Bob", "Hey", null, f.now + 10L, true)
        f.manager.onNotificationPosted(msg1)
        f.manager.onNotificationPosted(msg2)
        assertEquals(2, f.sentPosts().size)

        f.sentEnvelopes.clear()
        val prog1 = NotificationRecord("0|com.dl|1", "com.dl", "Downloader", "Download", "10%", null, f.now, false, isOngoing = true, isProgress = true)
        val prog2 = prog1.copy(text = "20%")
        val prog3 = prog1.copy(text = "50%")
        f.manager.onNotificationPosted(prog1)
        f.now += 300L
        f.manager.onNotificationPosted(prog2)
        f.now += 2000L
        f.manager.onNotificationPosted(prog3)

        assertEquals(2, f.sentPosts().size)
        assertEquals("10%", f.sentPosts()[0].text)
        assertEquals("50%", f.sentPosts()[1].text)
    }

    @Test
    fun notificationReplyDispatchesRemoteInputWithoutLoggingTextAndEnforcesStatus() {
        val f = Fixture()
        f.replyBehavior = { _, _ -> ReplyResult.SENT }
        f.manager.onSessionChanged(f.peer)
        f.sentEnvelopes.clear()
        f.diagnosticLogs.clear()

        val msg = NotificationRecord(
            key = "0|com.whatsapp|99",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            title = "Akash",
            text = "Coming?",
            subText = null,
            postTimeMs = f.now,
            isClearable = true,
            canReply = true,
            replyActionLabel = "Reply"
        )
        f.osNotifications.add(msg)
        f.manager.onNotificationPosted(msg)
        val firstPost = f.sentPosts().single()
        assertTrue(firstPost.canReply)
        assertEquals("Reply", firstPost.replyActionLabel)

        f.sentEnvelopes.clear()
        val secretReply = "Yes reaching in 5 mins secretXYZ"
        f.manager.handleIncomingControlMessage(
            peer = f.peer!!,
            type = MessageTypes.NOTIFICATION_REPLY,
            envelopeId = "env-reply-1",
            replyTo = null,
            payload = ProtocolJson.json.encodeToJsonElement(
                NotificationReplyPayload("0|com.whatsapp|99", secretReply)
            )
        )

        assertEquals(listOf("0|com.whatsapp|99" to secretReply), f.recordedReplies)
        val ackEnv = f.sentEnvelopes.single { it.type == MessageTypes.NOTIFICATION_REPLY_ACK }
        assertEquals("env-reply-1", ackEnv.replyTo)
        val ack = ProtocolJson.json.decodeFromJsonElement<NotificationReplyAckPayload>(ackEnv.payload!!)
        assertEquals(NotificationReplyAckStatuses.SENT, ack.status)
        assertEquals("0|com.whatsapp|99", ack.notificationKey)
        assertFalse(f.diagnosticLogs.any { it.contains(secretReply) })

        // While paused, reply returns PAUSED ack and does not invoke gateway.requestReply
        f.sentEnvelopes.clear()
        f.recordedReplies.clear()
        f.paused = true
        f.manager.handleIncomingControlMessage(
            peer = f.peer!!,
            type = MessageTypes.NOTIFICATION_REPLY,
            envelopeId = "env-reply-2",
            replyTo = null,
            payload = ProtocolJson.json.encodeToJsonElement(
                NotificationReplyPayload("0|com.whatsapp|99", "Second reply")
            )
        )
        assertTrue(f.recordedReplies.isEmpty())
        val pausedAckEnv = f.sentEnvelopes.single { it.type == MessageTypes.NOTIFICATION_REPLY_ACK }
        val pausedAck = ProtocolJson.json.decodeFromJsonElement<NotificationReplyAckPayload>(pausedAckEnv.payload!!)
        assertEquals(NotificationReplyAckStatuses.PAUSED, pausedAck.status)
    }

    @Test
    fun selectReplyActionIndexPrefersSemanticFreeFormRemoteInput() {
        val actions = listOf(
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = false,
                hasRemoteInputs = false,
                semanticAction = 2,
                title = "Mark as read",
                hasFreeFormRemoteInput = false
            ),
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = true,
                hasRemoteInputs = true,
                semanticAction = 1,
                title = "Reply Activity",
                hasFreeFormRemoteInput = true
            ),
            NexusNotificationListenerService.ActionDescriptor(
                hasIntent = true,
                isActivityIntent = false,
                hasRemoteInputs = true,
                semanticAction = 1,
                title = "Reply",
                hasFreeFormRemoteInput = true
            )
        )
        assertEquals(2, NexusNotificationListenerService.selectReplyActionIndex(actions))
    }

    @Test
    fun liveGroupSummaryDoesNotShadowReplyableChildNotification() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)

        val summary = rec(
            idx = 1,
            pkg = "com.whatsapp",
            app = "WhatsApp",
            title = "Papa Ji",
            text = "Hi",
            summary = true
        )
        val child = NotificationRecord(
            key = "0|com.whatsapp|2|tag",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            title = "Papa Ji",
            text = "Hi",
            subText = null,
            postTimeMs = f.now + 1L,
            isClearable = true,
            isGroupSummary = false,
            canReply = true,
            replyActionLabel = "Reply"
        )
        f.osNotifications.addAll(listOf(summary, child))
        f.sentEnvelopes.clear()

        f.manager.onNotificationPosted(summary)
        f.manager.onNotificationPosted(child)

        val posts = f.sentPosts()
        assertEquals(1, posts.size)
        assertEquals(child.key, posts.single().notificationKey)
        assertTrue(posts.single().canReply)
        assertEquals("Reply", posts.single().replyActionLabel)
    }

    @Test
    fun whatsappNewlineTaggedKeyHashesToValidWireKeyAndPreservesReply() {
        val f = Fixture()
        f.manager.onSessionChanged(f.peer)
        f.sentEnvelopes.clear()

        val waKeyWithNewline = "0|com.whatsapp|1|Elta99gNdAAs3O2J3dXEOEYzvOWAZt8w9YgbbT/pAgo=\n|10330"
        val waMsg = NotificationRecord(
            key = waKeyWithNewline,
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            title = "Papa Ji",
            text = "Hi",
            subText = null,
            postTimeMs = f.now,
            isClearable = true,
            isGroupSummary = false,
            canReply = true,
            replyActionLabel = "Reply"
        )
        f.osNotifications.add(waMsg)
        f.manager.onNotificationPosted(waMsg)

        val post = f.sentPosts().single()
        assertTrue(post.notificationKey.startsWith("ksha256:"))
        assertTrue(post.canReply)
        assertEquals("Reply", post.replyActionLabel)
    }

    @Test
    fun inboxStyleCollapsesConsecutiveDuplicateLines() {
        val extracted = NexusNotificationListenerService.selectNotificationContent(
            rawTitle = "Bhagya Sir",
            rawText = "sent you a Snap",
            inboxLines = listOf("sent you a Snap", "sent you a Snap")
        )
        assertEquals("sent you a Snap", extracted.text)
    }
}
