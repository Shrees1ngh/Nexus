package com.nexus.android.media

import com.nexus.android.notifications.NexusNotificationListenerService
import com.nexus.android.protocol.MediaArtworkPayload
import com.nexus.android.protocol.MediaCommandAckPayload
import com.nexus.android.protocol.MediaCommandAckStatuses
import com.nexus.android.protocol.MediaCommandPayload
import com.nexus.android.protocol.MediaCommands
import com.nexus.android.protocol.MediaControlsProtocolBounds
import com.nexus.android.protocol.MediaControlsProtocolValidator
import com.nexus.android.protocol.MediaPlaybackStates
import com.nexus.android.protocol.MediaRequestPayload
import com.nexus.android.protocol.MediaRequestReasons
import com.nexus.android.protocol.MediaSessionItem
import com.nexus.android.protocol.MediaSharingStatusReasons
import com.nexus.android.protocol.MediaSharingStatuses
import com.nexus.android.protocol.MediaStatusPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.NotificationProtocolValidator
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolEnvelopeSerializer
import com.nexus.android.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.time.Instant
import java.util.LinkedHashMap
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

data class MediaPeer(
    val id: String,
    val session: Long,
    val supported: Boolean
)

data class MediaControlsUiState(
    val activeHostId: String? = null,
    val sharingStatus: String = MediaSharingStatuses.DISABLED,
    val permissionGranted: Boolean = false,
    val listenerBound: Boolean = false,
    val sharingEnabledForActiveHost: Boolean = false,
    val sharingPaused: Boolean = false,
    val hideMetadata: Boolean = false,
    val peerSupportsMediaControls: Boolean = false,
    val activeSessionCount: Int = 0,
    val primaryAppName: String? = null,
    val primaryPlaybackState: String = MediaPlaybackStates.NONE,
    val rebindAttempts: Int = 0,
    val lastError: String? = null
)

/**
 * Serialized Android manager for `media.controls.v1`:
 * owns per-session monotonic sessionKey assignment, 150ms event coalescing,
 * strictly increasing `sequenceNumber` allocation under unidirectional `sendLock`,
 * `media.state`-before-`media.artwork` ordering, privacy hiding, and shutdown safety.
 */
