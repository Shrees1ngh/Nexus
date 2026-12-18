package com.nexus.android.notifications

import android.app.Notification
import android.app.Person
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.drawable.BitmapDrawable
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import android.util.Base64
import androidx.core.app.NotificationManagerCompat
import com.nexus.android.protocol.NotificationRemoveReasons
import java.io.ByteArrayOutputStream
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/**
 * Bound Android NotificationListenerService bridging live OS notifications to NotificationMirrorManager.
 * All heavy filtering, hashing, and network I/O is dispatched off the binder callback path onto
 * NotificationMirrorManager's serialized executor.
 */
class NexusNotificationListenerService : NotificationListenerService() {

    fun interface MediaListenerObserver {
        fun onListenerStateChanged(isBound: Boolean)
    }

    private val labelCache = ConcurrentHashMap<String, String>()
    private val iconCache = ConcurrentHashMap<String, String>()

    override fun onListenerConnected() {
        super.onListenerConnected()
        instanceRef.set(this)
        isBoundFlag.set(true)
        managerRef.get()?.onListenerConnected()
        val mediaObs = synchronized(mediaObserverLock) { mediaListenerRef }
        mediaObs?.onListenerStateChanged(true)
    }

    override fun onListenerDisconnected() {
        isBoundFlag.set(false)
        if (instanceRef.get() === this) {
            instanceRef.set(null)
        }
        managerRef.get()?.onListenerDisconnected()
        val mediaObs = synchronized(mediaObserverLock) { mediaListenerRef }
        mediaObs?.onListenerStateChanged(false)
        if (isPermissionGranted(this)) {
            requestRebind(this)
        }
        super.onListenerDisconnected()
    }

    override fun onDestroy() {
        isBoundFlag.set(false)
        if (instanceRef.get() === this) {
            instanceRef.set(null)
        }
        val mediaObs = synchronized(mediaObserverLock) { mediaListenerRef }
        mediaObs?.onListenerStateChanged(false)
        super.onDestroy()
    }

    override fun onNotificationPosted(sbn: StatusBarNotification?) {
        if (sbn == null) return
        val record = extractRecord(sbn) { pkg -> resolveAppLabel(pkg, sbn.notification?.extras) } ?: return
        managerRef.get()?.onNotificationPosted(record)
    }

    override fun onNotificationRemoved(
        sbn: StatusBarNotification?,
        rankingMap: RankingMap?,
        reason: Int
    ) {
        val key = sbn?.key ?: return
        val mappedReason = mapAndroidRemovalReason(reason)
        managerRef.get()?.onNotificationRemoved(key, mappedReason)
    }

    override fun onNotificationRemoved(sbn: StatusBarNotification?) {
        val key = sbn?.key ?: return
        managerRef.get()?.onNotificationRemoved(key, NotificationRemoveReasons.CANCELED)
    }

    private fun resolveAppLabel(packageName: String, extras: Bundle? = null): String {
        labelCache[packageName]?.let { return it }
        val resolved = runCatching {
            val pm = packageManager
            val appInfo = runCatching { pm.getApplicationInfo(packageName, 0) }.getOrNull()
                ?: extractEmbeddedApplicationInfo(extras)
            val pmLabel = appInfo?.let { pm.getApplicationLabel(it).toString().trim() }?.takeIf { it.isNotBlank() }
            pmLabel ?: extras?.getCharSequence("android.substName")?.toString()?.trim()?.takeIf { it.isNotBlank() }
        }.getOrNull()

        if (!resolved.isNullOrBlank()) {
            if (labelCache.size >= 512) {
                labelCache.clear()
            }
            labelCache.putIfAbsent(packageName, resolved)
            return resolved
        }
        return packageName
    }

