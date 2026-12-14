package com.nexus.android.media

import android.content.ComponentName
import android.content.ContentResolver
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.MediaMetadata
import android.media.session.MediaController
import android.media.session.MediaSession
import android.media.session.MediaSessionManager
import android.media.session.PlaybackState
import android.net.Uri
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import com.nexus.android.notifications.NexusNotificationListenerService
import com.nexus.android.protocol.MediaArtworkMimeTypes
import com.nexus.android.protocol.MediaCommandAckStatuses
import com.nexus.android.protocol.MediaCommands
import com.nexus.android.protocol.MediaControlsProtocolBounds
import com.nexus.android.protocol.MediaControlsProtocolValidator
import com.nexus.android.protocol.MediaPlaybackStates
import com.nexus.android.protocol.NotificationProtocolValidator
import java.io.ByteArrayOutputStream
import java.time.Instant
import java.util.Base64
import java.util.LinkedHashMap
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.roundToInt

data class EncodedArtworkData(
    val artworkHash: String,
    val mimeType: String,
    val width: Int,
    val height: Int,
    val encodedBytes: ByteArray,
    val dataBase64: String
) {
    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is EncodedArtworkData) return false
        return artworkHash == other.artworkHash &&
            mimeType == other.mimeType &&
            width == other.width &&
            height == other.height &&
            encodedBytes.contentEquals(other.encodedBytes)
    }

    override fun hashCode(): Int {
        var result = artworkHash.hashCode()
        result = 31 * result + mimeType.hashCode()
        result = 31 * result + width
        result = 31 * result + height
        result = 31 * result + encodedBytes.contentHashCode()
        return result
    }
}

data class OsMediaSessionSnapshot(
    val nativeId: Any,
    val packageName: String,
    val appName: String,
    val playbackState: String,
    val title: String?,
    val artist: String?,
    val album: String?,
    val positionMs: Long?,
    val durationMs: Long?,
    val playbackSpeed: Double?,
    val positionUpdatedAtUtc: String?,
    val supportedCommands: List<String>,
    val artwork: EncodedArtworkData? = null
)

data class MediaCommandExecutionResult(
    val status: String,
    val detail: String? = null
)

interface MediaSessionOsGateway {
    fun isPermissionGranted(): Boolean
    fun isListenerBound(): Boolean
    fun requestRebind()
    fun startObserving(onSessionsUpdated: () -> Unit): Boolean
    fun stopObserving()
    fun readActiveSessions(includeMetadataAndArtwork: Boolean): List<OsMediaSessionSnapshot>
    fun dispatchCommand(
        nativeId: Any,
        command: String,
        positionMs: Long?,
        deltaMs: Long?
    ): MediaCommandExecutionResult
}

/**
 * Android SDK adapter wrapping `MediaSessionManager` and per-controller `MediaController.Callback`.
 * Runs callbacks on a dedicated `HandlerThread`, guards every `MediaSessionManager` call with
 * Notification Listener checks + `SecurityException` handling, and decodes only bounded local
 * artwork without ever issuing external HTTP requests.
 */
