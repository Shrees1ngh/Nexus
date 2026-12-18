package com.nexus.android.notifications

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.NotificationDismissAckPayload
import com.nexus.android.protocol.NotificationDismissAckStatuses
import com.nexus.android.protocol.NotificationDismissAllPayload
import com.nexus.android.protocol.NotificationDismissPayload
import com.nexus.android.protocol.NotificationDismissResultPayload
import com.nexus.android.protocol.NotificationMirrorStatuses
import com.nexus.android.protocol.NotificationPostPayload
import com.nexus.android.protocol.NotificationProtocolBounds
import com.nexus.android.protocol.NotificationProtocolValidator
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
import com.nexus.android.protocol.ProtocolEnvelopeSerializer
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ProtocolNegotiator
import com.nexus.android.protocol.ProtocolValidator
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.time.Instant
import java.util.Locale
import java.util.UUID
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

data class NotificationPeer(
    val id: String,
    val session: Long,
    val supported: Boolean
)

data class NotificationRecord(
    val key: String,
    val packageName: String,
    val appName: String,
    val title: String?,
    val text: String?,
    val subText: String?,
    val postTimeMs: Long,
    val isClearable: Boolean,
    val isGroupSummary: Boolean = false,
    val groupKey: String? = null,
    val styleItems: List<NexusNotificationListenerService.StyleMessageItem> = emptyList(),
    val isInboxStyle: Boolean = false,
    val isGroupConversation: Boolean = false,
    val rawConversationTitle: String? = null,
    val isOngoing: Boolean = false,
    val category: String? = null,
    val isMediaSession: Boolean = false,
    val isProgress: Boolean = false,
    val isLocalOnly: Boolean = false,
    val canReply: Boolean = false,
    val replyActionLabel: String? = null
)

enum class CancelResult {
    ACCEPTED,
    NOT_FOUND,
    NOT_CLEARABLE,
    LISTENER_DISCONNECTED,
    FAILED
}

enum class MarkReadResult {
    NATIVE_ACTION_SENT,
    CLEARED_LOCALLY,
    WATERMARK_ONLY,
    NOT_FOUND,
    LISTENER_DISCONNECTED,
    FAILED
}

enum class ReplyResult {
    SENT,
    NOT_FOUND,
    NOT_REPLYABLE,
    LISTENER_DISCONNECTED,
    FAILED
}

interface NotificationOsGateway {
    fun isPermissionGranted(): Boolean
    fun isListenerBound(): Boolean
    fun getActiveNotificationsSnapshot(): List<NotificationRecord>?
    fun requestCancelNotification(key: String, activeRecord: NotificationRecord?): CancelResult
    fun requestMarkAsRead(key: String, activeRecord: NotificationRecord?): MarkReadResult = MarkReadResult.WATERMARK_ONLY
    fun requestReply(key: String, replyText: String): ReplyResult = ReplyResult.NOT_REPLYABLE
    fun requestRebind()
}

data class NotificationMirrorUiState(
    val status: String = NotificationMirrorStatuses.DISABLED,
    val permissionGranted: Boolean = false,
    val listenerBound: Boolean = false,
    val mirroringEnabled: Boolean = false,
    val paused: Boolean = false,
    val hideContent: Boolean = false,
    val peerSupportsNotifications: Boolean = true,
    val managedCount: Int = 0,
    val excludedCount: Int = 0,
    val osActiveCount: Int = 0,
    val filteredOutCount: Int = 0,
    val truncatedBeyondCap: Boolean = false,
    val rebindAttempts: Int = 0,
    val lastError: String? = null,
    val pendingEnableRequestHostId: String? = null,
    val receivedFromOsCount: Long = 0L,
    val filteredOutLiveCount: Long = 0L,
    val sentLivePostCount: Long = 0L,
    val sendFailedCount: Long = 0L,
    val lastFailureReason: String? = null
)

/**
 * Serializes Android notification capture, filtering, top-100 ranking, atomic snapshots,
 * sequence-ordered outbound frames, and bounded rebind recovery.
 */