    private fun resolveAppIconBase64(packageName: String): String? {
        if (packageName.isBlank()) return null
        iconCache[packageName]?.let { return it }
        val encoded = runCatching {
            val drawable = packageManager.getApplicationIcon(packageName)
            for (side in intArrayOf(48, 36)) {
                val bmp = Bitmap.createBitmap(side, side, Bitmap.Config.ARGB_8888)
                try {
                    val canvas = Canvas(bmp)
                    drawable.setBounds(0, 0, side, side)
                    drawable.draw(canvas)
                    val bytes = ByteArrayOutputStream().use { out ->
                        bmp.compress(Bitmap.CompressFormat.PNG, 100, out)
                        out.toByteArray()
                    }
                    if (bytes.size <= 4096) {
                        return@runCatching Base64.encodeToString(bytes, Base64.NO_WRAP)
                    }
                } finally {
                    if (drawable !is BitmapDrawable || drawable.bitmap !== bmp) {
                        bmp.recycle()
                    }
                }
            }
            null
        }.getOrNull()
        if (!encoded.isNullOrEmpty()) {
            if (iconCache.size >= 64) iconCache.clear()
            iconCache.putIfAbsent(packageName, encoded)
        }
        return encoded
    }

    fun readActiveSnapshot(): List<NotificationRecord>? {
        if (!isBoundFlag.get()) return null
        return runCatching {
            val sbns = activeNotifications ?: return@runCatching null
            sbns.mapNotNull { sbn -> extractRecord(sbn) { pkg -> resolveAppLabel(pkg, sbn.notification?.extras) } }
        }.getOrNull()
    }

    fun cancelByKey(key: String, activeRecord: NotificationRecord?): CancelResult {
        if (!isBoundFlag.get()) return CancelResult.LISTENER_DISCONNECTED
        if (activeRecord != null && !activeRecord.isClearable) {
            return CancelResult.NOT_CLEARABLE
        }

        val liveArray = runCatching { activeNotifications }.getOrNull()
        val liveMatch = liveArray?.firstOrNull { it.key == key }
        val precheck = evaluateCancelPrecheck(
            liveArrayPresent = liveArray != null,
            liveMatchClearable = liveMatch?.isClearable,
            activeRecord = activeRecord
        )
        if (precheck != null) return precheck

        return runCatching {
            cancelNotification(key)
            CancelResult.ACCEPTED
        }.getOrDefault(CancelResult.FAILED)
    }

    fun markAsReadByKey(key: String, activeRecord: NotificationRecord?): MarkReadResult {
        if (!isBoundFlag.get()) return MarkReadResult.LISTENER_DISCONNECTED

        val liveArray = runCatching { activeNotifications }.getOrNull()
        val liveMatch = liveArray?.firstOrNull { it.key == key }
        if (liveArray != null && liveMatch == null) {
            return MarkReadResult.NOT_FOUND
        }

        val liveNotif = liveMatch?.notification
        val actions = if (liveNotif != null) collectNotificationActions(liveNotif) else emptyList()
        if (actions.isNotEmpty()) {
            val descriptors = buildActionDescriptors(actions)
            val matchIndex = selectMarkAsReadActionIndex(descriptors)
            if (matchIndex >= 0) {
                val sent = runCatching {
                    actions[matchIndex].actionIntent.send()
                    true
                }.getOrDefault(false)
                if (sent) {
                    return MarkReadResult.NATIVE_ACTION_SENT
                }
            }
        }

        val canCancel = liveMatch?.isClearable ?: activeRecord?.isClearable ?: false
        if (canCancel) {
            return runCatching {
                cancelNotification(key)
                MarkReadResult.CLEARED_LOCALLY
            }.getOrDefault(MarkReadResult.FAILED)
        }

        return MarkReadResult.WATERMARK_ONLY
    }