class AndroidMediaSessionGateway(
    private val context: Context,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val elapsedMs: () -> Long = { SystemClock.elapsedRealtime() }
) : MediaSessionOsGateway {

    companion object {
        private const val MAX_URI_STREAM_BYTES = 10L * 1024L * 1024L
        private const val MAX_RAW_PIXEL_COUNT = 16_777_216L
        private const val MAX_SOURCE_BITMAP_DIMENSION = 4096
        private const val MAX_ENCODED_ARTWORK_CACHE = 8

        internal fun mapPlaybackState(state: Int): String = when (state) {
            PlaybackState.STATE_PLAYING -> MediaPlaybackStates.PLAYING
            PlaybackState.STATE_PAUSED -> MediaPlaybackStates.PAUSED
            PlaybackState.STATE_STOPPED -> MediaPlaybackStates.STOPPED
            PlaybackState.STATE_BUFFERING -> MediaPlaybackStates.BUFFERING
            PlaybackState.STATE_CONNECTING -> MediaPlaybackStates.CONNECTING
            PlaybackState.STATE_ERROR -> MediaPlaybackStates.ERROR
            PlaybackState.STATE_NONE -> MediaPlaybackStates.NONE
            else -> MediaPlaybackStates.UNKNOWN
        }

        internal fun computeSupportedCommands(
            playbackStateInt: Int,
            actions: Long,
            durationMs: Long?,
            positionMs: Long?
        ): List<String> {
            val result = mutableListOf<String>()
            val hasPlayPause = (actions and PlaybackState.ACTION_PLAY_PAUSE) != 0L
            val isPlayingLike = playbackStateInt == PlaybackState.STATE_PLAYING ||
                playbackStateInt == PlaybackState.STATE_BUFFERING ||
                playbackStateInt == PlaybackState.STATE_CONNECTING
            val isPausedLike = playbackStateInt == PlaybackState.STATE_PAUSED ||
                playbackStateInt == PlaybackState.STATE_STOPPED

            val canPlay = (actions and PlaybackState.ACTION_PLAY) != 0L || (isPausedLike && hasPlayPause)
            val canPause = (actions and PlaybackState.ACTION_PAUSE) != 0L || (isPlayingLike && hasPlayPause)
            val canToggle = (isPlayingLike && canPause) || (isPausedLike && canPlay)

            if (canPlay) result.add(MediaCommands.PLAY)
            if (canPause) result.add(MediaCommands.PAUSE)
            if (canToggle) result.add(MediaCommands.TOGGLE_PLAY_PAUSE)
            if ((actions and PlaybackState.ACTION_SKIP_TO_NEXT) != 0L) result.add(MediaCommands.NEXT)
            if ((actions and PlaybackState.ACTION_SKIP_TO_PREVIOUS) != 0L) result.add(MediaCommands.PREVIOUS)
            if ((actions and PlaybackState.ACTION_STOP) != 0L) result.add(MediaCommands.STOP)

            if ((actions and PlaybackState.ACTION_SEEK_TO) != 0L &&
                durationMs != null && durationMs > 0L &&
                positionMs != null && positionMs >= 0L
            ) {
                result.add(MediaCommands.SEEK_TO)
                result.add(MediaCommands.SEEK_FORWARD)
                result.add(MediaCommands.SEEK_BACKWARD)
            }
            return result
        }

        internal fun computeSampleSize(srcWidth: Int, srcHeight: Int, maxEdge: Int): Int {
            if (srcWidth <= 0 || srcHeight <= 0 || maxEdge <= 0) return 1
            var sampleSize = 1
            while ((srcWidth / sampleSize) > maxEdge * 2 || (srcHeight / sampleSize) > maxEdge * 2) {
                sampleSize *= 2
            }
            return sampleSize
        }

        internal fun computeEstimatedPositionMs(
            rawPositionMs: Long,
            playbackSpeed: Float,
            isPlaying: Boolean,
            lastUpdateElapsedMs: Long,
            nowElapsedMs: Long,
            durationMs: Long?
        ): Long? {
            if (rawPositionMs < 0L) return null
            val delta = if (isPlaying && lastUpdateElapsedMs > 0L) {
                val elapsed = (nowElapsedMs - lastUpdateElapsedMs).coerceIn(0L, 600_000L)
                val speed = if (playbackSpeed.isFinite() && playbackSpeed > 0f && playbackSpeed <= 8f) playbackSpeed else 1f
                (elapsed * speed).toLong()
            } else {
                0L
            }
            val pos = (rawPositionMs + delta).coerceAtLeast(0L)
            return if (durationMs != null && durationMs > 0L) {
                pos.coerceAtMost(durationMs)
            } else {
                pos.coerceAtMost(MediaControlsProtocolBounds.MAX_POSITION_MS)
            }
        }
    }

    private data class TrackedController(
        val controller: MediaController,
        val callback: MediaController.Callback
    )

    private val appContext = context.applicationContext
    private val componentName = ComponentName(appContext, NexusNotificationListenerService::class.java)
    private val labelCache = ConcurrentHashMap<String, String>()
    private val osLock = Any()

    private val handlerThread = HandlerThread("nexus-media-os").apply {
        isDaemon = true
        start()
    }
    private val osHandler = Handler(handlerThread.looper)

    private var activeToken: AtomicBoolean? = null
    private var activeSessionsListener: MediaSessionManager.OnActiveSessionsChangedListener? = null
    private var onUpdatedCallback: (() -> Unit)? = null
    private val trackedControllers = LinkedHashMap<MediaSession.Token, TrackedController>()

    private val artworkCache = object : LinkedHashMap<String, EncodedArtworkData?>(16, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, EncodedArtworkData?>?): Boolean =
            size > MAX_ENCODED_ARTWORK_CACHE
    }

    override fun isPermissionGranted(): Boolean =
        NexusNotificationListenerService.isPermissionGranted(appContext)

    override fun isListenerBound(): Boolean =
        NexusNotificationListenerService.isListenerCurrentlyBound()

    override fun requestRebind() {
        NexusNotificationListenerService.requestRebind(appContext)
    }

    override fun startObserving(onSessionsUpdated: () -> Unit): Boolean {
        if (!isPermissionGranted() || !isListenerBound()) {
            stopObserving()
            return false
        }

        val sessionManager = runCatching {
            appContext.getSystemService(Context.MEDIA_SESSION_SERVICE) as? MediaSessionManager
        }.getOrNull() ?: return false

        synchronized(osLock) {
            if (activeToken?.get() == true) {
                onUpdatedCallback = onSessionsUpdated
                return true
            }

            val token = AtomicBoolean(true)
            onUpdatedCallback = onSessionsUpdated
            val listener = MediaSessionManager.OnActiveSessionsChangedListener { controllers ->
                if (!token.get()) return@OnActiveSessionsChangedListener
                reconcileControllerCallbacksLocked(controllers.orEmpty(), token)
                onUpdatedCallback?.invoke()
            }

            val registered = runCatching {
                sessionManager.addOnActiveSessionsChangedListener(listener, componentName, osHandler)
                true
            }.getOrDefault(false)
            if (!registered) {
                token.set(false)
                return false
            }

            activeToken = token
            activeSessionsListener = listener

            val initial = runCatching { sessionManager.getActiveSessions(componentName) }.getOrNull().orEmpty()
            reconcileControllerCallbacksLocked(initial, token)
            return true
        }
    }

    override fun stopObserving() {
        val listenerToRemove: MediaSessionManager.OnActiveSessionsChangedListener?
        val toUnregister: List<TrackedController>
        synchronized(osLock) {
            activeToken?.set(false)
            activeToken = null
            onUpdatedCallback = null
            listenerToRemove = activeSessionsListener
            activeSessionsListener = null
            toUnregister = trackedControllers.values.toList()
            trackedControllers.clear()
            artworkCache.clear()
        }

        osHandler.removeCallbacksAndMessages(null)
        if (listenerToRemove != null) {
            runCatching {
                val mgr = appContext.getSystemService(Context.MEDIA_SESSION_SERVICE) as? MediaSessionManager
                mgr?.removeOnActiveSessionsChangedListener(listenerToRemove)
            }
        }
        toUnregister.forEach { entry ->
            runCatching { entry.controller.unregisterCallback(entry.callback) }
        }
    }

    override fun readActiveSessions(includeMetadataAndArtwork: Boolean): List<OsMediaSessionSnapshot> {
        if (!isPermissionGranted() || !isListenerBound()) return emptyList()
        val mgr = runCatching {
            appContext.getSystemService(Context.MEDIA_SESSION_SERVICE) as? MediaSessionManager
        }.getOrNull() ?: return emptyList()

        val controllers = runCatching { mgr.getActiveSessions(componentName) }.getOrNull() ?: return emptyList()
        synchronized(osLock) {
            activeToken?.takeIf { it.get() }?.let { token ->
                reconcileControllerCallbacksLocked(controllers, token)
            }
        }

        val wallNow = nowMs()
        val elNow = elapsedMs()
        val wallIso = NotificationProtocolValidator.formatCanonicalUtcTimestamp(Instant.ofEpochMilli(wallNow))

        return controllers.map { controller ->
            extractSnapshot(controller, includeMetadataAndArtwork, elNow, wallIso)
        }
    }

    override fun dispatchCommand(
        nativeId: Any,
        command: String,
        positionMs: Long?,
        deltaMs: Long?
    ): MediaCommandExecutionResult {
        if (!isPermissionGranted()) {
            return MediaCommandExecutionResult(MediaCommandAckStatuses.PERMISSION_DENIED, "Notification access not granted.")
        }
        if (!isListenerBound()) {
            return MediaCommandExecutionResult(MediaCommandAckStatuses.LISTENER_DISCONNECTED, "Notification listener is disconnected.")
        }

        val sessionToken = nativeId as? MediaSession.Token
            ?: return MediaCommandExecutionResult(MediaCommandAckStatuses.SESSION_NOT_FOUND, "Invalid session token.")

        val controller = findLiveController(sessionToken)
            ?: return MediaCommandExecutionResult(MediaCommandAckStatuses.SESSION_NOT_FOUND, "Media session ended.")

        val pb = controller.playbackState
            ?: return MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Playback state unavailable.")
        val metadata = controller.metadata
        val rawDuration = metadata?.getLong(MediaMetadata.METADATA_KEY_DURATION)?.takeIf { it > 0L }
            ?.coerceAtMost(MediaControlsProtocolBounds.MAX_DURATION_MS)

        val state = pb.state
        val actions = pb.actions
        val controls = controller.transportControls

        val isPlayingLike = state == PlaybackState.STATE_PLAYING ||
            state == PlaybackState.STATE_BUFFERING ||
            state == PlaybackState.STATE_CONNECTING
        val isPausedLike = state == PlaybackState.STATE_PAUSED ||
            state == PlaybackState.STATE_STOPPED
        val hasPlayPause = (actions and PlaybackState.ACTION_PLAY_PAUSE) != 0L

        return when (command) {
            MediaCommands.PLAY -> {
                val allowed = (actions and PlaybackState.ACTION_PLAY) != 0L || (isPausedLike && hasPlayPause)
                if (!allowed) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Play is not supported by this player.")
                } else {
                    runCatching { controls.play(); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                        .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to start playback.") }
                }
            }
            MediaCommands.PAUSE -> {
                val allowed = (actions and PlaybackState.ACTION_PAUSE) != 0L || (isPlayingLike && hasPlayPause)
                if (!allowed) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Pause is not supported by this player.")
                } else {
                    runCatching { controls.pause(); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                        .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to pause playback.") }
                }
            }
            MediaCommands.TOGGLE_PLAY_PAUSE -> {
                when {
                    isPlayingLike -> {
                        if ((actions and (PlaybackState.ACTION_PAUSE or PlaybackState.ACTION_PLAY_PAUSE)) == 0L) {
                            MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Pause is not supported right now.")
                        } else {
                            runCatching { controls.pause(); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                                .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to pause playback.") }
                        }
                    }
                    isPausedLike -> {
                        if ((actions and (PlaybackState.ACTION_PLAY or PlaybackState.ACTION_PLAY_PAUSE)) == 0L) {
                            MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Play is not supported right now.")
                        } else {
                            runCatching { controls.play(); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                                .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to resume playback.") }
                        }
                    }
                    else -> MediaCommandExecutionResult(
                        MediaCommandAckStatuses.UNSUPPORTED,
                        "Current playback state does not support play/pause toggle."
                    )
                }
            }
            MediaCommands.NEXT -> {
                if ((actions and PlaybackState.ACTION_SKIP_TO_NEXT) == 0L) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Next track is not supported.")
                } else {
                    runCatching { controls.skipToNext(); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                        .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to skip next.") }
                }
            }
            MediaCommands.PREVIOUS -> {
                if ((actions and PlaybackState.ACTION_SKIP_TO_PREVIOUS) == 0L) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Previous track is not supported.")
                } else {
                    runCatching { controls.skipToPrevious(); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                        .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to skip previous.") }
                }
            }
            MediaCommands.STOP -> {
                if ((actions and PlaybackState.ACTION_STOP) == 0L) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Stop is not supported.")
                } else {
                    runCatching { controls.stop(); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                        .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to stop playback.") }
                }
            }
            MediaCommands.SEEK_TO -> {
                if ((actions and PlaybackState.ACTION_SEEK_TO) == 0L || rawDuration == null || rawDuration <= 0L) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Seek is not supported for this session.")
                } else if (positionMs == null || positionMs < 0L || positionMs > rawDuration) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.INVALID_PARAMETER, "Seek position exceeds track duration.")
                } else {
                    runCatching { controls.seekTo(positionMs); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                        .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to seek.") }
                }
            }
            MediaCommands.SEEK_FORWARD,
            MediaCommands.SEEK_BACKWARD -> {
                if ((actions and PlaybackState.ACTION_SEEK_TO) == 0L || rawDuration == null || rawDuration <= 0L) {
                    MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Seek is not supported for this session.")
                } else {
                    val estCurrent = computeEstimatedPositionMs(
                        rawPositionMs = pb.position,
                        playbackSpeed = pb.playbackSpeed,
                        isPlaying = state == PlaybackState.STATE_PLAYING,
                        lastUpdateElapsedMs = pb.lastPositionUpdateTime,
                        nowElapsedMs = elapsedMs(),
                        durationMs = rawDuration
                    ) ?: return MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Current playback position unavailable.")

                    val effectiveDelta = (deltaMs ?: MediaControlsProtocolBounds.DEFAULT_SEEK_DELTA_MS)
                        .coerceIn(MediaControlsProtocolBounds.MIN_SEEK_DELTA_MS, MediaControlsProtocolBounds.MAX_SEEK_DELTA_MS)
                    val signed = if (command == MediaCommands.SEEK_FORWARD) effectiveDelta else -effectiveDelta
                    val targetPos = (estCurrent + signed).coerceIn(0L, rawDuration)
                    runCatching { controls.seekTo(targetPos); MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED) }
                        .getOrElse { MediaCommandExecutionResult(MediaCommandAckStatuses.FAILED, "Failed to seek.") }
                }
            }
            else -> MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Unknown media command.")
        }
    }

    private fun findLiveController(token: MediaSession.Token): MediaController? {
        val mgr = runCatching {
            appContext.getSystemService(Context.MEDIA_SESSION_SERVICE) as? MediaSessionManager
        }.getOrNull() ?: return null
        val live = runCatching { mgr.getActiveSessions(componentName) }.getOrNull().orEmpty()
        return live.firstOrNull { it.sessionToken == token }
    }

    private fun reconcileControllerCallbacksLocked(
        controllers: List<MediaController>,
        token: AtomicBoolean
    ) {
        val currentTokens = controllers.map { it.sessionToken }.toSet()
        val vanished = trackedControllers.keys.filter { it !in currentTokens }
        for (oldToken in vanished) {
            trackedControllers.remove(oldToken)?.let { entry ->
                runCatching { entry.controller.unregisterCallback(entry.callback) }
            }
        }

        for (controller in controllers) {
            val sessionToken = controller.sessionToken
            if (trackedControllers.containsKey(sessionToken)) continue
            val cb = object : MediaController.Callback() {
                override fun onPlaybackStateChanged(state: PlaybackState?) {
                    if (!token.get()) return
                    onUpdatedCallback?.invoke()
                }

                override fun onMetadataChanged(metadata: MediaMetadata?) {
                    if (!token.get()) return
                    onUpdatedCallback?.invoke()
                }

                override fun onSessionDestroyed() {
                    if (!token.get()) return
                    synchronized(osLock) {
                        trackedControllers.remove(sessionToken)?.let { entry ->
                            runCatching { entry.controller.unregisterCallback(entry.callback) }
                        }
                    }
                    onUpdatedCallback?.invoke()
                }
            }
            val registered = runCatching {
                controller.registerCallback(cb, osHandler)
                true
            }.getOrDefault(false)
            if (registered) {
                trackedControllers[sessionToken] = TrackedController(controller, cb)
            }
        }
    }

    private fun extractSnapshot(
        controller: MediaController,
        includeMetadataAndArtwork: Boolean,
        nowElapsedMs: Long,
        wallClockIso: String
    ): OsMediaSessionSnapshot {
        val pkg = controller.packageName ?: "unknown"
        val appName = resolveAppLabel(pkg)
        val pb = controller.playbackState
        val stateInt = pb?.state ?: PlaybackState.STATE_NONE
        val playbackState = mapPlaybackState(stateInt)
        val metadata = controller.metadata

        val durationMs = metadata?.getLong(MediaMetadata.METADATA_KEY_DURATION)?.takeIf { it > 0L }
            ?.coerceAtMost(MediaControlsProtocolBounds.MAX_DURATION_MS)
        val estPosition = pb?.let {
            computeEstimatedPositionMs(
                rawPositionMs = it.position,
                playbackSpeed = it.playbackSpeed,
                isPlaying = stateInt == PlaybackState.STATE_PLAYING,
                lastUpdateElapsedMs = it.lastPositionUpdateTime,
                nowElapsedMs = nowElapsedMs,
                durationMs = durationMs
            )
        }
        val speed = pb?.playbackSpeed?.takeIf { it.isFinite() && it >= 0f && it <= 8f }?.toDouble()
        val actions = pb?.actions ?: 0L
        val supported = computeSupportedCommands(stateInt, actions, durationMs, estPosition)

        var title: String? = null
        var artist: String? = null
        var album: String? = null
        var artwork: EncodedArtworkData? = null
        if (includeMetadataAndArtwork && metadata != null) {
            title = readCleanMetadataText(metadata, MediaMetadata.METADATA_KEY_DISPLAY_TITLE, MediaMetadata.METADATA_KEY_TITLE)
            artist = readCleanMetadataText(metadata, MediaMetadata.METADATA_KEY_ARTIST, MediaMetadata.METADATA_KEY_ALBUM_ARTIST)
            album = readCleanMetadataText(metadata, MediaMetadata.METADATA_KEY_ALBUM)
            artwork = resolveSafeArtwork(pkg, title, artist, album, metadata)
        }

        return OsMediaSessionSnapshot(
            nativeId = controller.sessionToken,
            packageName = pkg,
            appName = appName,
            playbackState = playbackState,
            title = title,
            artist = artist,
            album = album,
            positionMs = estPosition,
            durationMs = durationMs,
            playbackSpeed = speed,
            positionUpdatedAtUtc = if (estPosition != null) wallClockIso else null,
            supportedCommands = supported,
            artwork = artwork
        )
    }

    private fun readCleanMetadataText(metadata: MediaMetadata, vararg keys: String): String? {
        for (key in keys) {
            val clean = NotificationProtocolValidator.sanitizeSingleLineLabel(metadata.getString(key))
            if (clean.isNotEmpty()) return clean
        }
        return null
    }

    private fun resolveAppLabel(packageName: String): String {
        labelCache[packageName]?.let { return it }
        val resolved = runCatching {
            val pm = appContext.packageManager
            val info = pm.getApplicationInfo(packageName, 0)
            pm.getApplicationLabel(info).toString().trim().takeIf { it.isNotEmpty() }
        }.getOrNull()
        val finalLabel = resolved ?: packageName
        if (!resolved.isNullOrBlank()) {
            if (labelCache.size >= 512) labelCache.clear()
            labelCache.putIfAbsent(packageName, finalLabel)
        }
        return finalLabel
    }

    private fun resolveSafeArtwork(
        pkg: String,
        title: String?,
        artist: String?,
        album: String?,
        metadata: MediaMetadata
    ): EncodedArtworkData? {
        val directBitmap = listOf(
            MediaMetadata.METADATA_KEY_ALBUM_ART,
            MediaMetadata.METADATA_KEY_ART,
            MediaMetadata.METADATA_KEY_DISPLAY_ICON
        ).firstNotNullOfOrNull { key ->
            runCatching { metadata.getBitmap(key) }.getOrNull()?.takeIf { !it.isRecycled && it.width > 0 && it.height > 0 }
        }

        val uriString = if (directBitmap == null) {
            listOf(
                MediaMetadata.METADATA_KEY_ALBUM_ART_URI,
                MediaMetadata.METADATA_KEY_ART_URI,
                MediaMetadata.METADATA_KEY_DISPLAY_ICON_URI
            ).firstNotNullOfOrNull { key ->
                metadata.getString(key)?.trim()?.takeIf { it.isNotEmpty() }
            }
        } else null

        val bitmapSig = if (directBitmap != null) {
            "bmp:${directBitmap.generationId}:${directBitmap.width}x${directBitmap.height}"
        } else {
            "uri:${uriString ?: "none"}"
        }
        val cacheKey = "$pkg|$title|$artist|$album|$bitmapSig"

        synchronized(osLock) {
            if (artworkCache.containsKey(cacheKey)) {
                return artworkCache[cacheKey]
            }
        }

        val encoded = if (directBitmap != null) {
            encodeBoundedBitmap(directBitmap, ownsSourceBitmap = false)
        } else if (uriString != null) {
            loadLocalUriBitmapSafely(uriString)?.let { decoded ->
                encodeBoundedBitmap(decoded, ownsSourceBitmap = true)
            }
        } else null

        synchronized(osLock) {
            artworkCache[cacheKey] = encoded
        }
        return encoded
    }

    private fun loadLocalUriBitmapSafely(rawUri: String): Bitmap? {
        val uri = runCatching { Uri.parse(rawUri) }.getOrNull() ?: return null
        val scheme = uri.scheme?.lowercase() ?: return null
        // Never perform external HTTP(S) fetches or raw file path reads for artwork.
        if (scheme != ContentResolver.SCHEME_CONTENT && scheme != ContentResolver.SCHEME_ANDROID_RESOURCE) {
            return null
        }

        return runCatching {
            val resolver = appContext.contentResolver
            val afdLength = runCatching {
                resolver.openAssetFileDescriptor(uri, "r")?.use { it.length }
            }.getOrNull()
            if (afdLength != null && afdLength > MAX_URI_STREAM_BYTES) {
                return@runCatching null
            }

            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            resolver.openInputStream(uri)?.use { stream ->
                BitmapFactory.decodeStream(stream, null, bounds)
            } ?: return@runCatching null

            val outW = bounds.outWidth
            val outH = bounds.outHeight
            if (outW < MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX ||
                outH < MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX ||
                outW > MAX_SOURCE_BITMAP_DIMENSION * 2 ||
                outH > MAX_SOURCE_BITMAP_DIMENSION * 2 ||
                outW.toLong() * outH.toLong() > MAX_RAW_PIXEL_COUNT
            ) {
                return@runCatching null
            }

            val decodeOpts = BitmapFactory.Options().apply {
                inSampleSize = computeSampleSize(outW, outH, MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX)
                inPreferredConfig = Bitmap.Config.ARGB_8888
            }
            resolver.openInputStream(uri)?.use { stream ->
                BitmapFactory.decodeStream(stream, null, decodeOpts)
            }
        }.getOrNull()
    }

    private fun encodeBoundedBitmap(source: Bitmap, ownsSourceBitmap: Boolean): EncodedArtworkData? {
        var scaled: Bitmap? = null
        try {
            val srcW = source.width
            val srcH = source.height
            if (srcW < MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX ||
                srcH < MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX ||
                srcW > MAX_SOURCE_BITMAP_DIMENSION ||
                srcH > MAX_SOURCE_BITMAP_DIMENSION
            ) {
                return null
            }

            val maxTarget = MediaControlsProtocolBounds.ANDROID_TARGET_ARTWORK_DIMENSION_PX
            val ratio = minOf(maxTarget.toDouble() / srcW, maxTarget.toDouble() / srcH, 1.0)
            val targetW = (srcW * ratio).roundToInt().coerceIn(
                MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX,
                MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX
            )
            val targetH = (srcH * ratio).roundToInt().coerceIn(
                MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX,
                MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX
            )

            val bitmapToCompress = if (targetW != srcW || targetH != srcH) {
                Bitmap.createScaledBitmap(source, targetW, targetH, true).also { scaled = it }
            } else {
                source
            }

            val formats = listOf(
                MediaArtworkMimeTypes.JPEG to Bitmap.CompressFormat.JPEG to 75,
                MediaArtworkMimeTypes.JPEG to Bitmap.CompressFormat.JPEG to 55,
                MediaArtworkMimeTypes.JPEG to Bitmap.CompressFormat.JPEG to 40,
                MediaArtworkMimeTypes.PNG to Bitmap.CompressFormat.PNG to 100
            )
            for ((fmtPair, quality) in formats) {
                val (mime, compressFormat) = fmtPair
                val out = ByteArrayOutputStream()
                if (!bitmapToCompress.compress(compressFormat, quality, out)) continue
                val bytes = out.toByteArray()
                if (bytes.isEmpty() || bytes.size > MediaControlsProtocolBounds.MAX_ENCODED_ARTWORK_BYTES) continue
                val dims = MediaControlsProtocolValidator.inspectImageHeaderDimensions(bytes, mime) ?: continue
                if (dims.first != bitmapToCompress.width || dims.second != bitmapToCompress.height) continue
                val b64 = Base64.getEncoder().encodeToString(bytes)
                if (b64.length > MediaControlsProtocolBounds.MAX_ARTWORK_BASE64_LENGTH) continue
                val sha = MediaControlsProtocolValidator.computeEncodedArtworkSha256Hex(bytes)
                return EncodedArtworkData(
                    artworkHash = sha,
                    mimeType = mime,
                    width = dims.first,
                    height = dims.second,
                    encodedBytes = bytes,
                    dataBase64 = b64
                )
            }
            return null
        } catch (_: Exception) {
            return null
        } finally {
            scaled?.takeIf { !it.isRecycled }?.recycle()
            if (ownsSourceBitmap && !source.isRecycled) {
                source.recycle()
            }
        }
    }
}