class NotificationMirrorManager(
    private val ownPackageName: String,
    private val gateway: NotificationOsGateway,
    private val activePeer: () -> NotificationPeer?,
    private val sendSerializedEnvelope: (peer: NotificationPeer, rawJson: String) -> Boolean,
    private val isMirroringEnabledForHost: (hostId: String) -> Boolean,
    private val isPausedProvider: () -> Boolean,
    private val isHideContentProvider: () -> Boolean,
    private val allowedPackagesProvider: (hostId: String) -> Set<String>,
    private val blockedPackagesProvider: (hostId: String) -> Set<String>,
    private val allowlistModeProvider: (hostId: String) -> Boolean = { allowedPackagesProvider(it).isNotEmpty() },
    private val onEnableRequestedFromPeer: ((hostId: String) -> Unit)? = null,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val onDiagnosticLog: (String) -> Unit = {},
    private val executor: ExecutorService = Executors.newSingleThreadExecutor { r ->
        Thread(r, "nexus-notif-manager").apply { isDaemon = true }
    },
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "nexus-notif-rebind").apply { isDaemon = true }
    }
) {
    companion object {
        const val MAX_REBIND_ATTEMPTS = 5
        private const val PROGRESS_COALESCE_WINDOW_MS = 1_500L
        private val REBIND_BACKOFF_MS = longArrayOf(1_000L, 2_000L, 4_000L, 8_000L, 16_000L)
        private val REASON_EMISSION_ORDER = listOf(
            NotificationRemoveReasons.APP_BLOCKED,
            NotificationRemoveReasons.CAP_EVICTED,
            NotificationRemoveReasons.MARKED_READ,
            NotificationRemoveReasons.USER_DISMISSED,
            NotificationRemoveReasons.EXPIRED,
            NotificationRemoveReasons.CANCELED
        )
    }

    private data class NormalizedPost(
        val key: String,
        val packageName: String,
        val appName: String,
        val title: String?,
        val text: String?,
        val subText: String?,
        val postedAtIso: String,
        val canDismiss: Boolean,
        val contentHash: String,
        val canReply: Boolean,
        val replyActionLabel: String?
    )

    private data class StatusSnapshot(
        val status: String,
        val listenerBound: Boolean,
        val permissionGranted: Boolean,
        val mirroringEnabled: Boolean,
        val paused: Boolean,
        val hideContent: Boolean
    )

    private data class ReadWatermark(
        val markedPostTimeMs: Long,
        val maxMessageTimestampMs: Long,
        val isInboxStyle: Boolean,
        val styleItems: List<NexusNotificationListenerService.StyleMessageItem>,
        val markedTitle: String?,
        val markedText: String?
    )

    private class SessionRuntime(val peer: NotificationPeer) {
        var nextSequence: Long = 1L
        var lastEmittedStatus: StatusSnapshot? = null
        val managedRecords = LinkedHashMap<String, NotificationRecord>()
        val fingerprints = HashMap<String, String>()
        val excludedByCapKeys = LinkedHashSet<String>()
        val pendingRemovalReasons = HashMap<String, String>()
        val readWatermarksByKey = HashMap<String, ReadWatermark>()
        val readWatermarksByConversation = HashMap<String, ReadWatermark>()
        val wireKeyToOsKey = HashMap<String, String>()
        val osKeyToWireKey = HashMap<String, String>()
        val lastProgressSentMs = HashMap<String, Long>()
        val sentIconPackages = HashSet<String>()
        var lastHideContent: Boolean? = null
        var lastFilterSignature: Triple<Set<String>, Set<String>, Boolean>? = null
    }

    private val _uiState = MutableStateFlow(NotificationMirrorUiState())
    val uiState: StateFlow<NotificationMirrorUiState> = _uiState.asStateFlow()

    // Unidirectional lock rule: only allocate sequence & transmit serialized frame while holding sendLock.
    // Never update StateFlow, invoke logging callbacks, or query Android OS while holding sendLock.
    private val sendLock = Any()

    // Access restricted strictly to serialized manager executor thread.
    private var activeSession: SessionRuntime? = null
    private var rebindAttempts: Int = 0
    private var pendingRebindFuture: ScheduledFuture<*>? = null
    private var lastError: String? = null
    private var lastOsActiveCount: Int = 0
    private var lastFilteredOutCount: Int = 0
    private var pendingEnableRequestHostId: String? = null
    private var receivedFromOsCount: Long = 0L
    private var filteredOutLiveCount: Long = 0L
    private var sentLivePostCount: Long = 0L
    private var sendFailedCount: Long = 0L
    private var lastFailureReason: String? = null
    @Volatile
    private var shutdownStarted = false

    fun dismissPendingEnableRequest() {
        enqueue {
            pendingEnableRequestHostId = null
            publishUiStateOutsideLock()
        }
    }

    fun onSessionChanged(peer: NotificationPeer?) {
        enqueue {
            if (peer == null) {
                activeSession = null
                pendingEnableRequestHostId = null
                lastOsActiveCount = 0
                lastFilteredOutCount = 0
                cancelRebindTimerLocked()
                publishUiStateOutsideLock()
                return@enqueue
            }

            val existing = activeSession
            if (existing == null || existing.peer != peer) {
                activeSession = SessionRuntime(peer)
            }
            val session = activeSession!!
            if (peer.supported) {
                emitStatusIfNeededLocked(session, forceEmit = existing?.peer != peer)
                val status = computeStatusSnapshotLocked(session.peer.id)
                if (status.mirroringEnabled && status.permissionGranted) {
                    if (!status.listenerBound) {
                        scheduleRebindIfNeededLocked(status)
                    } else if (session.managedRecords.isEmpty()) {
                        seedBaselineFromOsLocked(session, status)
                    }
                }
            }
            publishUiStateOutsideLock()
        }
    }

    fun onListenerConnected() {
        enqueue {
            rebindAttempts = 0
            cancelRebindTimerLocked()
            val session = ensureSyncedSessionLocked()
            if (session != null && session.peer.supported) {
                emitStatusIfNeededLocked(session, forceEmit = true)
                val status = computeStatusSnapshotLocked(session.peer.id)
                if (status.mirroringEnabled && status.permissionGranted && status.listenerBound) {
                    seedBaselineFromOsLocked(session, status)
                }
            }
            publishUiStateOutsideLock()
        }
    }

    fun onListenerDisconnected() {
        enqueue {
            val session = ensureSyncedSessionLocked()
            if (session != null && session.peer.supported) {
                emitStatusIfNeededLocked(session, forceEmit = false)
                val status = computeStatusSnapshotLocked(session.peer.id)
                scheduleRebindIfNeededLocked(status)
            }
            publishUiStateOutsideLock()
        }
    }

    fun refreshEnvironmentAndSettings() {
        enqueue {
            val session = ensureSyncedSessionLocked()
            if (session != null && session.peer.supported) {
                val prevStatus = session.lastEmittedStatus
                emitStatusIfNeededLocked(session, forceEmit = false)
                val status = computeStatusSnapshotLocked(session.peer.id)
                if (status.mirroringEnabled && status.permissionGranted && !status.listenerBound) {
                    if (prevStatus == null || !prevStatus.mirroringEnabled || !prevStatus.permissionGranted || pendingRebindFuture == null) {
                        rebindAttempts = 0
                    }
                    scheduleRebindIfNeededLocked(status)
                } else if (!status.mirroringEnabled || !status.permissionGranted || status.listenerBound) {
                    if (status.listenerBound) rebindAttempts = 0
                    cancelRebindTimerLocked()
                }
                val becameDisabledOrDenied = !status.mirroringEnabled || !status.permissionGranted
                if (becameDisabledOrDenied) {
                    session.managedRecords.clear()
                    session.fingerprints.clear()
                    session.excludedByCapKeys.clear()
                    session.pendingRemovalReasons.clear()
                    session.readWatermarksByKey.clear()
                    session.readWatermarksByConversation.clear()
                    session.wireKeyToOsKey.clear()
                    session.osKeyToWireKey.clear()
                    lastOsActiveCount = 0
                    lastFilteredOutCount = 0
                } else {
                    val currentFilterSig = Triple(
                        allowedPackagesProvider(session.peer.id),
                        blockedPackagesProvider(session.peer.id),
                        allowlistModeProvider(session.peer.id)
                    )
                    val newlyActivatedOrResumed =
                        prevStatus == null ||
                        !prevStatus.mirroringEnabled ||
                        !prevStatus.permissionGranted ||
                        prevStatus.paused != status.paused
                    val contentOrFilterChanged =
                        prevStatus?.hideContent != status.hideContent ||
                        session.lastFilterSignature != currentFilterSig
                    if (status.mirroringEnabled && status.permissionGranted) {
                        pendingEnableRequestHostId = null
                    }
                    if (status.listenerBound) {
                        if (contentOrFilterChanged && !newlyActivatedOrResumed) {
                            reconcileActiveNotificationsLocked(session, status)
                        } else if (session.managedRecords.isEmpty() || newlyActivatedOrResumed) {
                            seedBaselineFromOsLocked(session, status)
                        }
                    }
                }
            }
            publishUiStateOutsideLock()
        }
    }

    fun onNotificationPosted(record: NotificationRecord) {
        enqueue {
            receivedFromOsCount++
            val session = ensureSyncedSessionLocked() ?: run {
                lastFailureReason = "disconnected"
                emitLogOutsideLock("[Notifications] Ignored live notification while disconnected from PC.")
                publishUiStateOutsideLock()
                return@enqueue
            }
            if (!session.peer.supported) {
                lastFailureReason = "peer_unsupported"
                publishUiStateOutsideLock()
                return@enqueue
            }
            val status = computeStatusSnapshotLocked(session.peer.id)
            emitStatusIfNeededLocked(session, forceEmit = false)
            if (!status.mirroringEnabled || !status.permissionGranted || !status.listenerBound) {
                lastFailureReason = status.status
                publishUiStateOutsideLock()
                return@enqueue
            }

            if (record.isGroupSummary) {
                val osHasChild = gateway.getActiveNotificationsSnapshot()?.any { other ->
                    other.key != record.key &&
                        !other.isGroupSummary &&
                        other.packageName == record.packageName &&
                        (!other.title.isNullOrBlank() || !other.text.isNullOrBlank()) &&
                        (record.groupKey == null || other.groupKey == null || other.groupKey == record.groupKey)
                } == true
                if (osHasChild) {
                    filteredOutLiveCount++
                    publishUiStateOutsideLock()
                    return@enqueue
                }
            }

            val allowed = allowedPackagesProvider(session.peer.id)
            val blocked = blockedPackagesProvider(session.peer.id)
            val allowlistMode = allowlistModeProvider(session.peer.id)
            val wireRec = normalizeWireRecordLocked(session, record)
            if (wireRec == null) {
                filteredOutLiveCount++
                publishUiStateOutsideLock()
                return@enqueue
            }

            val unread = applyReadWatermarkLocked(session, wireRec)
            val eligible = unread != null && isEligible(
                unread,
                session.managedRecords.values + unread,
                allowed,
                blocked,
                allowlistMode
            )

            if (!eligible || unread == null) {
                filteredOutLiveCount++
                if (session.managedRecords.containsKey(wireRec.key)) {
                    if (sendRemoveBatches(session, listOf(wireRec.key), NotificationRemoveReasons.APP_BLOCKED)) {
                        session.managedRecords.remove(wireRec.key)
                        session.fingerprints.remove(wireRec.key)
                        session.lastProgressSentMs.remove(wireRec.key)
                    }
                }
                publishUiStateOutsideLock()
                return@enqueue
            }

            if (status.paused || status.status != NotificationMirrorStatuses.CONNECTED) {
                publishUiStateOutsideLock()
                return@enqueue
            }

            val normalized = normalizePost(unread, status.hideContent)
            val signature = postSignature(normalized)
            val prevSignature = session.fingerprints[unread.key]
            if (prevSignature == signature) {
                session.managedRecords[unread.key] = unread
                publishUiStateOutsideLock()
                return@enqueue
            }

            val now = nowMs()
            val lastProgAt = session.lastProgressSentMs[unread.key]
            if (unread.isProgress && prevSignature != null && lastProgAt != null && (now - lastProgAt) < PROGRESS_COALESCE_WINDOW_MS) {
                // Coalesce rapid intermediate progress updates without dropping final state
                session.managedRecords[unread.key] = unread
                publishUiStateOutsideLock()
                return@enqueue
            }

            if (session.managedRecords.size >= NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE &&
                !session.managedRecords.containsKey(unread.key)
            ) {
                reconcileActiveNotificationsLocked(session, status, postedRecord = record)
                publishUiStateOutsideLock()
                return@enqueue
            }
            if (!unread.isGroupSummary) {
                val staleSummaries = session.managedRecords.values
                    .filter { it.isGroupSummary && it.packageName == unread.packageName }
                    .map { it.key }
                if (staleSummaries.isNotEmpty() &&
                    sendRemoveBatches(session, staleSummaries, NotificationRemoveReasons.CANCELED)
                ) {
                    for (sumKey in staleSummaries) {
                        session.managedRecords.remove(sumKey)
                        session.fingerprints.remove(sumKey)
                        session.lastProgressSentMs.remove(sumKey)
                    }
                    lastFilteredOutCount += staleSummaries.size
                }
            }

            val iconBase64 = if (!status.hideContent && !session.sentIconPackages.contains(normalized.packageName)) {
                NexusNotificationListenerService.getAppIconBase64(normalized.packageName)
            } else {
                null
            }
            var sent = sendSequencedFrame(session) { seq ->
                ProtocolEnvelope(
                    v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                    type = MessageTypes.NOTIFICATION_POST,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = Instant.ofEpochMilli(now).toString(),
                    payload = ProtocolJson.json.encodeToJsonElement(
                        NotificationPostPayload(
                            notificationKey = normalized.key,
                            packageName = normalized.packageName,
                            appName = normalized.appName,
                            title = normalized.title,
                            text = normalized.text,
                            subText = normalized.subText,
                            postedAtUtc = normalized.postedAtIso,
                            canDismiss = normalized.canDismiss,
                            contentHash = normalized.contentHash,
                            sequenceNumber = seq,
                            isSnapshot = false,
                            syncId = null,
                            canReply = normalized.canReply,
                            replyActionLabel = normalized.replyActionLabel,
                            appIconBase64 = iconBase64
                        )
                    )
                )
            }
            if (!sent && iconBase64 != null) {
                sent = sendSequencedFrame(session) { seq ->
                    ProtocolEnvelope(
                        v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                        type = MessageTypes.NOTIFICATION_POST,
                        id = UUID.randomUUID().toString(),
                        timestampUtc = Instant.ofEpochMilli(now).toString(),
                        payload = ProtocolJson.json.encodeToJsonElement(
                            NotificationPostPayload(
                                notificationKey = normalized.key,
                                packageName = normalized.packageName,
                                appName = normalized.appName,
                                title = normalized.title,
                                text = normalized.text,
                                subText = normalized.subText,
                                postedAtUtc = normalized.postedAtIso,
                                canDismiss = normalized.canDismiss,
                                contentHash = normalized.contentHash,
                                sequenceNumber = seq,
                                isSnapshot = false,
                                syncId = null,
                                canReply = normalized.canReply,
                                replyActionLabel = normalized.replyActionLabel,
                                appIconBase64 = null
                            )
                        )
                    )
                }
            }
            if (sent) {
                if (iconBase64 != null) session.sentIconPackages.add(normalized.packageName)
                sentLivePostCount++
                session.managedRecords[unread.key] = unread
                session.fingerprints[unread.key] = signature
                if (unread.isProgress) session.lastProgressSentMs[unread.key] = now
                lastFailureReason = null
                emitLogOutsideLock("[Notifications] Sent live post (managed=${session.managedRecords.size}, totalSent=$sentLivePostCount).")
            } else {
                sendFailedCount++
                lastFailureReason = "ws_send_failed"
                emitLogOutsideLock("[Notifications] Failed sending live notification post.")
            }
            publishUiStateOutsideLock()
        }
    }

    fun onNotificationRemoved(notificationKey: String, reason: String) {
        enqueue {
            val session = ensureSyncedSessionLocked() ?: run {
                publishUiStateOutsideLock()
                return@enqueue
            }
            if (!session.peer.supported) return@enqueue
            val wireKey = resolveWireKeyLocked(session, notificationKey) ?: return@enqueue
            val status = computeStatusSnapshotLocked(session.peer.id)
            emitStatusIfNeededLocked(session, forceEmit = false)
            if (status.mirroringEnabled && status.permissionGranted && status.listenerBound) {
                val currentFilterSig = Triple(
                    allowedPackagesProvider(session.peer.id),
                    blockedPackagesProvider(session.peer.id),
                    allowlistModeProvider(session.peer.id)
                )
                if (session.excludedByCapKeys.isNotEmpty() || session.lastFilterSignature != currentFilterSig) {
                    session.pendingRemovalReasons[wireKey] = reason
                    reconcileActiveNotificationsLocked(session, status, removedWireKey = wireKey)
                } else if (session.managedRecords.containsKey(wireKey)) {
                    if (sendRemoveBatches(session, listOf(wireKey), reason)) {
                        session.managedRecords.remove(wireKey)
                        session.fingerprints.remove(wireKey)
                        session.lastProgressSentMs.remove(wireKey)
                        session.wireKeyToOsKey.remove(wireKey)?.let { osKey -> session.osKeyToWireKey.remove(osKey) }
                    }
                }
            }
            publishUiStateOutsideLock()
        }
    }

    fun handleIncomingControlMessage(
        peer: NotificationPeer,
        type: String,
        envelopeId: String,
        replyTo: String?,
        payload: JsonElement?
    ) {
        enqueue {
            val session = ensureSyncedSessionLocked()
            if (session == null || session.peer != peer || !peer.supported) {
                return@enqueue
            }
            when (type) {
                MessageTypes.NOTIFICATION_SYNC -> handleSyncLocked(session, payload)
                MessageTypes.NOTIFICATION_DISMISS -> handleDismissLocked(session, envelopeId, payload)
                MessageTypes.NOTIFICATION_DISMISS_ALL -> handleDismissAllLocked(session, envelopeId, payload)
                MessageTypes.NOTIFICATION_MARK_READ -> handleMarkReadLocked(session, envelopeId, payload)
                MessageTypes.NOTIFICATION_REPLY -> handleReplyLocked(session, envelopeId, payload)
            }
            publishUiStateOutsideLock()
        }
    }

    fun shutdown() {
        shutdownStarted = true
        pendingRebindFuture?.cancel(false)
        pendingRebindFuture = null
        executor.shutdown()
        scheduler.shutdown()
    }

    private fun enqueue(task: () -> Unit) {
        if (shutdownStarted) return
        executor.execute {
            if (!shutdownStarted) {
                try {
                    task()
                } catch (ex: Exception) {
                    lastError = "Notification manager error (${ex.javaClass.simpleName})."
                    emitLogOutsideLock("[Notifications] Processing error: ${ex.javaClass.simpleName}")
                    publishUiStateOutsideLock()
                }
            }
        }
    }

    private fun ensureSyncedSessionLocked(): SessionRuntime? {
        val currentPeer = activePeer()
        if (currentPeer == null) {
            activeSession = null
            cancelRebindTimerLocked()
            return null
        }
        val existing = activeSession
        if (existing == null || existing.peer != currentPeer) {
            activeSession = SessionRuntime(currentPeer)
        }
        return activeSession
    }

    private fun computeStatusSnapshotLocked(hostId: String): StatusSnapshot {
        val mirroringEnabled = isMirroringEnabledForHost(hostId)
        val permissionGranted = gateway.isPermissionGranted()
        val paused = isPausedProvider()
        val rawBound = gateway.isListenerBound()
        val effectiveBound = permissionGranted && rawBound
        val hideContent = isHideContentProvider()
        val resolved = NotificationProtocolValidator.resolveExpectedStatus(
            mirroringEnabled = mirroringEnabled,
            permissionGranted = permissionGranted,
            paused = paused,
            listenerBound = effectiveBound
        )
        return StatusSnapshot(
            status = resolved,
            listenerBound = effectiveBound,
            permissionGranted = permissionGranted,
            mirroringEnabled = mirroringEnabled,
            paused = paused,
            hideContent = hideContent
        )
    }

    private fun emitStatusIfNeededLocked(session: SessionRuntime, forceEmit: Boolean): Boolean {
        val status = computeStatusSnapshotLocked(session.peer.id)
        if (!forceEmit && session.lastEmittedStatus == status) {
            return true
        }

        val sent = sendSequencedFrame(session) { seq ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_STATUS,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationStatusPayload(
                        status = status.status,
                        listenerBound = status.listenerBound,
                        permissionGranted = status.permissionGranted,
                        mirroringEnabled = status.mirroringEnabled,
                        paused = status.paused,
                        hideContent = status.hideContent,
                        sequenceNumber = seq,
                        updatedAtUtc = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
                    )
                )
            )
        }
        if (sent) {
            session.lastEmittedStatus = status
            emitLogOutsideLock("[Notifications] Status=${status.status} bound=${status.listenerBound} perm=${status.permissionGranted} paused=${status.paused}")
        }
        return sent
    }

    private fun reconcileActiveNotificationsLocked(
        session: SessionRuntime,
        status: StatusSnapshot,
        postedRecord: NotificationRecord? = null,
        removedWireKey: String? = null
    ) {
        if (!status.mirroringEnabled || !status.permissionGranted || !status.listenerBound) {
            return
        }

        val osList = gateway.getActiveNotificationsSnapshot() ?: run {
            emitLogOutsideLock("[Notifications] Active OS notification snapshot unavailable during reconcile.")
            emitStatusIfNeededLocked(session, forceEmit = false)
            return
        }

        val activeByKey = LinkedHashMap<String, NotificationRecord>(osList.size + 1)
        for (rawRec in osList) {
            val wireRec = normalizeWireRecordLocked(session, rawRec) ?: continue
            activeByKey[wireRec.key] = wireRec
        }
        if (postedRecord != null) {
            val wirePosted = normalizeWireRecordLocked(session, postedRecord)
            if (wirePosted != null) {
                activeByKey[wirePosted.key] = wirePosted
            }
        }
        if (removedWireKey != null) {
            activeByKey.remove(removedWireKey)
        }

        val allowed = allowedPackagesProvider(session.peer.id)
        val blocked = blockedPackagesProvider(session.peer.id)
        val allowlistMode = allowlistModeProvider(session.peer.id)
        session.lastFilterSignature = Triple(allowed, blocked, allowlistMode)
        session.lastHideContent = status.hideContent

        val unreadCandidates = activeByKey.values.mapNotNull { applyReadWatermarkLocked(session, it) }
        val eligibleRanked = unreadCandidates
            .filter { isEligible(it, unreadCandidates, allowed, blocked, allowlistMode) }
            .sortedWith(compareByDescending<NotificationRecord> { it.postTimeMs }.thenBy { it.key })
        lastOsActiveCount = activeByKey.size
        lastFilteredOutCount = (activeByKey.size - eligibleRanked.size).coerceAtLeast(0)

        val targetManaged = eligibleRanked.take(NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE)
        val targetManagedByKey = targetManaged.associateBy { it.key }
        val targetExcludedKeys = eligibleRanked.drop(NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE)
            .mapTo(LinkedHashSet()) { it.key }

        // 1. Identify removals & group strictly by actual removal reason (never guess user_dismissed on rescan).
        val removedByReason = LinkedHashMap<String, MutableList<String>>()
        val removedKeys = session.managedRecords.keys.filter { it !in targetManagedByKey }
        for (key in removedKeys) {
            val explicitReason = session.pendingRemovalReasons.remove(key)
            val reason = when {
                key in targetExcludedKeys -> NotificationRemoveReasons.CAP_EVICTED
                explicitReason != null -> explicitReason
                activeByKey.containsKey(key) -> NotificationRemoveReasons.APP_BLOCKED
                else -> NotificationRemoveReasons.CANCELED
            }
            removedByReason.getOrPut(reason) { mutableListOf() }.add(key)
        }
        // Clean stale removal hints for keys not in managed set.
        for (key in removedKeys) {
            session.pendingRemovalReasons.remove(key)
        }

        for (reason in REASON_EMISSION_ORDER) {
            val keysForReason = removedByReason[reason] ?: continue
            keysForReason.sort()
            if (!sendRemoveBatches(session, keysForReason, reason)) {
                return
            }
            for (k in keysForReason) {
                session.managedRecords.remove(k)
                session.fingerprints.remove(k)
                if (!activeByKey.containsKey(k)) {
                    session.wireKeyToOsKey.remove(k)?.let { osKey -> session.osKeyToWireKey.remove(osKey) }
                }
            }
        }

        // Update excluded keys set immediately (validated against current active notifications).
        session.excludedByCapKeys.clear()
        session.excludedByCapKeys.addAll(targetExcludedKeys)

        // 2. While paused, continue removals above but suppress all new/updated/promoted posts.
        if (status.paused || status.status != NotificationMirrorStatuses.CONNECTED) {
            return
        }

        // 3. Emit posts for newly added, updated, unblocked, or promoted entries in ranked order.
        for (record in targetManaged) {
            val normalized = normalizePost(record, status.hideContent)
            val signature = postSignature(normalized)
            val prevSignature = session.fingerprints[record.key]
            if (prevSignature == signature) {
                session.managedRecords[record.key] = record
                continue
            }

            val iconBase64 = if (!status.hideContent && !session.sentIconPackages.contains(normalized.packageName)) {
                NexusNotificationListenerService.getAppIconBase64(normalized.packageName)
            } else {
                null
            }
            val sent = sendSequencedFrame(session) { seq ->
                ProtocolEnvelope(
                    v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                    type = MessageTypes.NOTIFICATION_POST,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                    payload = ProtocolJson.json.encodeToJsonElement(
                        NotificationPostPayload(
                            notificationKey = normalized.key,
                            packageName = normalized.packageName,
                            appName = normalized.appName,
                            title = normalized.title,
                            text = normalized.text,
                            subText = normalized.subText,
                            postedAtUtc = normalized.postedAtIso,
                            canDismiss = normalized.canDismiss,
                            contentHash = normalized.contentHash,
                            sequenceNumber = seq,
                            isSnapshot = false,
                            syncId = null,
                            canReply = normalized.canReply,
                            replyActionLabel = normalized.replyActionLabel,
                            appIconBase64 = iconBase64
                        )
                    )
                )
            }
            if (!sent) {
                emitLogOutsideLock("[Notifications] Failed sending live notification post.")
                return
            }
            if (iconBase64 != null) session.sentIconPackages.add(normalized.packageName)
            session.managedRecords[record.key] = record
            session.fingerprints[record.key] = signature
            emitLogOutsideLock("[Notifications] Sent live post (managed=${session.managedRecords.size}, osRaw=$lastOsActiveCount).")
        }
    }

    private fun handleSyncLocked(session: SessionRuntime, payload: JsonElement?) {
        val sync = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<NotificationSyncPayload>(it) }.getOrNull() }
        val validation = NotificationProtocolValidator.validateSync(sync)
        if (!validation.isValid || sync == null) {
            lastError = validation.errorMessage
            return
        }
        if (sync.action == NotificationSyncActions.REQUEST_ENABLE) {
            pendingEnableRequestHostId = session.peer.id
            emitStatusIfNeededLocked(session, forceEmit = true)
            onEnableRequestedFromPeer?.invoke(session.peer.id)
            emitLogOutsideLock("[Notifications] Received enable request from PC; awaiting user authorization.")
            return
        }
        if (sync.action != NotificationSyncActions.REQUEST_SNAPSHOT) {
            return
        }

        val status = computeStatusSnapshotLocked(session.peer.id)
        if (status.status != NotificationMirrorStatuses.CONNECTED) {
            emitStatusIfNeededLocked(session, forceEmit = true)
            emitLogOutsideLock("[Notifications] Ignored snapshot request because status=${status.status}.")
            return
        }

        val osList = gateway.getActiveNotificationsSnapshot()
        if (osList == null) {
            emitLogOutsideLock("[Notifications] Ignored snapshot request: OS activeNotifications returned null.")
            emitStatusIfNeededLocked(session, forceEmit = true)
            return
        }

        val allowed = allowedPackagesProvider(session.peer.id)
        val blocked = blockedPackagesProvider(session.peer.id)
        val allowlistMode = allowlistModeProvider(session.peer.id)
        val wireRecords = osList.mapNotNull { normalizeWireRecordLocked(session, it) }
        val unreadCandidates = wireRecords.mapNotNull { applyReadWatermarkLocked(session, it) }
        val eligibleRanked = unreadCandidates
            .filter { isEligible(it, unreadCandidates, allowed, blocked, allowlistMode) }
            .sortedWith(compareByDescending<NotificationRecord> { it.postTimeMs }.thenBy { it.key })
        lastOsActiveCount = wireRecords.size
        lastFilteredOutCount = (wireRecords.size - eligibleRanked.size).coerceAtLeast(0)

        val truncatedBeyondCap = eligibleRanked.size > NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE
        val capturedManaged = eligibleRanked.take(NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE)
        val capturedExcludedKeys = eligibleRanked.drop(NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE)
            .mapTo(LinkedHashSet()) { it.key }
        val normalizedPosts = capturedManaged.map { it to normalizePost(it, status.hideContent) }
        val manifestKeys = normalizedPosts.map { it.second.key }
        val syncId = UUID.randomUUID().toString()

        // Pack manifest chunks before acquiring sendLock for begin so totalManifestChunks is exact
        // even when long keys dynamically split across safe UTF-8 envelope bounds.
        val packedManifestBatches = if (manifestKeys.isEmpty()) {
            emptyList()
        } else {
            val (packed, packErr) = ProtocolEnvelopeSerializer.tryPackBatches(
                items = manifestKeys,
                maxCountPerBatch = NotificationProtocolBounds.MAX_MANIFEST_CHUNK_KEYS
            ) { envId, chunk ->
                ProtocolEnvelope(
                    v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                    type = MessageTypes.NOTIFICATION_SYNC,
                    id = envId,
                    timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                    payload = ProtocolJson.json.encodeToJsonElement(
                        NotificationSyncPayload(
                            action = NotificationSyncActions.SNAPSHOT,
                            stage = NotificationSyncStages.MANIFEST_CHUNK,
                            syncId = syncId,
                            totalSnapshotKeys = normalizedPosts.size,
                            chunkIndex = NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE - 1,
                            totalManifestChunks = NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE,
                            snapshotKeys = chunk,
                            sequenceNumber = Long.MAX_VALUE / 2
                        )
                    )
                )
            }
            if (packErr != null || packed == null) {
                lastError = packErr
                emitLogOutsideLock("[Notifications] Manifest pack failed before begin: $packErr")
                return
            }
            packed
        }
        val totalManifestChunks = packedManifestBatches.size

        // Guarantee begin ordering under sendLock before releasing lock or advancing sequence/state.
        var beginSent = false
        synchronized(sendLock) {
            if (activePeer() != session.peer) {
                return
            }
            val beginSeq = session.nextSequence
            val beginEnv = ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_SYNC,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationSyncPayload(
                        action = NotificationSyncActions.SNAPSHOT,
                        stage = NotificationSyncStages.BEGIN,
                        syncId = syncId,
                        expectedItemCount = normalizedPosts.size,
                        totalSnapshotKeys = normalizedPosts.size,
                        totalManifestChunks = totalManifestChunks,
                        truncatedBeyondCap = truncatedBeyondCap,
                        sequenceNumber = beginSeq
                    )
                )
            )
            val serializedBegin = ProtocolEnvelopeSerializer.serializeAndValidate(beginEnv)
            if (serializedBegin.IsValidSafe() && sendSerializedEnvelope(session.peer, serializedBegin.rawJson!!)) {
                session.nextSequence = beginSeq + 1L
                beginSent = true
            }
        }

        if (!beginSent) {
            emitLogOutsideLock("[Notifications] Failed sending snapshot begin; discarded sync=${syncId.take(8)}.")
            return
        }

        for ((idx, batch) in packedManifestBatches.withIndex()) {
            val sent = sendSequencedFrame(session) { seq ->
                ProtocolEnvelope(
                    v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                    type = MessageTypes.NOTIFICATION_SYNC,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                    payload = ProtocolJson.json.encodeToJsonElement(
                        NotificationSyncPayload(
                            action = NotificationSyncActions.SNAPSHOT,
                            stage = NotificationSyncStages.MANIFEST_CHUNK,
                            syncId = syncId,
                            totalSnapshotKeys = normalizedPosts.size,
                            chunkIndex = idx,
                            totalManifestChunks = totalManifestChunks,
                            snapshotKeys = batch.items,
                            sequenceNumber = seq
                        )
                    )
                )
            }
            if (!sent) {
                abortSnapshotBestEffort(session, syncId, "manifest_chunk_send_failed")
                return
            }
        }

        var sentCount = 0
        for ((_, normalized) in normalizedPosts) {
            val sent = sendSequencedFrame(session) { seq ->
                ProtocolEnvelope(
                    v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                    type = MessageTypes.NOTIFICATION_POST,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                    payload = ProtocolJson.json.encodeToJsonElement(
                        NotificationPostPayload(
                            notificationKey = normalized.key,
                            packageName = normalized.packageName,
                            appName = normalized.appName,
                            title = normalized.title,
                            text = normalized.text,
                            subText = normalized.subText,
                            postedAtUtc = normalized.postedAtIso,
                            canDismiss = normalized.canDismiss,
                            contentHash = normalized.contentHash,
                            sequenceNumber = seq,
                            isSnapshot = true,
                            syncId = syncId,
                            canReply = normalized.canReply,
                            replyActionLabel = normalized.replyActionLabel
                        )
                    )
                )
            }
            if (!sent) {
                abortSnapshotBestEffort(session, syncId, "snapshot_post_send_failed")
                return
            }
            sentCount++
        }

        val endSent = sendSequencedFrame(session) { seq ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_SYNC,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationSyncPayload(
                        action = NotificationSyncActions.SNAPSHOT,
                        stage = NotificationSyncStages.END,
                        syncId = syncId,
                        expectedItemCount = normalizedPosts.size,
                        sentItemCount = sentCount,
                        totalSnapshotKeys = normalizedPosts.size,
                        totalManifestChunks = totalManifestChunks,
                        complete = true,
                        truncatedBeyondCap = truncatedBeyondCap,
                        sequenceNumber = seq
                    )
                )
            )
        }

        if (endSent) {
            session.managedRecords.clear()
            session.fingerprints.clear()
            for ((rec, normalized) in normalizedPosts) {
                session.managedRecords[rec.key] = rec
                session.fingerprints[rec.key] = postSignature(normalized)
            }
            session.excludedByCapKeys.clear()
            session.excludedByCapKeys.addAll(capturedExcludedKeys)
            session.lastFilterSignature = Triple(allowed, blocked, allowlistMode)
            session.lastHideContent = status.hideContent
            emitLogOutsideLock("[Notifications] Sent atomic snapshot (${normalizedPosts.size} items, osRaw=${wireRecords.size}, filtered=$lastFilteredOutCount, chunks=$totalManifestChunks, truncated=$truncatedBeyondCap).")
        } else {
            abortSnapshotBestEffort(session, syncId, "snapshot_end_send_failed")
        }
    }

    private fun handleDismissLocked(session: SessionRuntime, envelopeId: String, payload: JsonElement?) {
        val dismiss = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<NotificationDismissPayload>(it) }.getOrNull() }
        val validation = NotificationProtocolValidator.validateDismiss(dismiss, envelopeId)
        if (!validation.isValid || dismiss == null) {
            lastError = validation.errorMessage
            return
        }
        processDismissKeys(session, envelopeId, listOf(dismiss.notificationKey))
    }

    private fun handleDismissAllLocked(session: SessionRuntime, envelopeId: String, payload: JsonElement?) {
        val dismissAll = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<NotificationDismissAllPayload>(it) }.getOrNull() }
        val validation = NotificationProtocolValidator.validateDismissAll(dismissAll, envelopeId)
        if (!validation.isValid || dismissAll == null) {
            lastError = validation.errorMessage
            return
        }
        processDismissKeys(session, envelopeId, dismissAll.notificationKeys)
    }

    private fun handleMarkReadLocked(session: SessionRuntime, envelopeId: String, payload: JsonElement?) {
        val req = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<NotificationDismissPayload>(it) }.getOrNull() }
        val validation = NotificationProtocolValidator.validateMarkRead(req, envelopeId)
        if (!validation.isValid || req == null) {
            lastError = validation.errorMessage
            return
        }

        val key = req.notificationKey
        val status = computeStatusSnapshotLocked(session.peer.id)
        val failureAck = when (status.status) {
            NotificationMirrorStatuses.DISABLED -> NotificationDismissAckStatuses.SYNC_DISABLED
            NotificationMirrorStatuses.PERMISSION_DENIED -> NotificationDismissAckStatuses.PERMISSION_DENIED
            NotificationMirrorStatuses.PAUSED -> NotificationDismissAckStatuses.PAUSED
            NotificationMirrorStatuses.LISTENER_DISCONNECTED -> NotificationDismissAckStatuses.LISTENER_DISCONNECTED
            else -> null
        }
        if (failureAck != null) {
            sendSingleAckFrame(session, MessageTypes.NOTIFICATION_MARK_READ_ACK, envelopeId, key, failureAck)
            return
        }

        val osSnapshot = gateway.getActiveNotificationsSnapshot()
        val activeByWireKey = osSnapshot
            ?.mapNotNull { normalizeWireRecordLocked(session, it) }
            ?.associateBy { it.key }
            ?: emptyMap()
        val targetRecord = activeByWireKey[key] ?: session.managedRecords[key]
        val osKey = session.wireKeyToOsKey[key] ?: key
        val markResult = gateway.requestMarkAsRead(osKey, targetRecord)

        when (markResult) {
            MarkReadResult.LISTENER_DISCONNECTED -> {
                sendSingleAckFrame(session, MessageTypes.NOTIFICATION_MARK_READ_ACK, envelopeId, key, NotificationDismissAckStatuses.LISTENER_DISCONNECTED)
                return
            }
            MarkReadResult.FAILED -> {
                sendSingleAckFrame(session, MessageTypes.NOTIFICATION_MARK_READ_ACK, envelopeId, key, NotificationDismissAckStatuses.FAILED)
                return
            }
            MarkReadResult.NOT_FOUND,
            MarkReadResult.NATIVE_ACTION_SENT,
            MarkReadResult.CLEARED_LOCALLY,
            MarkReadResult.WATERMARK_ONLY -> {
                if (targetRecord != null) {
                    recordReadWatermarkLocked(session, key, targetRecord)
                }
                val ackStatus = if (markResult == MarkReadResult.NOT_FOUND && targetRecord == null) {
                    NotificationDismissAckStatuses.NOT_FOUND
                } else {
                    NotificationDismissAckStatuses.ACCEPTED
                }
                sendSingleAckFrame(session, MessageTypes.NOTIFICATION_MARK_READ_ACK, envelopeId, key, ackStatus)
                if (session.managedRecords.containsKey(key)) {
                    session.pendingRemovalReasons[key] = NotificationRemoveReasons.MARKED_READ
                    reconcileActiveNotificationsLocked(session, status, removedWireKey = key)
                }
                emitLogOutsideLock("[Notifications] Marked notification as read ($markResult).")
            }
        }
    }

    private fun handleReplyLocked(session: SessionRuntime, envelopeId: String, payload: JsonElement?) {
        val req = payload?.let { runCatching { ProtocolJson.json.decodeFromJsonElement<NotificationReplyPayload>(it) }.getOrNull() }
        val validation = NotificationProtocolValidator.validateReply(req, envelopeId)
        if (!validation.isValid || req == null) {
            lastError = validation.errorMessage
            return
        }

        val key = req.notificationKey
        val status = computeStatusSnapshotLocked(session.peer.id)
        val failureStatus = when (status.status) {
            NotificationMirrorStatuses.DISABLED -> NotificationReplyAckStatuses.SYNC_DISABLED
            NotificationMirrorStatuses.PERMISSION_DENIED -> NotificationReplyAckStatuses.PERMISSION_DENIED
            NotificationMirrorStatuses.PAUSED -> NotificationReplyAckStatuses.PAUSED
            NotificationMirrorStatuses.LISTENER_DISCONNECTED -> NotificationReplyAckStatuses.LISTENER_DISCONNECTED
            else -> null
        }
        if (failureStatus != null) {
            sendReplyAckFrame(session, envelopeId, key, failureStatus, null)
            return
        }

        val osKey = session.wireKeyToOsKey[key] ?: key
        val result = gateway.requestReply(osKey, req.replyText)
        val (ackStatus, reason) = when (result) {
            ReplyResult.SENT -> NotificationReplyAckStatuses.SENT to null
            ReplyResult.NOT_FOUND -> NotificationReplyAckStatuses.NOT_FOUND to "Notification is no longer active on phone."
            ReplyResult.NOT_REPLYABLE -> NotificationReplyAckStatuses.NOT_REPLYABLE to "This notification does not support quick reply."
            ReplyResult.LISTENER_DISCONNECTED -> NotificationReplyAckStatuses.LISTENER_DISCONNECTED to "Notification access is disconnected on phone."
            ReplyResult.FAILED -> NotificationReplyAckStatuses.FAILED to "Phone failed to send notification reply."
        }
        sendReplyAckFrame(session, envelopeId, key, ackStatus, reason)
        emitLogOutsideLock("[Notifications] Handled notification reply ($result).")
    }

    private fun sendReplyAckFrame(
        session: SessionRuntime,
        requestEnvelopeId: String,
        notificationKey: String,
        status: String,
        reason: String?
    ) {
        sendSequencedFrame(session) { seq ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_REPLY_ACK,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                replyTo = requestEnvelopeId,
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationReplyAckPayload(
                        notificationKey = notificationKey,
                        status = status,
                        sequenceNumber = seq,
                        reason = reason
                    )
                )
            )
        }
    }

    private fun sendSingleAckFrame(
        session: SessionRuntime,
        ackMessageType: String,
        requestEnvelopeId: String,
        notificationKey: String,
        ackStatus: String
    ) {
        sendSequencedFrame(session) { seq ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = ackMessageType,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationDismissAckPayload(
                        results = listOf(NotificationDismissResultPayload(notificationKey, ackStatus)),
                        sequenceNumber = seq
                    )
                ),
                replyTo = requestEnvelopeId
            )
        }
    }

    private fun processDismissKeys(session: SessionRuntime, requestEnvelopeId: String, keys: List<String>) {
        val status = computeStatusSnapshotLocked(session.peer.id)
        val activeSnapshot = if (status.status == NotificationMirrorStatuses.CONNECTED) {
            gateway.getActiveNotificationsSnapshot()
        } else {
            null
        }
        val activeByWireKey = activeSnapshot
            ?.mapNotNull { normalizeWireRecordLocked(session, it) }
            ?.associateBy { it.key }
            ?: emptyMap()

        val results = keys.map { key ->
            val ackStatus = when (status.status) {
                NotificationMirrorStatuses.DISABLED -> NotificationDismissAckStatuses.SYNC_DISABLED
                NotificationMirrorStatuses.PERMISSION_DENIED -> NotificationDismissAckStatuses.PERMISSION_DENIED
                NotificationMirrorStatuses.PAUSED -> NotificationDismissAckStatuses.PAUSED
                NotificationMirrorStatuses.LISTENER_DISCONNECTED -> NotificationDismissAckStatuses.LISTENER_DISCONNECTED
                else -> {
                    val osKey = session.wireKeyToOsKey[key] ?: key
                    when (gateway.requestCancelNotification(osKey, activeByWireKey[key])) {
                        CancelResult.ACCEPTED -> NotificationDismissAckStatuses.ACCEPTED
                        CancelResult.NOT_FOUND -> NotificationDismissAckStatuses.NOT_FOUND
                        CancelResult.NOT_CLEARABLE -> NotificationDismissAckStatuses.NOT_CLEARABLE
                        CancelResult.LISTENER_DISCONNECTED -> NotificationDismissAckStatuses.LISTENER_DISCONNECTED
                        CancelResult.FAILED -> NotificationDismissAckStatuses.FAILED
                    }
                }
            }
            NotificationDismissResultPayload(notificationKey = key, status = ackStatus)
        }

        val (probeChunks, err) = ProtocolEnvelopeSerializer.tryPackBatches(
            items = results,
            maxCountPerBatch = NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE
        ) { envId, chunk ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_DISMISS_ACK,
                id = envId,
                timestampUtc = "2026-12-10T12:34:56.123456789Z",
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationDismissAckPayload(chunk, Long.MAX_VALUE / 2)
                ),
                replyTo = requestEnvelopeId
            )
        }

        if (err != null || probeChunks == null) {
            lastError = err
            return
        }

        for (chunk in probeChunks) {
            sendSequencedFrame(session) { seq ->
                ProtocolEnvelope(
                    v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                    type = MessageTypes.NOTIFICATION_DISMISS_ACK,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                    payload = ProtocolJson.json.encodeToJsonElement(
                        NotificationDismissAckPayload(chunk.items, seq)
                    ),
                    replyTo = requestEnvelopeId
                )
            }
        }
    }

    private fun sendRemoveBatches(session: SessionRuntime, keys: List<String>, reason: String): Boolean {
        val (chunks, err) = ProtocolEnvelopeSerializer.tryPackBatches(
            items = keys,
            maxCountPerBatch = NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE
        ) { envId, chunk ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_REMOVE,
                id = envId,
                timestampUtc = "2026-12-10T12:34:56.123456789Z",
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationRemovePayload(chunk, reason, Long.MAX_VALUE / 2)
                )
            )
        }
        if (err != null || chunks == null) {
            lastError = err
            return false
        }

        for (chunk in chunks) {
            val sent = sendSequencedFrame(session) { seq ->
                ProtocolEnvelope(
                    v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                    type = MessageTypes.NOTIFICATION_REMOVE,
                    id = UUID.randomUUID().toString(),
                    timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                    payload = ProtocolJson.json.encodeToJsonElement(
                        NotificationRemovePayload(chunk.items, reason, seq)
                    )
                )
            }
            if (!sent) return false
        }
        return true
    }

    private fun abortSnapshotBestEffort(session: SessionRuntime, syncId: String, reason: String) {
        sendSequencedFrame(session) { seq ->
            ProtocolEnvelope(
                v = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
                type = MessageTypes.NOTIFICATION_SYNC,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.ofEpochMilli(nowMs()).toString(),
                payload = ProtocolJson.json.encodeToJsonElement(
                    NotificationSyncPayload(
                        action = NotificationSyncActions.SNAPSHOT,
                        stage = NotificationSyncStages.ABORT,
                        syncId = syncId,
                        complete = false,
                        reason = reason,
                        sequenceNumber = seq
                    )
                )
            )
        }
        emitLogOutsideLock("[Notifications] Aborted snapshot ($reason).")
    }

    private fun sendSequencedFrame(
        session: SessionRuntime,
        buildEnvelope: (sequenceNumber: Long) -> ProtocolEnvelope
    ): Boolean {
        var sentOk = false
        var failReason: String? = null
        synchronized(sendLock) {
            if (activePeer() != session.peer) {
                return false
            }
            val seq = session.nextSequence
            val env = buildEnvelope(seq)
            val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(env)
            if (!serialized.isValid || serialized.rawJson == null) {
                failReason = serialized.errorMessage ?: "Envelope validation failed."
                return false
            }
            sentOk = sendSerializedEnvelope(session.peer, serialized.rawJson)
            if (sentOk) {
                session.nextSequence = seq + 1L
            }
        }
        if (failReason != null) {
            lastError = failReason
            emitLogOutsideLock("[Notifications] Serialization failure: $failReason")
        }
        return sentOk
    }

    private fun scheduleRebindIfNeededLocked(status: StatusSnapshot) {
        if (!status.permissionGranted || !status.mirroringEnabled || status.listenerBound) {
            return
        }
        if (pendingRebindFuture != null || rebindAttempts >= MAX_REBIND_ATTEMPTS || shutdownStarted) {
            return
        }
        val delayMs = REBIND_BACKOFF_MS[minOf(rebindAttempts, REBIND_BACKOFF_MS.lastIndex)]
        rebindAttempts++
        pendingRebindFuture = scheduler.schedule({
            pendingRebindFuture = null
            if (!shutdownStarted && gateway.isPermissionGranted() && !gateway.isListenerBound()) {
                gateway.requestRebind()
            }
        }, delayMs, TimeUnit.MILLISECONDS)
        emitLogOutsideLock("[Notifications] Scheduled listener rebind attempt $rebindAttempts/$MAX_REBIND_ATTEMPTS in ${delayMs}ms.")
    }

    private fun cancelRebindTimerLocked() {
        pendingRebindFuture?.cancel(false)
        pendingRebindFuture = null
    }

    private fun seedBaselineFromOsLocked(session: SessionRuntime, status: StatusSnapshot) {
        val osList = gateway.getActiveNotificationsSnapshot() ?: return
        val allowed = allowedPackagesProvider(session.peer.id)
        val blocked = blockedPackagesProvider(session.peer.id)
        val allowlistMode = allowlistModeProvider(session.peer.id)
        val wireRecords = osList.mapNotNull { normalizeWireRecordLocked(session, it) }
        val unreadCandidates = wireRecords.mapNotNull { applyReadWatermarkLocked(session, it) }
        val eligibleRanked = unreadCandidates
            .filter { isEligible(it, unreadCandidates, allowed, blocked, allowlistMode) }
            .sortedWith(compareByDescending<NotificationRecord> { it.postTimeMs }.thenBy { it.key })
        lastOsActiveCount = wireRecords.size
        lastFilteredOutCount = (wireRecords.size - eligibleRanked.size).coerceAtLeast(0)

        session.managedRecords.clear()
        session.fingerprints.clear()
        for (rec in eligibleRanked.take(NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE)) {
            session.managedRecords[rec.key] = rec
            session.fingerprints[rec.key] = postSignature(normalizePost(rec, status.hideContent))
        }
        session.excludedByCapKeys.clear()
        eligibleRanked.drop(NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE)
            .mapTo(session.excludedByCapKeys) { it.key }
        session.lastFilterSignature = Triple(allowed, blocked, allowlistMode)
        session.lastHideContent = status.hideContent
    }

    private fun resolveWireKeyLocked(session: SessionRuntime, osKey: String): String? {
        if (osKey.isBlank() || osKey.any { ch ->
                val code = ch.code
                (code < 0x20 && ch != '\n' && ch != '\r') || code == 0x7F
            }
        ) {
            return null
        }
        session.osKeyToWireKey[osKey]?.let { return it }
        val wireKey = if (NotificationProtocolValidator.validateNotificationKey(osKey).isValid) {
            osKey
        } else {
            val digest = MessageDigest.getInstance("SHA-256")
                .digest(osKey.toByteArray(StandardCharsets.UTF_8))
                .joinToString("") { "%02x".format(Locale.ROOT, it) }
            "ksha256:$digest"
        }
        session.osKeyToWireKey[osKey] = wireKey
        session.wireKeyToOsKey[wireKey] = osKey
        return wireKey
    }

    private fun conversationKey(record: NotificationRecord): String? {
        val pkg = record.packageName.trim()
        val title = record.title?.trim()?.lowercase(Locale.ROOT)?.takeIf { it.isNotEmpty() } ?: return null
        if (pkg.isBlank()) return null
        return "$pkg|$title"
    }

    private fun recordReadWatermarkLocked(session: SessionRuntime, wireKey: String, record: NotificationRecord) {
        val convKey = conversationKey(record)
        val prev = session.readWatermarksByKey[wireKey] ?: convKey?.let { session.readWatermarksByConversation[it] }
        val rawMaxTs = record.styleItems.maxOfOrNull { it.timestampMs } ?: 0L
        val combinedItems = when {
            record.styleItems.isNotEmpty() -> {
                if (prev != null && prev.styleItems.isNotEmpty() && prev.isInboxStyle == record.isInboxStyle) {
                    mergeStyleHistory(prev.styleItems, record.styleItems)
                } else {
                    record.styleItems
                }
            }
            else -> prev?.styleItems ?: emptyList()
        }
        val watermark = ReadWatermark(
            markedPostTimeMs = maxOf(prev?.markedPostTimeMs ?: 0L, record.postTimeMs),
            maxMessageTimestampMs = maxOf(prev?.maxMessageTimestampMs ?: 0L, rawMaxTs),
            isInboxStyle = record.isInboxStyle,
            styleItems = combinedItems,
            markedTitle = record.title,
            markedText = record.text
        )
        session.readWatermarksByKey[wireKey] = watermark
        if (convKey != null) {
            session.readWatermarksByConversation[convKey] = watermark
        }
    }

    private fun mergeStyleHistory(
        previous: List<NexusNotificationListenerService.StyleMessageItem>,
        current: List<NexusNotificationListenerService.StyleMessageItem>
    ): List<NexusNotificationListenerService.StyleMessageItem> {
        val overlap = countAlignedPrefixDrop(previous, current)
        return (previous + current.drop(overlap)).takeLast(64)
    }

    private fun applyReadWatermarkLocked(session: SessionRuntime, record: NotificationRecord): NotificationRecord? {
        val wm = session.readWatermarksByKey[record.key]
            ?: conversationKey(record)?.let { session.readWatermarksByConversation[it] }
            ?: return record

        if (record.styleItems.isNotEmpty()) {
            val hasTimestamps = wm.maxMessageTimestampMs > 0L && record.styleItems.any { it.timestampMs > 0L }
            val unreadItems = if (hasTimestamps) {
                val strictlyNewer = record.styleItems.filter { it.timestampMs > wm.maxMessageTimestampMs }
                if (strictlyNewer.isNotEmpty() || record.styleItems.all { it.timestampMs > 0L }) {
                    strictlyNewer
                } else {
                    val drop = countAlignedPrefixDrop(wm.styleItems, record.styleItems)
                    record.styleItems.drop(drop)
                }
            } else {
                val drop = countAlignedPrefixDrop(wm.styleItems, record.styleItems)
                record.styleItems.drop(drop)
            }

            if (unreadItems.isEmpty()) {
                return null
            }
            if (unreadItems.size == record.styleItems.size) {
                return record
            }

            val (filteredText, countSubText) = NexusNotificationListenerService.formatUnreadStyleSubset(
                title = record.title,
                items = unreadItems,
                isInboxStyle = record.isInboxStyle,
                isGroupConversation = record.isGroupConversation
            )
            val distinctConvTitle = record.rawConversationTitle?.takeIf {
                !it.equals(record.title?.trim(), ignoreCase = true)
            }
            return record.copy(
                text = filteredText ?: record.text,
                subText = distinctConvTitle ?: countSubText,
                styleItems = unreadItems
            )
        }

        // Plain non-style notification: suppress re-displaying the identical read text/title at or before watermark time.
        val sameTitle = (record.title?.trim() ?: "") == (wm.markedTitle?.trim() ?: "")
        val sameText = (record.text?.trim() ?: "") == (wm.markedText?.trim() ?: "")
        if (sameTitle && sameText && record.postTimeMs <= wm.markedPostTimeMs) {
            return null
        }
        return record
    }

    private fun countAlignedPrefixDrop(
        marked: List<NexusNotificationListenerService.StyleMessageItem>,
        incoming: List<NexusNotificationListenerService.StyleMessageItem>
    ): Int {
        if (marked.isEmpty() || incoming.isEmpty()) return 0
        val wmSig = marked.map { (it.sender?.trim() ?: "") to it.body.trim() }
        val inSig = incoming.map { (it.sender?.trim() ?: "") to it.body.trim() }

        if (inSig.size >= wmSig.size && inSig.subList(0, wmSig.size) == wmSig) {
            return wmSig.size
        }

        val maxSlide = minOf(wmSig.size - 1, inSig.size)
        for (len in maxSlide downTo 2) {
            if (wmSig.subList(wmSig.size - len, wmSig.size) == inSig.subList(0, len)) {
                return len
            }
        }
        return 0
    }

    private fun normalizeWireRecordLocked(session: SessionRuntime, record: NotificationRecord): NotificationRecord? {
        val wireKey = resolveWireKeyLocked(session, record.key) ?: return null
        return if (wireKey == record.key) record else record.copy(key = wireKey)
    }

    private fun isEligible(
        record: NotificationRecord,
        allRecords: Collection<NotificationRecord>,
        allowedPackages: Set<String>,
        blockedPackages: Set<String>,
        allowlistMode: Boolean = allowedPackages.isNotEmpty()
    ): Boolean {
        if (record.packageName == ownPackageName) return false
        if (record.packageName.isBlank() || !NotificationProtocolValidator.validateNotificationKey(record.key).isValid) return false
        if (record.isMediaSession) return false
        if (record.isOngoing && !record.isProgress) {
            if (record.category == "service" || record.isLocalOnly) return false
        }
        if (record.isGroupSummary) {
            val hasSiblingChild = allRecords.any { other ->
                other.key != record.key &&
                    !other.isGroupSummary &&
                    other.packageName == record.packageName &&
                    (!other.title.isNullOrBlank() || !other.text.isNullOrBlank()) &&
                    (record.groupKey == null || other.groupKey == null || other.groupKey == record.groupKey)
            }
            if (hasSiblingChild || (record.title.isNullOrBlank() && record.text.isNullOrBlank())) {
                return false
            }
        }
        if (blockedPackages.contains(record.packageName)) return false
        if (allowlistMode && !allowedPackages.contains(record.packageName)) return false
        return true
    }

    private fun normalizePost(record: NotificationRecord, hideContent: Boolean): NormalizedPost {
        val cleanKey = NotificationProtocolValidator.truncateSurrogateSafe(
            record.key,
            NotificationProtocolBounds.MAX_KEY_LENGTH,
            NotificationProtocolBounds.MAX_KEY_LENGTH * 4
        )
        val cleanPkg = NotificationProtocolValidator.truncateSurrogateSafe(
            NotificationProtocolValidator.sanitizeSingleLineLabel(record.packageName),
            NotificationProtocolBounds.MAX_PACKAGE_LENGTH,
            NotificationProtocolBounds.MAX_PACKAGE_LENGTH * 4
        ).ifBlank { "unknown.package" }
        val cleanAppName = NotificationProtocolValidator.truncateSurrogateSafe(
            NotificationProtocolValidator.sanitizeSingleLineLabel(record.appName).ifBlank { cleanPkg },
            NotificationProtocolBounds.MAX_APP_NAME_LENGTH,
            NotificationProtocolBounds.MAX_APP_NAME_LENGTH * 4
        )

        var cleanTitle: String? = null
        var cleanText: String? = null
        var cleanSubText: String? = null

        if (!hideContent) {
            cleanTitle = NotificationProtocolValidator.sanitizeBodyText(record.title)?.takeIf { it.isNotEmpty() }?.let {
                NotificationProtocolValidator.truncateSurrogateSafe(it, NotificationProtocolBounds.MAX_TITLE_LENGTH, NotificationProtocolBounds.MAX_TITLE_LENGTH * 4)
            }
            cleanText = NotificationProtocolValidator.sanitizeBodyText(record.text)?.takeIf { it.isNotEmpty() }?.let {
                NotificationProtocolValidator.truncateSurrogateSafe(it, NotificationProtocolBounds.MAX_TEXT_LENGTH, NotificationProtocolBounds.MAX_TEXT_LENGTH * 4)
            }
            cleanSubText = NotificationProtocolValidator.sanitizeBodyText(record.subText)?.takeIf { it.isNotEmpty() }?.let {
                NotificationProtocolValidator.truncateSurrogateSafe(it, NotificationProtocolBounds.MAX_SUB_TEXT_LENGTH, NotificationProtocolBounds.MAX_SUB_TEXT_LENGTH * 4)
            }

            // Enforce combined UTF-8 byte ceiling (12 KB) deterministically.
            val baseBytes = cleanKey.utf8Size() + cleanPkg.utf8Size() + cleanAppName.utf8Size()
            var remainingBudget = (NotificationProtocolBounds.MAX_COMBINED_FIELDS_UTF8_BYTES - baseBytes).coerceAtLeast(0)
            if (cleanTitle != null) {
                val titleMax = minOf(cleanTitle.utf8Size(), maxOf(64, remainingBudget / 4))
                cleanTitle = NotificationProtocolValidator.truncateSurrogateSafe(cleanTitle, NotificationProtocolBounds.MAX_TITLE_LENGTH, titleMax)
                remainingBudget = (remainingBudget - cleanTitle.utf8Size()).coerceAtLeast(0)
            }
            if (cleanSubText != null) {
                val subMax = minOf(cleanSubText.utf8Size(), maxOf(32, remainingBudget / 5))
                cleanSubText = NotificationProtocolValidator.truncateSurrogateSafe(cleanSubText, NotificationProtocolBounds.MAX_SUB_TEXT_LENGTH, subMax)
                remainingBudget = (remainingBudget - cleanSubText.utf8Size()).coerceAtLeast(0)
            }
            if (cleanText != null) {
                cleanText = NotificationProtocolValidator.truncateSurrogateSafe(cleanText, NotificationProtocolBounds.MAX_TEXT_LENGTH, remainingBudget)
            }
        }

        val postedInstant = Instant.ofEpochMilli(record.postTimeMs.coerceAtLeast(0L))
        val postedIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(postedInstant)
        val hash = NotificationProtocolValidator.computeCanonicalContentHash(
            notificationKey = cleanKey,
            packageName = cleanPkg,
            appName = cleanAppName,
            title = cleanTitle,
            text = cleanText,
            subText = cleanSubText,
            postedAtUtc = postedInstant,
            canDismiss = record.isClearable
        )

        return NormalizedPost(
            key = cleanKey,
            packageName = cleanPkg,
            appName = cleanAppName,
            title = cleanTitle,
            text = cleanText,
            subText = cleanSubText,
            postedAtIso = postedIso,
            canDismiss = record.isClearable,
            contentHash = hash,
            canReply = !hideContent && record.canReply,
            replyActionLabel = if (!hideContent && record.canReply) {
                record.replyActionLabel?.let {
                    NotificationProtocolValidator.sanitizeSingleLineLabel(it)
                        .takeIf { s -> s.isNotEmpty() }
                        ?.take(NotificationProtocolBounds.MAX_REPLY_ACTION_LABEL_LENGTH)
                }
            } else {
                null
            }
        )
    }

    private fun postSignature(post: NormalizedPost): String =
        "${post.contentHash}|${if (post.canReply) 1 else 0}|${post.replyActionLabel ?: ""}"

    private fun publishUiStateOutsideLock() {
        val peer = activeSession?.peer
        val hostId = peer?.id
        val status = if (hostId != null) {
            computeStatusSnapshotLocked(hostId)
        } else {
            val perm = gateway.isPermissionGranted()
            val bound = perm && gateway.isListenerBound()
            val paused = isPausedProvider()
            StatusSnapshot(
                status = NotificationProtocolValidator.resolveExpectedStatus(
                    mirroringEnabled = false,
                    permissionGranted = perm,
                    paused = paused,
                    listenerBound = bound
                ),
                listenerBound = bound,
                permissionGranted = perm,
                mirroringEnabled = false,
                paused = paused,
                hideContent = isHideContentProvider()
            )
        }
        val session = activeSession
        _uiState.value = NotificationMirrorUiState(
            status = status.status,
            permissionGranted = status.permissionGranted,
            listenerBound = status.listenerBound,
            mirroringEnabled = status.mirroringEnabled,
            paused = status.paused,
            hideContent = status.hideContent,
            peerSupportsNotifications = peer?.supported ?: true,
            managedCount = session?.managedRecords?.size ?: 0,
            excludedCount = session?.excludedByCapKeys?.size ?: 0,
            osActiveCount = lastOsActiveCount,
            filteredOutCount = lastFilteredOutCount,
            truncatedBeyondCap = (session?.excludedByCapKeys?.size ?: 0) > 0,
            rebindAttempts = rebindAttempts,
            lastError = lastError,
            pendingEnableRequestHostId = pendingEnableRequestHostId,
            receivedFromOsCount = receivedFromOsCount,
            filteredOutLiveCount = filteredOutLiveCount,
            sentLivePostCount = sentLivePostCount,
            sendFailedCount = sendFailedCount,
            lastFailureReason = lastFailureReason
        )
    }

    private fun emitLogOutsideLock(msg: String) {
        onDiagnosticLog(msg)
    }

    private fun String.utf8Size(): Int = toByteArray(StandardCharsets.UTF_8).size
    private fun com.nexus.android.protocol.SerializedEnvelopeResult.IsValidSafe(): Boolean = isValid && rawJson != null
}