    fun replyByKey(key: String, replyText: String): ReplyResult {
        if (!isBoundFlag.get()) return ReplyResult.LISTENER_DISCONNECTED
        if (replyText.isBlank()) return ReplyResult.FAILED

        val liveArray = runCatching { activeNotifications }.getOrNull()
        val liveMatch = liveArray?.firstOrNull { it.key == key }
        if (liveArray != null && liveMatch == null) {
            return ReplyResult.NOT_FOUND
        }
        val liveNotif = liveMatch?.notification ?: return ReplyResult.NOT_REPLYABLE
        val actions = collectNotificationActions(liveNotif)
        if (actions.isEmpty()) return ReplyResult.NOT_REPLYABLE
        val descriptors = buildActionDescriptors(actions)
        val replyIdx = selectReplyActionIndex(descriptors)
        if (replyIdx < 0) return ReplyResult.NOT_REPLYABLE

        val targetAction = actions[replyIdx]
        val remoteInputs = targetAction.remoteInputs ?: return ReplyResult.NOT_REPLYABLE
        val freeFormInputs = remoteInputs.filter { it.allowFreeFormInput }
        if (freeFormInputs.isEmpty()) return ReplyResult.NOT_REPLYABLE

        val resultsBundle = Bundle()
        for (ri in freeFormInputs) {
            resultsBundle.putCharSequence(ri.resultKey, replyText)
        }
        val fillInIntent = Intent()
        android.app.RemoteInput.addResultsToIntent(remoteInputs, fillInIntent, resultsBundle)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            android.app.RemoteInput.setResultsSource(fillInIntent, android.app.RemoteInput.SOURCE_FREE_FORM_INPUT)
        }