class MediaControlsManager(
    private val gateway: MediaSessionOsGateway,
    private val activePeer: () -> MediaPeer?,
    private val sendSerializedEnvelope: (peer: MediaPeer, rawJson: String) -> Boolean,
    private val isSharingEnabledForHost: (hostId: String) -> Boolean,
    private val isSharingPausedProvider: () -> Boolean,
    private val isHideMetadataProvider: () -> Boolean,
    private val onDetachListenerObserver: () -> Unit = { NexusNotificationListenerService.attachMediaObserver(null) },
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val onDiagnosticLog: (String) -> Unit = {},
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "nexus-media-manager").apply { isDaemon = true }
    }
) : NexusNotificationListenerService.MediaListenerObserver {

    companion object {
        const val MAX_REBIND_ATTEMPTS = 5
        const val COALESCE_WINDOW_MS = 150L
        const val REFRESH_COOLDOWN_MS = 3_000L
        private val REBIND_BACKOFF_MS = longArrayOf(1_000L, 2_000L, 4_000L, 8_000L, 16_000L)
        private const val MAX_ARTWORK_CACHE = 8
    }

    private data class StatusSnapshot(
        val sharingStatus: String,
        val permissionGranted: Boolean,
        val listenerBound: Boolean,
        val sharingEnabled: Boolean,
        val sharingPaused: Boolean,
        val metadataRedacted: Boolean
    )

    private class SessionRuntime(val peer: MediaPeer) {
        var nextSequence: Long = 1L
        var nextSessionNum: Long = 1L
        var lastEmittedStatus: StatusSnapshot? = null
        var lastStatePayload: com.nexus.android.protocol.MediaStatePayload? = null
        val nativeToSessionKey = LinkedHashMap<Any, String>()
        val controllersByKey = LinkedHashMap<String, Any>()
        val lastSentArtworkHashByKey = HashMap<String, String>()
        val artworkCacheByHash = object : LinkedHashMap<String, Pair<String, EncodedArtworkData>>(16, 0.75f, true) {
            override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, Pair<String, EncodedArtworkData>>?): Boolean =
                size > MAX_ARTWORK_CACHE
        }
        var lastRefreshRequestMs: Long = Long.MIN_VALUE
    }

    private val _uiState = MutableStateFlow(MediaControlsUiState())
    val uiState: StateFlow<MediaControlsUiState> = _uiState.asStateFlow()

    // Unidirectional lock rule: sequence allocation + sendSerializedEnvelope only. Never query OS or update flows under lock.
    private val sendLock = Any()

    // Owned strictly by `scheduler` executor.
    private var currentSession: SessionRuntime? = null
    private var isObservingOs = false
    private var lastObservedBound = gateway.isListenerBound()
    private var pendingCoalesceFuture: ScheduledFuture<*>? = null
    private var pendingRebindFuture: ScheduledFuture<*>? = null
    private var rebindAttempts = 0
    private var lastError: String? = null

    @Volatile
    private var shutdownStarted = false

    fun onSessionChanged(newPeer: MediaPeer?) {
        if (shutdownStarted) return
        if (newPeer == null) {
            gateway.stopObserving()
        }
        enqueue {
            if (shutdownStarted) return@enqueue
            reconcileSessionLocked(newPeer)
        }
    }

    override fun onListenerStateChanged(isBound: Boolean) {
        if (shutdownStarted) return
        enqueue {
            if (shutdownStarted) return@enqueue
            val prevBound = lastObservedBound
            lastObservedBound = isBound
            if (isBound) {
                rebindAttempts = 0
                cancelRebindTimerLocked()
            } else {
                gateway.stopObserving()
                isObservingOs = false
            }
            val session = currentSession
            if (session != null && session.peer.supported) {
                val reason = when {
                    !isBound && prevBound -> MediaSharingStatusReasons.LISTENER_RECONNECTING
                    isBound && !prevBound -> MediaSharingStatusReasons.SESSION_CHANGED
                    else -> null
                }
                reconcileObservationAndPushLocked(session, reason, forceStatus = prevBound != isBound)
            } else {
                publishUiStateLocked(session)
            }
        }
    }

    fun refreshEnvironmentAndSettings(forceSessionResync: Boolean = false) {
        if (shutdownStarted) return
        enqueue {
            if (shutdownStarted) return@enqueue
            val session = currentSession ?: run {
                publishUiStateLocked(null)
                return@enqueue
            }
            reconcileObservationAndPushLocked(
                session = session,
                reason = null,
                forceStatus = false,
                forceSessionResync = forceSessionResync
            )
        }
    }

    fun handleIncomingControlMessage(
        peer: MediaPeer,
        type: String,
        envelopeId: String,
        payload: JsonElement?
    ) {
        if (shutdownStarted) return
        when (type) {
            MessageTypes.MEDIA_COMMAND -> {
                val cmd = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<MediaCommandPayload>(it) }.getOrNull()
                }
                val valid = MediaControlsProtocolValidator.validateCommand(cmd, envelopeId)
                enqueue {
                    if (shutdownStarted) return@enqueue
                    val session = currentSession ?: return@enqueue
                    if (session.peer != peer || !peer.supported) return@enqueue
                    if (!valid.isValid || cmd == null) {
                        val fallbackKey = cmd?.sessionKey?.takeIf { MediaControlsProtocolValidator.isValidSessionKey(it) } ?: "unknown"
                        val fallbackCmd = cmd?.command ?: MediaCommands.PLAY
                        if (cmd != null && MediaControlsProtocolValidator.isValidSessionKey(cmd.sessionKey)) {
                            emitCommandAckLocked(
                                session = session,
                                replyTo = envelopeId,
                                sessionKey = fallbackKey,
                                command = fallbackCmd,
                                status = MediaCommandAckStatuses.INVALID_PARAMETER,
                                detail = valid.errorMessage
                            )
                        }
                        onDiagnosticLog("[Media] Rejected invalid media.command (${valid.errorCode}).")
                        return@enqueue
                    }
                    handleValidatedCommandLocked(session, envelopeId, cmd)
                }
            }

            MessageTypes.MEDIA_REQUEST -> {
                val req = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<MediaRequestPayload>(it) }.getOrNull()
                }
                val valid = MediaControlsProtocolValidator.validateRequest(req, envelopeId)
                if (!valid.isValid || req == null) {
                    onDiagnosticLog("[Media] Rejected invalid media.request.")
                    return
                }
                enqueue {
                    if (shutdownStarted) return@enqueue
                    val session = currentSession ?: return@enqueue
                    if (session.peer != peer || !peer.supported) return@enqueue
                    handleValidatedRequestLocked(session, req)
                }
            }
        }
    }

    fun shutdown() {
        shutdownStarted = true
        runCatching { onDetachListenerObserver() }
        runCatching { gateway.stopObserving() }
        enqueueForce {
            cancelCoalesceLocked()
            cancelRebindTimerLocked()
            clearSessionDataLocked(currentSession)
            currentSession = null
            isObservingOs = false
            publishUiStateLocked(null)
        }
        scheduler.shutdown()
    }

    private fun enqueue(block: () -> Unit) {
        if (shutdownStarted || scheduler.isShutdown) return
        runCatching { scheduler.execute(block) }
    }

    private fun enqueueForce(block: () -> Unit) {
        if (scheduler.isShutdown) return
        runCatching { scheduler.execute(block) }
    }

    private fun reconcileSessionLocked(rawPeer: MediaPeer?) {
        val peer = rawPeer ?: activePeer()
        if (peer == null) {
            cancelCoalesceLocked()
            cancelRebindTimerLocked()
            gateway.stopObserving()
            isObservingOs = false
            clearSessionDataLocked(currentSession)
            currentSession = null
            publishUiStateLocked(null)
            return
        }

        val existing = currentSession
        if (existing != null && existing.peer == peer) {
            reconcileObservationAndPushLocked(existing, reason = null, forceStatus = false)
            return
        }

        cancelCoalesceLocked()
        cancelRebindTimerLocked()
        gateway.stopObserving()
        isObservingOs = false
        clearSessionDataLocked(existing)

        val fresh = SessionRuntime(peer)
        currentSession = fresh
        lastObservedBound = gateway.isListenerBound()
        reconcileObservationAndPushLocked(fresh, reason = MediaSharingStatusReasons.SESSION_START, forceStatus = peer.supported)
    }

    private fun reconcileObservationAndPushLocked(
        session: SessionRuntime,
        reason: String?,
        forceStatus: Boolean,
        forceSessionResync: Boolean = false
    ) {
        if (!session.peer.supported) {
            cancelCoalesceLocked()
            cancelRebindTimerLocked()
            gateway.stopObserving()
            isObservingOs = false
            clearSessionDataLocked(session)
            publishUiStateLocked(session)
            return
        }

        val snapshot = computeStatusSnapshotLocked(session.peer.id)
        val prevStatus = session.lastEmittedStatus
        val statusChanged = prevStatus != snapshot
        val metadataRedactionFlipped = prevStatus != null && prevStatus.metadataRedacted != snapshot.metadataRedacted

        val effectiveReason = reason ?: when {
            prevStatus == null -> MediaSharingStatusReasons.SESSION_START
            prevStatus.sharingEnabled && !snapshot.sharingEnabled -> MediaSharingStatusReasons.USER_DISABLED
            !prevStatus.sharingEnabled && snapshot.sharingEnabled -> MediaSharingStatusReasons.USER_ENABLED
            prevStatus.permissionGranted && !snapshot.permissionGranted -> MediaSharingStatusReasons.PERMISSION_REVOKED
            else -> MediaSharingStatusReasons.SESSION_CHANGED
        }

        if (statusChanged || forceStatus) {
            emitStatusLocked(session, snapshot, effectiveReason)
        }

        val canObserve = snapshot.sharingStatus == MediaSharingStatuses.ENABLED
        if (!canObserve) {
            cancelCoalesceLocked()
            if (isObservingOs) {
                gateway.stopObserving()
                isObservingOs = false
            }
            clearSessionDataLocked(session)

            if (snapshot.sharingEnabled && snapshot.permissionGranted && !snapshot.listenerBound && !snapshot.sharingPaused) {
                scheduleRebindIfNeededLocked(snapshot)
            } else {
                rebindAttempts = 0
                cancelRebindTimerLocked()
            }
            publishUiStateLocked(session)
            return
        }

        rebindAttempts = 0
        cancelRebindTimerLocked()

        val startedNow = if (!isObservingOs) {
            val ok = gateway.startObserving {
                scheduleCoalescedSync()
            }
            isObservingOs = ok
            if (!ok) {
                lastError = "Unable to observe media sessions."
            } else {
                lastError = null
            }
            ok
        } else {
            false
        }

        if (isObservingOs && (startedNow || statusChanged || metadataRedactionFlipped || forceSessionResync || session.lastStatePayload == null)) {
            if (snapshot.metadataRedacted) {
                session.lastSentArtworkHashByKey.clear()
                session.artworkCacheByHash.clear()
            }
            captureAndEmitMediaStateLocked(session, forceEmit = true)
        } else {
            publishUiStateLocked(session)
        }
    }

    private fun scheduleCoalescedSync() {
        if (shutdownStarted || scheduler.isShutdown) return
        enqueue {
            if (shutdownStarted) return@enqueue
            pendingCoalesceFuture?.cancel(false)
            pendingCoalesceFuture = runCatching {
                scheduler.schedule({
                    if (shutdownStarted) return@schedule
                    val session = currentSession ?: return@schedule
                    val snap = computeStatusSnapshotLocked(session.peer.id)
                    if (session.peer.supported && snap.sharingStatus == MediaSharingStatuses.ENABLED && isObservingOs) {
                        captureAndEmitMediaStateLocked(session, forceEmit = false)
                    }
                }, COALESCE_WINDOW_MS, TimeUnit.MILLISECONDS)
            }.getOrNull()
        }
    }

    private fun cancelCoalesceLocked() {
        pendingCoalesceFuture?.cancel(false)
        pendingCoalesceFuture = null
    }

    private fun scheduleRebindIfNeededLocked(status: StatusSnapshot) {
        if (shutdownStarted || scheduler.isShutdown) return
        if (!status.sharingEnabled || !status.permissionGranted || status.listenerBound) return
        if (pendingRebindFuture != null || rebindAttempts >= MAX_REBIND_ATTEMPTS) return

        val delay = REBIND_BACKOFF_MS[minOf(rebindAttempts, REBIND_BACKOFF_MS.lastIndex)]
        rebindAttempts++
        pendingRebindFuture = runCatching {
            scheduler.schedule({
                pendingRebindFuture = null
                if (shutdownStarted) return@schedule
                val session = currentSession ?: return@schedule
                val current = computeStatusSnapshotLocked(session.peer.id)
                if (current.sharingEnabled && current.permissionGranted && !current.listenerBound) {
                    gateway.requestRebind()
                    scheduleRebindIfNeededLocked(current)
                }
                publishUiStateLocked(session)
            }, delay, TimeUnit.MILLISECONDS)
        }.getOrNull()
    }

    private fun cancelRebindTimerLocked() {
        pendingRebindFuture?.cancel(false)
        pendingRebindFuture = null
    }

    private fun computeStatusSnapshotLocked(hostId: String): StatusSnapshot {
        val sharingEnabled = isSharingEnabledForHost(hostId)
        val permissionGranted = gateway.isPermissionGranted()
        val listenerBound = permissionGranted && gateway.isListenerBound()
        val sharingPaused = isSharingPausedProvider()
        val hideMetadata = isHideMetadataProvider()
        val status = MediaControlsProtocolValidator.resolveExpectedSharingStatus(
            sharingEnabled = sharingEnabled,
            permissionGranted = permissionGranted,
            sharingPaused = sharingPaused,
            listenerBound = listenerBound
        )
        return StatusSnapshot(
            sharingStatus = status,
            permissionGranted = permissionGranted,
            listenerBound = listenerBound,
            sharingEnabled = sharingEnabled,
            sharingPaused = sharingPaused,
            metadataRedacted = hideMetadata
        )
    }

    private fun captureAndEmitMediaStateLocked(session: SessionRuntime, forceEmit: Boolean) {
        val status = computeStatusSnapshotLocked(session.peer.id)
        if (status.sharingStatus != MediaSharingStatuses.ENABLED) return

        val includeMetadataAndArtwork = !status.metadataRedacted
        val osSessions = runCatching { gateway.readActiveSessions(includeMetadataAndArtwork) }.getOrNull()
        if (osSessions == null) {
            reconcileObservationAndPushLocked(session, MediaSharingStatusReasons.PERMISSION_REVOKED, forceStatus = true)
            return
        }

        // Prune removed sessions without ever reusing destroyed sessionKeys.
        val liveNativeIds = osSessions.mapTo(HashSet(osSessions.size)) { it.nativeId }
        val removedNativeIds = session.nativeToSessionKey.keys.filter { it !in liveNativeIds }
        for (oldNative in removedNativeIds) {
            val oldKey = session.nativeToSessionKey.remove(oldNative)
            if (oldKey != null) {
                session.controllersByKey.remove(oldKey)
                session.lastSentArtworkHashByKey.remove(oldKey)
            }
        }

        val cappedOsSessions = osSessions.take(MediaControlsProtocolBounds.MAX_SESSIONS_PER_STATE)
        val truncatedByCount = osSessions.size > MediaControlsProtocolBounds.MAX_SESSIONS_PER_STATE

        val wireItems = ArrayList<MediaSessionItem>(cappedOsSessions.size)
        val pendingArtworkToSend = mutableListOf<Pair<String, EncodedArtworkData>>()

        for (raw in cappedOsSessions) {
            val sessionKey = session.nativeToSessionKey[raw.nativeId] ?: run {
                val allocated = "ms-${session.nextSessionNum++}"
                session.nativeToSessionKey[raw.nativeId] = allocated
                session.controllersByKey[allocated] = raw.nativeId
                allocated
            }

            val artwork = if (includeMetadataAndArtwork) raw.artwork else null
            if (artwork != null) {
                session.artworkCacheByHash[artwork.artworkHash] = sessionKey to artwork
            }
            val artworkHash = artwork?.artworkHash

            wireItems.add(
                MediaSessionItem(
                    sessionKey = sessionKey,
                    packageName = raw.packageName,
                    appName = raw.appName,
                    playbackState = raw.playbackState,
                    title = if (includeMetadataAndArtwork) raw.title else null,
                    artist = if (includeMetadataAndArtwork) raw.artist else null,
                    album = if (includeMetadataAndArtwork) raw.album else null,
                    positionMs = raw.positionMs,
                    durationMs = raw.durationMs,
                    playbackSpeed = raw.playbackSpeed,
                    positionUpdatedAtUtc = raw.positionUpdatedAtUtc,
                    artworkHash = artworkHash,
                    supportedCommands = raw.supportedCommands
                )
            )

            if (artwork != null && session.lastSentArtworkHashByKey[sessionKey] != artworkHash) {
                pendingArtworkToSend.add(sessionKey to artwork)
            } else if (artworkHash == null) {
                session.lastSentArtworkHashByKey.remove(sessionKey)
            }
        }

        val suggestedActiveKey = wireItems.firstOrNull {
            it.playbackState == MediaPlaybackStates.PLAYING ||
                it.playbackState == MediaPlaybackStates.BUFFERING ||
                it.playbackState == MediaPlaybackStates.CONNECTING
        }?.sessionKey ?: wireItems.firstOrNull()?.sessionKey

        val previous = session.lastStatePayload
        val isDuplicateState = !forceEmit &&
            previous != null &&
            previous.activeSessionKey == suggestedActiveKey &&
            previous.truncated == truncatedByCount &&
            previous.sessions == wireItems

        if (!isDuplicateState) {
            val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
            var stateSentOk = false
            var committedPayload: com.nexus.android.protocol.MediaStatePayload? = null
            synchronized(sendLock) {
                if (currentSession !== session || activePeer() != session.peer) {
                    return@synchronized
                }
                val seq = session.nextSequence
                val packed = MediaControlsProtocolValidator.packAndSerializeState(
                    sequenceNumber = seq,
                    capturedAtUtc = nowIso,
                    activeSessionKey = suggestedActiveKey,
                    initiallyTruncated = truncatedByCount,
                    sessions = wireItems
                )
                val rawJson = packed.serialized.rawJson
                if (!packed.serialized.isValid || rawJson == null) {
                    lastError = packed.serialized.errorMessage ?: "Media state exceeded envelope size."
                    return@synchronized
                }
                if (sendSerializedEnvelope(session.peer, rawJson)) {
                    session.nextSequence = seq + 1L
                    committedPayload = packed.payload
                    stateSentOk = true
                }
            }
            if (!stateSentOk) {
                onDiagnosticLog("[Media] Failed to enqueue media.state.")
                publishUiStateLocked(session)
                return
            }
            session.lastStatePayload = committedPayload
            lastError = null
        }

        // Strict ordering guarantee: media.artwork always transmits AFTER media.state.
        for ((sessionKey, artwork) in pendingArtworkToSend) {
            if (emitArtworkLocked(session, sessionKey, artwork)) {
                session.lastSentArtworkHashByKey[sessionKey] = artwork.artworkHash
            }
        }

        publishUiStateLocked(session)
    }

    private fun handleValidatedCommandLocked(
        session: SessionRuntime,
        envelopeId: String,
        cmd: MediaCommandPayload
    ) {
        val status = computeStatusSnapshotLocked(session.peer.id)
        val blockReasonStatus = when {
            !status.sharingEnabled -> MediaCommandAckStatuses.DISABLED
            !status.permissionGranted -> MediaCommandAckStatuses.PERMISSION_DENIED
            !status.listenerBound -> MediaCommandAckStatuses.LISTENER_DISCONNECTED
            status.sharingPaused -> MediaCommandAckStatuses.SHARING_PAUSED
            else -> null
        }
        if (blockReasonStatus != null) {
            emitCommandAckLocked(
                session = session,
                replyTo = envelopeId,
                sessionKey = cmd.sessionKey,
                command = cmd.command,
                status = blockReasonStatus,
                detail = "Media controls unavailable (${status.sharingStatus})."
            )
            return
        }

        val nativeId = session.controllersByKey[cmd.sessionKey]
        if (nativeId == null) {
            emitCommandAckLocked(
                session = session,
                replyTo = envelopeId,
                sessionKey = cmd.sessionKey,
                command = cmd.command,
                status = MediaCommandAckStatuses.SESSION_NOT_FOUND,
                detail = "Media session not found."
            )
            return
        }

        val result = gateway.dispatchCommand(nativeId, cmd.command, cmd.positionMs, cmd.deltaMs)
        emitCommandAckLocked(
            session = session,
            replyTo = envelopeId,
            sessionKey = cmd.sessionKey,
            command = cmd.command,
            status = result.status,
            detail = result.detail
        )
        onDiagnosticLog("[Media] cmd=${cmd.command} status=${result.status}")

        if (result.status == MediaCommandAckStatuses.SESSION_NOT_FOUND ||
            result.status == MediaCommandAckStatuses.PERMISSION_DENIED
        ) {
            reconcileObservationAndPushLocked(session, reason = null, forceStatus = false)
        } else if (result.status == MediaCommandAckStatuses.EXECUTED) {
            scheduleCoalescedSync()
        }
    }

    private fun handleValidatedRequestLocked(session: SessionRuntime, req: MediaRequestPayload) {
        val now = nowMs()
        if (req.reason == MediaRequestReasons.ARTWORK_MISSING) {
            val status = computeStatusSnapshotLocked(session.peer.id)
            if (status.sharingStatus != MediaSharingStatuses.ENABLED || status.metadataRedacted) {
                return
            }
            val key = req.sessionKey ?: return
            val hash = req.artworkHash ?: return
            val cached = session.artworkCacheByHash[hash]
            if (cached != null && cached.first == key && session.controllersByKey.containsKey(key)) {
                emitArtworkLocked(session, key, cached.second)
            }
            return
        }

        if (req.reason != MediaRequestReasons.USER_ENABLED &&
            session.lastRefreshRequestMs != Long.MIN_VALUE &&
            now - session.lastRefreshRequestMs < REFRESH_COOLDOWN_MS
        ) {
            return
        }
        session.lastRefreshRequestMs = now

        val snap = computeStatusSnapshotLocked(session.peer.id)
        emitStatusLocked(session, snap, MediaSharingStatusReasons.SESSION_CHANGED)
        if (snap.sharingStatus == MediaSharingStatuses.ENABLED && isObservingOs) {
            captureAndEmitMediaStateLocked(session, forceEmit = true)
        }
    }

    private fun emitStatusLocked(session: SessionRuntime, status: StatusSnapshot, reason: String) {
        val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
        var sent = false
        synchronized(sendLock) {
            if (currentSession !== session || activePeer() != session.peer) return@synchronized
            val seq = session.nextSequence
            val payload = MediaStatusPayload(
                sequenceNumber = seq,
                capturedAtUtc = nowIso,
                sharingStatus = status.sharingStatus,
                permissionGranted = status.permissionGranted,
                listenerBound = status.listenerBound,
                sharingEnabled = status.sharingEnabled,
                sharingPaused = status.sharingPaused,
                metadataRedacted = status.metadataRedacted,
                reason = reason
            )
            val env = ProtocolEnvelope(
                v = 1,
                type = MessageTypes.MEDIA_STATUS,
                id = UUID.randomUUID().toString(),
                timestampUtc = nowIso,
                payload = ProtocolJson.json.encodeToJsonElement(payload)
            )
            val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(env, MediaControlsProtocolBounds.MAX_ENVELOPE_BYTES)
            val rawJson = serialized.rawJson
            if (serialized.isValid && rawJson != null && sendSerializedEnvelope(session.peer, rawJson)) {
                session.nextSequence = seq + 1L
                sent = true
            }
        }
        if (sent) {
            session.lastEmittedStatus = status
        }
    }

    private fun emitArtworkLocked(
        session: SessionRuntime,
        sessionKey: String,
        artwork: EncodedArtworkData
    ): Boolean {
        val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
        synchronized(sendLock) {
            if (currentSession !== session || activePeer() != session.peer) return false
            val seq = session.nextSequence
            val payload = MediaArtworkPayload(
                sequenceNumber = seq,
                capturedAtUtc = nowIso,
                sessionKey = sessionKey,
                artworkHash = artwork.artworkHash,
                mimeType = artwork.mimeType,
                width = artwork.width,
                height = artwork.height,
                dataBase64 = artwork.dataBase64
            )
            val env = ProtocolEnvelope(
                v = 1,
                type = MessageTypes.MEDIA_ARTWORK,
                id = UUID.randomUUID().toString(),
                timestampUtc = nowIso,
                payload = ProtocolJson.json.encodeToJsonElement(payload)
            )
            val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(env, MediaControlsProtocolBounds.MAX_ENVELOPE_BYTES)
            val rawJson = serialized.rawJson
            if (!serialized.isValid || rawJson == null) return false
            if (sendSerializedEnvelope(session.peer, rawJson)) {
                session.nextSequence = seq + 1L
                return true
            }
            return false
        }
    }

    private fun emitCommandAckLocked(
        session: SessionRuntime,
        replyTo: String,
        sessionKey: String,
        command: String,
        status: String,
        detail: String?
    ) {
        val nowIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(nowMs()))
        val safeDetail = detail?.let {
            NotificationProtocolValidator.sanitizeSingleLineLabel(it)
                .take(MediaControlsProtocolBounds.MAX_DETAIL_LENGTH)
                .ifEmpty { null }
        }
        synchronized(sendLock) {
            if (currentSession !== session || activePeer() != session.peer) return@synchronized
            val seq = session.nextSequence
            val payload = MediaCommandAckPayload(
                sequenceNumber = seq,
                capturedAtUtc = nowIso,
                sessionKey = sessionKey,
                command = command,
                status = status,
                detail = safeDetail
            )
            val env = ProtocolEnvelope(
                v = 1,
                type = MessageTypes.MEDIA_COMMAND_ACK,
                id = UUID.randomUUID().toString(),
                timestampUtc = nowIso,
                payload = ProtocolJson.json.encodeToJsonElement(payload),
                replyTo = replyTo
            )
            val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(env, MediaControlsProtocolBounds.MAX_ENVELOPE_BYTES)
            val rawJson = serialized.rawJson
            if (serialized.isValid && rawJson != null && sendSerializedEnvelope(session.peer, rawJson)) {
                session.nextSequence = seq + 1L
            }
        }
    }

    private fun clearSessionDataLocked(session: SessionRuntime?) {
        session ?: return
        session.lastStatePayload = null
        session.nativeToSessionKey.clear()
        session.controllersByKey.clear()
        session.lastSentArtworkHashByKey.clear()
        session.artworkCacheByHash.clear()
    }

    private fun publishUiStateLocked(session: SessionRuntime?) {
        val hostId = session?.peer?.id
        val status = if (hostId != null) {
            computeStatusSnapshotLocked(hostId)
        } else {
            val perm = gateway.isPermissionGranted()
            val bound = perm && gateway.isListenerBound()
            val paused = isSharingPausedProvider()
            val hideMeta = isHideMetadataProvider()
            StatusSnapshot(
                sharingStatus = MediaControlsProtocolValidator.resolveExpectedSharingStatus(
                    sharingEnabled = false,
                    permissionGranted = perm,
                    sharingPaused = paused,
                    listenerBound = bound
                ),
                permissionGranted = perm,
                listenerBound = bound,
                sharingEnabled = false,
                sharingPaused = paused,
                metadataRedacted = hideMeta
            )
        }
        val stateSessions = session?.lastStatePayload?.sessions.orEmpty()
        val primary = session?.lastStatePayload?.activeSessionKey?.let { key ->
            stateSessions.firstOrNull { it.sessionKey == key }
        } ?: stateSessions.firstOrNull()

        _uiState.value = MediaControlsUiState(
            activeHostId = hostId,
            sharingStatus = status.sharingStatus,
            permissionGranted = status.permissionGranted,
            listenerBound = status.listenerBound,
            sharingEnabledForActiveHost = status.sharingEnabled,
            sharingPaused = status.sharingPaused,
            hideMetadata = status.metadataRedacted,
            peerSupportsMediaControls = session?.peer?.supported == true,
            activeSessionCount = stateSessions.size,
            primaryAppName = primary?.appName,
            primaryPlaybackState = primary?.playbackState ?: MediaPlaybackStates.NONE,
            rebindAttempts = rebindAttempts,
            lastError = lastError
        )
    }
}