        return runCatching {
            targetAction.actionIntent.send(this, 0, fillInIntent)
            ReplyResult.SENT
        }.getOrDefault(ReplyResult.FAILED)
    }

    internal data class MessagingEntry(
        val sender: String?,
        val text: String? = null,
        val mimeType: String? = null,
        val hasUri: Boolean = false,
        val timestampMs: Long = 0L
    )

    data class StyleMessageItem(
        val sender: String?,
        val body: String,
        val timestampMs: Long = 0L
    )

    internal data class ActionDescriptor(
        val hasIntent: Boolean,
        val isActivityIntent: Boolean,
        val hasRemoteInputs: Boolean,
        val semanticAction: Int,
        val title: String?,
        val hasFreeFormRemoteInput: Boolean = false
    )

    internal data class ExtractedNotificationText(
        val title: String?,
        val text: String?,
        val subText: String?,
        val styleItems: List<StyleMessageItem> = emptyList(),
        val isInboxStyle: Boolean = false,
        val isGroupConversation: Boolean = false
    )

    companion object {
        private val instanceRef = AtomicReference<NexusNotificationListenerService?>(null)
        private val managerRef = AtomicReference<NotificationMirrorManager?>(null)
        private val mediaObserverLock = Any()
        @Volatile
        private var mediaListenerRef: MediaListenerObserver? = null
        private val isBoundFlag = AtomicBoolean(false)

        internal fun getAppIconBase64(packageName: String): String? =
            instanceRef.get()?.resolveAppIconBase64(packageName)

        internal fun evaluateCancelPrecheck(
            liveArrayPresent: Boolean,
            liveMatchClearable: Boolean?,
            activeRecord: NotificationRecord?
        ): CancelResult? {
            if (liveArrayPresent) {
                if (liveMatchClearable == null) return CancelResult.NOT_FOUND
                if (!liveMatchClearable) return CancelResult.NOT_CLEARABLE
                return null
            }
            if (activeRecord == null) return CancelResult.NOT_FOUND
            if (!activeRecord.isClearable) return CancelResult.NOT_CLEARABLE
            return null
        }

        fun attachManager(manager: NotificationMirrorManager?) {
            managerRef.set(manager)
            if (manager != null && isBoundFlag.get()) {
                manager.onListenerConnected()
            }
        }

        fun attachMediaObserver(observer: MediaListenerObserver?) {
            val boundNow = synchronized(mediaObserverLock) {
                if (mediaListenerRef === observer) return
                mediaListenerRef = observer
                isBoundFlag.get() && instanceRef.get() != null
            }
            observer?.onListenerStateChanged(boundNow)
        }

        fun isPermissionGranted(context: Context): Boolean =
            runCatching {
                NotificationManagerCompat.getEnabledListenerPackages(context).contains(context.packageName)
            }.getOrDefault(false)

        fun isListenerCurrentlyBound(): Boolean = isBoundFlag.get() && instanceRef.get() != null

        fun requestRebind(context: Context) {
            runCatching {
                requestRebind(ComponentName(context.applicationContext, NexusNotificationListenerService::class.java))
            }
        }

        fun createNotificationAccessIntent(context: Context? = null): Intent {
            if (context != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val component = ComponentName(context.applicationContext, NexusNotificationListenerService::class.java)
                return Intent(Settings.ACTION_NOTIFICATION_LISTENER_DETAIL_SETTINGS).apply {
                    putExtra(Settings.EXTRA_NOTIFICATION_LISTENER_COMPONENT_NAME, component.flattenToString())
                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                }
            }
            return Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }

        fun createAndroidGateway(context: Context): NotificationOsGateway {
            val appCtx = context.applicationContext
            return object : NotificationOsGateway {
                override fun isPermissionGranted(): Boolean = isPermissionGranted(appCtx)
                override fun isListenerBound(): Boolean = isListenerCurrentlyBound()
                override fun getActiveNotificationsSnapshot(): List<NotificationRecord>? =
                    instanceRef.get()?.readActiveSnapshot()
                override fun requestCancelNotification(key: String, activeRecord: NotificationRecord?): CancelResult =
                    instanceRef.get()?.cancelByKey(key, activeRecord) ?: CancelResult.LISTENER_DISCONNECTED
                override fun requestMarkAsRead(key: String, activeRecord: NotificationRecord?): MarkReadResult =
                    instanceRef.get()?.markAsReadByKey(key, activeRecord) ?: MarkReadResult.LISTENER_DISCONNECTED
                override fun requestReply(key: String, replyText: String): ReplyResult =
                    instanceRef.get()?.replyByKey(key, replyText) ?: ReplyResult.LISTENER_DISCONNECTED
                override fun requestRebind() {
                    requestRebind(appCtx)
                }
            }
        }

        fun mapAndroidRemovalReason(reason: Int): String = when (reason) {
            REASON_CLICK,
            REASON_CANCEL,
            REASON_CANCEL_ALL -> NotificationRemoveReasons.USER_DISMISSED
            REASON_TIMEOUT,
            REASON_SNOOZED -> NotificationRemoveReasons.EXPIRED
            else -> NotificationRemoveReasons.CANCELED
        }

        private const val MAX_RICH_STYLE_LINES = 6
        private const val MAX_RICH_STYLE_CHARS = 1200
        private const val SEMANTIC_ACTION_REPLY = 1
        private const val SEMANTIC_ACTION_MARK_AS_READ = 2

        private fun collectNotificationActions(notif: Notification): List<Notification.Action> {
            val merged = ArrayList<Notification.Action>(notif.actions?.size ?: 0)
            notif.actions?.let { merged.addAll(it) }
            val wearableActions = runCatching { Notification.WearableExtender(notif).actions }.getOrNull()
            if (!wearableActions.isNullOrEmpty()) {
                for (wa in wearableActions) {
                    if (merged.none { it === wa }) {
                        merged.add(wa)
                    }
                }
            }
            return merged
        }

        private fun buildActionDescriptors(actions: List<Notification.Action>): List<ActionDescriptor> =
            actions.map { action ->
                val intent = action.actionIntent
                val isActivity = intent != null &&
                    Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
                    runCatching { intent.isActivity }.getOrDefault(true)
                val semantic = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                    runCatching { action.semanticAction }.getOrDefault(Notification.Action.SEMANTIC_ACTION_NONE)
                } else {
                    0
                }
                val inputs = action.remoteInputs
                val hasFreeForm = !inputs.isNullOrEmpty() && inputs.any { it.allowFreeFormInput }
                ActionDescriptor(
                    hasIntent = intent != null,
                    isActivityIntent = isActivity,
                    hasRemoteInputs = !inputs.isNullOrEmpty(),
                    semanticAction = semantic,
                    title = action.title?.toString(),
                    hasFreeFormRemoteInput = hasFreeForm
                )
            }

        internal fun selectReplyActionIndex(actions: List<ActionDescriptor>): Int {
            for ((index, action) in actions.withIndex()) {
                if (action.hasIntent &&
                    !action.isActivityIntent &&
                    action.hasFreeFormRemoteInput &&
                    action.semanticAction == SEMANTIC_ACTION_REPLY
                ) {
                    return index
                }
            }
            for ((index, action) in actions.withIndex()) {
                if (!action.hasIntent || action.isActivityIntent || !action.hasFreeFormRemoteInput) continue
                val normalized = action.title?.trim()?.lowercase(Locale.ROOT) ?: continue
                if (normalized == "reply" || normalized.contains("reply")) {
                    return index
                }
            }
            for ((index, action) in actions.withIndex()) {
                if (action.hasIntent && !action.isActivityIntent && action.hasFreeFormRemoteInput) {
                    return index
                }
            }
            for ((index, action) in actions.withIndex()) {
                if (!action.hasIntent || !action.hasFreeFormRemoteInput) continue
                val normalized = action.title?.trim()?.lowercase(Locale.ROOT)
                if (action.semanticAction == SEMANTIC_ACTION_REPLY ||
                    (normalized != null && (normalized == "reply" || normalized.contains("reply")))
                ) {
                    return index
                }
            }
            return -1
        }

        internal fun selectMarkAsReadActionIndex(actions: List<ActionDescriptor>): Int {
            for ((index, action) in actions.withIndex()) {
                if (action.hasIntent &&
                    !action.isActivityIntent &&
                    !action.hasRemoteInputs &&
                    action.semanticAction == SEMANTIC_ACTION_MARK_AS_READ
                ) {
                    return index
                }
            }
            for ((index, action) in actions.withIndex()) {
                if (!action.hasIntent || action.isActivityIntent || action.hasRemoteInputs) continue
                val normalized = action.title?.trim()?.lowercase(Locale.ROOT) ?: continue
                if (normalized == "mark as read" ||
                    normalized == "mark read" ||
                    normalized.contains("mark as read")
                ) {
                    return index
                }
            }
            return -1
        }

        internal fun formatUnreadStyleSubset(
            title: String?,
            items: List<StyleMessageItem>,
            isInboxStyle: Boolean,
            isGroupConversation: Boolean,
            fallbackCountSubText: Boolean = true
        ): Pair<String?, String?> {
            if (items.isEmpty()) return null to null
            val formattedText = if (isInboxStyle) {
                formatInboxLines(items.map { it.body })
            } else {
                formatMessagingStyleEntries(
                    entries = items.map { MessagingEntry(sender = it.sender, text = it.body, timestampMs = it.timestampMs) },
                    title = title,
                    isGroupConversation = isGroupConversation
                )
            }
            val subText = if (fallbackCountSubText && formattedText != null && items.size > 1) {
                "${items.size} new messages"
            } else {
                null
            }
            return formattedText to subText
        }

        fun extractRecord(
            sbn: StatusBarNotification,
            appLabelResolver: (String) -> String
        ): NotificationRecord? {
            val pkg = sbn.packageName?.takeIf { it.isNotBlank() } ?: return null
            val key = sbn.key?.takeIf { it.isNotBlank() } ?: return null
            val notif = sbn.notification ?: return null
            val extras = notif.extras
            val convTitle = extras?.getCharSequence(Notification.EXTRA_CONVERSATION_TITLE)?.toString()
            val isGroupConv = extras?.getBoolean(Notification.EXTRA_IS_GROUP_CONVERSATION, false) == true
            val content = selectNotificationContent(
                rawTitle = extras?.getCharSequence(Notification.EXTRA_TITLE)?.toString(),
                rawBigTitle = extras?.getCharSequence(Notification.EXTRA_TITLE_BIG)?.toString(),
                rawConversationTitle = convTitle,
                rawBigText = extras?.getCharSequence(Notification.EXTRA_BIG_TEXT)?.toString(),
                rawText = extras?.getCharSequence(Notification.EXTRA_TEXT)?.toString(),
                rawSubText = extras?.getCharSequence(Notification.EXTRA_SUB_TEXT)?.toString(),
                rawSummaryText = extras?.getCharSequence(Notification.EXTRA_SUMMARY_TEXT)?.toString(),
                rawInfoText = extras?.getCharSequence(Notification.EXTRA_INFO_TEXT)?.toString(),
                rawTickerText = notif.tickerText?.toString(),
                isGroupConversation = isGroupConv,
                messagingEntries = extractMessagingEntries(extras),
                inboxLines = extractInboxLines(extras)
            )
            val isGroupSummary = (notif.flags and Notification.FLAG_GROUP_SUMMARY) != 0
            val isOngoing = (notif.flags and Notification.FLAG_ONGOING_EVENT) != 0
            val isLocalOnly = (notif.flags and Notification.FLAG_LOCAL_ONLY) != 0
            val category = notif.category
            val isMediaSession = category == Notification.CATEGORY_TRANSPORT ||
                extras?.containsKey(Notification.EXTRA_MEDIA_SESSION) == true
            val progMax = extras?.getInt(Notification.EXTRA_PROGRESS_MAX, 0) ?: 0
            val progIndet = extras?.getBoolean(Notification.EXTRA_PROGRESS_INDETERMINATE, false) == true
            val isProgress = progMax > 0 || progIndet
            val actions = collectNotificationActions(notif)
            val replyMeta = if (actions.isNotEmpty()) {
                val descriptors = buildActionDescriptors(actions)
                val idx = selectReplyActionIndex(descriptors)
                if (idx >= 0) {
                    true to descriptors[idx].title?.trim()?.takeIf { it.isNotBlank() }?.take(48)
                } else {
                    false to null
                }
            } else {
                false to null
            }
            val appName = appLabelResolver(pkg)
            return NotificationRecord(
                key = key,
                packageName = pkg,
                appName = appName,
                title = content.title,
                text = content.text,
                subText = content.subText,
                postTimeMs = sbn.postTime,
                isClearable = sbn.isClearable,
                isGroupSummary = isGroupSummary,
                groupKey = sbn.groupKey,
                styleItems = content.styleItems,
                isInboxStyle = content.isInboxStyle,
                isGroupConversation = content.isGroupConversation,
                rawConversationTitle = convTitle?.trim()?.takeIf { it.isNotBlank() },
                isOngoing = isOngoing,
                category = category,
                isMediaSession = isMediaSession,
                isProgress = isProgress,
                isLocalOnly = isLocalOnly,
                canReply = replyMeta.first,
                replyActionLabel = replyMeta.second
            )
        }

        internal fun selectNotificationContent(
            rawTitle: String? = null,
            rawBigTitle: String? = null,
            rawConversationTitle: String? = null,
            rawBigText: String? = null,
            rawText: String? = null,
            rawSubText: String? = null,
            rawSummaryText: String? = null,
            rawInfoText: String? = null,
            rawTickerText: String? = null,
            isGroupConversation: Boolean = false,
            messagingEntries: List<MessagingEntry> = emptyList(),
            inboxLines: List<String> = emptyList()
        ): ExtractedNotificationText {
            val title = firstNonBlankStr(rawTitle, rawBigTitle, rawConversationTitle)
            val messagingText = formatMessagingStyleEntries(
                entries = messagingEntries,
                title = title,
                isGroupConversation = isGroupConversation
            )
            val inboxText = formatInboxLines(inboxLines)
            val cleanBigText = rawBigText?.trim()?.takeIf { it.isNotBlank() }

            val preferBigTextOverSingleMessage =
                messagingEntries.count { resolveMessagingBody(it) != null } <= 1 &&
                    cleanBigText != null &&
                    (messagingText == null || cleanBigText.length > messagingText.length)

            val text = when {
                preferBigTextOverSingleMessage -> cleanBigText
                messagingText != null -> messagingText
                inboxText != null -> inboxText
                else -> firstNonBlankStr(
                    cleanBigText,
                    rawText,
                    rawSummaryText,
                    rawInfoText,
                    rawTickerText
                )
            }

            val usedRichStyle = text != null && (text == messagingText || text == inboxText)
            val cleanCollapsedText = rawText?.trim()?.takeIf { it.isNotBlank() }
            val distinctConversationTitle = rawConversationTitle?.trim()?.takeIf {
                it.isNotBlank() && !it.equals(title?.trim(), ignoreCase = true)
            }
            val collapsedContextSubText = if (
                usedRichStyle &&
                cleanCollapsedText != null &&
                !cleanCollapsedText.contains('\n') &&
                cleanCollapsedText.length <= 100 &&
                !cleanCollapsedText.equals(text, ignoreCase = true) &&
                !text.contains(cleanCollapsedText, ignoreCase = true)
            ) {
                cleanCollapsedText
            } else {
                null
            }

            val subText = firstNonBlankStr(
                rawSubText,
                distinctConversationTitle,
                collapsedContextSubText
            )

            val resolvedStyleItems: List<StyleMessageItem>
            val resolvedIsInboxStyle: Boolean
            when {
                text != null && text == messagingText -> {
                    resolvedStyleItems = messagingEntries.mapNotNull { entry ->
                        val body = resolveMessagingBody(entry) ?: return@mapNotNull null
                        StyleMessageItem(
                            sender = entry.sender?.trim()?.takeIf { it.isNotBlank() },
                            body = body,
                            timestampMs = entry.timestampMs
                        )
                    }
                    resolvedIsInboxStyle = false
                }
                text != null && text == inboxText -> {
                    resolvedStyleItems = inboxLines.mapNotNull { line ->
                        line.trim().takeIf { it.isNotBlank() }?.let { StyleMessageItem(sender = null, body = it) }
                    }
                    resolvedIsInboxStyle = true
                }
                else -> {
                    resolvedStyleItems = emptyList()
                    resolvedIsInboxStyle = false
                }
            }

            return ExtractedNotificationText(
                title = title,
                text = text,
                subText = subText,
                styleItems = resolvedStyleItems,
                isInboxStyle = resolvedIsInboxStyle,
                isGroupConversation = isGroupConversation
            )
        }

        private fun formatMessagingStyleEntries(
            entries: List<MessagingEntry>,
            title: String?,
            isGroupConversation: Boolean
        ): String? {
            if (entries.isEmpty()) return null
            val valid = entries.mapNotNull { entry ->
                val body = resolveMessagingBody(entry) ?: return@mapNotNull null
                entry.sender?.trim()?.takeIf { it.isNotBlank() } to body
            }
            if (valid.isEmpty()) return null

            val normalizedTitle = title?.trim()
            val distinctSenders = valid.mapNotNull { it.first }
                .distinctBy { it.lowercase(Locale.ROOT) }
            val includeSenderPrefix = isGroupConversation ||
                distinctSenders.size > 1 ||
                distinctSenders.any { sender -> normalizedTitle == null || !sender.equals(normalizedTitle, ignoreCase = true) }

            val selectedLines = ArrayList<String>(minOf(MAX_RICH_STYLE_LINES, valid.size))
            var usedChars = 0
            for (i in valid.indices.reversed()) {
                if (selectedLines.size >= MAX_RICH_STYLE_LINES) break
                val (sender, body) = valid[i]
                val formatted = if (includeSenderPrefix && sender != null) "$sender: $body" else body
                if (selectedLines.lastOrNull() == formatted) continue
                val extraLen = if (selectedLines.isEmpty()) formatted.length else formatted.length + 1
                if (selectedLines.isNotEmpty() && usedChars + extraLen > MAX_RICH_STYLE_CHARS) break
                selectedLines.add(formatted)
                usedChars += extraLen
            }
            if (selectedLines.isEmpty()) return null
            return selectedLines.asReversed().joinToString("\n")
        }

        private fun resolveMessagingBody(entry: MessagingEntry): String? {
            val clean = entry.text?.trim()?.takeIf { it.isNotBlank() }
            if (clean != null) return clean
            return describeMediaAttachment(entry.mimeType, entry.hasUri)
        }

        private fun describeMediaAttachment(mimeType: String?, hasUri: Boolean): String? {
            val mime = mimeType?.trim()?.lowercase(Locale.ROOT)
            return when {
                mime == null -> if (hasUri) "[Attachment]" else null
                mime.startsWith("image/") -> "[Photo]"
                mime.startsWith("video/") -> "[Video]"
                mime.startsWith("audio/") -> "[Voice message]"
                else -> "[Attachment]"
            }
        }

        private fun formatInboxLines(lines: List<String>): String? {
            if (lines.isEmpty()) return null
            val nonBlank = lines.mapNotNull { it.trim().takeIf { s -> s.isNotBlank() } }
            if (nonBlank.isEmpty()) return null
            val selected = ArrayList<String>(minOf(MAX_RICH_STYLE_LINES, nonBlank.size))
            var usedChars = 0
            for (line in nonBlank) {
                if (selected.size >= MAX_RICH_STYLE_LINES) break
                if (selected.lastOrNull() == line) continue
                val extraLen = if (selected.isEmpty()) line.length else line.length + 1
                if (selected.isNotEmpty() && usedChars + extraLen > MAX_RICH_STYLE_CHARS) break
                selected.add(line)
                usedChars += extraLen
            }
            return if (selected.isEmpty()) null else selected.joinToString("\n")
        }

        private fun firstNonBlankStr(vararg candidates: String?): String? {
            for (c in candidates) {
                val trimmed = c?.trim()
                if (!trimmed.isNullOrBlank()) return trimmed
            }
            return null
        }

        private fun extractEmbeddedApplicationInfo(extras: Bundle?): ApplicationInfo? {
            if (extras == null) return null
            return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                runCatching { extras.getParcelable("android.appInfo", ApplicationInfo::class.java) }.getOrNull()
            } else {
                @Suppress("DEPRECATION")
                runCatching { extras.getParcelable<android.os.Parcelable>("android.appInfo") as? ApplicationInfo }.getOrNull()
            }
        }

        private fun extractMessagingEntries(extras: Bundle?): List<MessagingEntry> {
            if (extras == null) return emptyList()
            val msgs = runCatching {
                @Suppress("DEPRECATION")
                extras.getParcelableArray(Notification.EXTRA_MESSAGES)
                    ?: extras.getParcelableArray(Notification.EXTRA_HISTORIC_MESSAGES)
            }.getOrNull() ?: return emptyList()

            val entries = ArrayList<MessagingEntry>(msgs.size)
            for (item in msgs) {
                val bundle = item as? Bundle ?: continue
                val msgText = bundle.getCharSequence("text")?.toString()
                val sender = extractSenderName(bundle)
                val mimeType = bundle.getString("type")
                @Suppress("DEPRECATION")
                val hasUri = bundle.containsKey("uri") && bundle.get("uri") != null
                val timestampMs = bundle.getLong("time", 0L).coerceAtLeast(0L)
                entries.add(MessagingEntry(sender = sender, text = msgText, mimeType = mimeType, hasUri = hasUri, timestampMs = timestampMs))
            }
            return entries
        }

        private fun extractSenderName(bundle: Bundle): String? {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                val person = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    runCatching { bundle.getParcelable("sender_person", Person::class.java) }.getOrNull()
                } else {
                    @Suppress("DEPRECATION")
                    runCatching { bundle.getParcelable<android.os.Parcelable>("sender_person") as? Person }.getOrNull()
                }
                val personName = person?.name?.toString()?.trim()
                if (!personName.isNullOrBlank()) return personName
            }
            return bundle.getCharSequence("sender")?.toString()?.trim()?.takeIf { it.isNotBlank() }
        }

        private fun extractInboxLines(extras: Bundle?): List<String> {
            val lines = extras?.getCharSequenceArray(Notification.EXTRA_TEXT_LINES) ?: return emptyList()
            return lines.mapNotNull { it?.toString()?.trim()?.takeIf { s -> s.isNotBlank() } }
        }

        fun resolveMirrorableInstalledApps(context: Context): List<Pair<String, String>> {
            val pm = context.packageManager
            val ownPkg = context.packageName
            return runCatching {
                val intent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
                @Suppress("DEPRECATION")
                val resolved = pm.queryIntentActivities(intent, PackageManager.MATCH_ALL)
                resolved
                    .mapNotNull { it.activityInfo?.packageName }
                    .distinct()
                    .filter { it != ownPkg }
                    .map { pkg ->
                        val label = runCatching {
                            val appInfo = pm.getApplicationInfo(pkg, 0)
                            pm.getApplicationLabel(appInfo).toString()
                        }.getOrDefault(pkg)
                        pkg to label
                    }
                    .sortedWith(compareBy({ it.second.lowercase() }, { it.first }))
            }.getOrDefault(emptyList())
        }
    }
}
