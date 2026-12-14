package com.nexus.android.protocol

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.encodeToJsonElement
import java.security.MessageDigest
import java.time.Instant
import java.util.Base64
import java.util.UUID

object MediaControlsProtocolBounds {
    const val MAX_ENVELOPE_BYTES = NotificationProtocolBounds.MAX_ENVELOPE_BYTES
    const val SAFE_TARGET_ENVELOPE_BYTES = NotificationProtocolBounds.SAFE_SPLIT_BUDGET_BYTES
    const val MAX_SESSIONS_PER_STATE = 8
    const val MAX_SESSION_KEY_LENGTH = 64
    const val MAX_PACKAGE_NAME_LENGTH = 128
    const val MAX_APP_NAME_LENGTH = 80
    const val MAX_TITLE_LENGTH = 256
    const val MAX_ARTIST_LENGTH = 160
    const val MAX_ALBUM_LENGTH = 160
    const val MAX_DETAIL_LENGTH = 128
    const val MAX_REASON_LENGTH = 32
    const val MAX_SUPPORTED_COMMANDS_PER_SESSION = 9
    const val MIN_ARTWORK_DIMENSION_PX = 16
    const val MAX_ARTWORK_DIMENSION_PX = 256
    const val ANDROID_TARGET_ARTWORK_DIMENSION_PX = 96
    const val MAX_ENCODED_ARTWORK_BYTES = 8 * 1024
    const val MAX_ARTWORK_BASE64_LENGTH = 10_924
    const val MAX_DECODED_BITMAP_BYTES = 256L * 1024L
    const val ARTWORK_HASH_HEX_LENGTH = 64
    const val MAX_POSITION_MS = 86_400_000L
    const val MAX_DURATION_MS = 86_400_000L
    const val MIN_SEEK_DELTA_MS = 1_000L
    const val MAX_SEEK_DELTA_MS = 300_000L
    const val DEFAULT_SEEK_DELTA_MS = 10_000L
    const val MAX_PLAYBACK_SPEED = 8.0
}

object MediaSharingStatuses {
    const val ENABLED = "enabled"
    const val SHARING_PAUSED = "sharing_paused"
    const val DISABLED = "disabled"
    const val PERMISSION_DENIED = "permission_denied"
    const val LISTENER_DISCONNECTED = "listener_disconnected"
}

object MediaSharingStatusReasons {
    const val SESSION_START = "session_start"
    const val SESSION_CHANGED = "session_changed"
    const val USER_DISABLED = "user_disabled"
    const val USER_ENABLED = "user_enabled"
    const val PERMISSION_REVOKED = "permission_revoked"
    const val LISTENER_RECONNECTING = "listener_reconnecting"
}

object MediaPlaybackStates {
    const val PLAYING = "playing"
    const val PAUSED = "paused"
    const val STOPPED = "stopped"
    const val BUFFERING = "buffering"
    const val CONNECTING = "connecting"
    const val ERROR = "error"
    const val NONE = "none"
    const val UNKNOWN = "unknown"
}

object MediaCommands {
    const val PLAY = "play"
    const val PAUSE = "pause"
    const val TOGGLE_PLAY_PAUSE = "toggle_play_pause"
    const val NEXT = "next"
    const val PREVIOUS = "previous"
    const val STOP = "stop"
    const val SEEK_TO = "seek_to"
    const val SEEK_FORWARD = "seek_forward"
    const val SEEK_BACKWARD = "seek_backward"
}

object MediaCommandAckStatuses {
    const val EXECUTED = "executed"
    const val UNSUPPORTED = "unsupported"
    const val SESSION_NOT_FOUND = "session_not_found"
    const val PERMISSION_DENIED = "permission_denied"
    const val LISTENER_DISCONNECTED = "listener_disconnected"
    const val DISABLED = "disabled"
    const val SHARING_PAUSED = "sharing_paused"
    const val RATE_LIMITED = "rate_limited"
    const val INVALID_PARAMETER = "invalid_parameter"
    const val FAILED = "failed"
}

object MediaArtworkMimeTypes {
    const val JPEG = "image/jpeg"
    const val PNG = "image/png"
}

object MediaRequestReasons {
    const val MANUAL_REFRESH = "manual_refresh"
    const val RECONNECT = "reconnect"
    const val USER_ENABLED = "user_enabled"
    const val ARTWORK_MISSING = "artwork_missing"
}

@Serializable
data class MediaStatusPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val sharingStatus: String,
    val permissionGranted: Boolean,
    val listenerBound: Boolean,
    val sharingEnabled: Boolean,
    val sharingPaused: Boolean,
    val metadataRedacted: Boolean = false,
    val reason: String? = null
)

@Serializable
data class MediaSessionItem(
    val sessionKey: String,
    val packageName: String,
    val appName: String,
    val playbackState: String,
    val title: String? = null,
    val artist: String? = null,
    val album: String? = null,
    val positionMs: Long? = null,
    val durationMs: Long? = null,
    val playbackSpeed: Double? = null,
    val positionUpdatedAtUtc: String? = null,
    val artworkHash: String? = null,
    val supportedCommands: List<String>? = null
)

@Serializable
data class MediaStatePayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val activeSessionKey: String? = null,
    val truncated: Boolean = false,
    val sessions: List<MediaSessionItem>? = null
)

@Serializable
data class MediaArtworkPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val sessionKey: String,
    val artworkHash: String,
    val mimeType: String,
    val width: Int,
    val height: Int,
    val dataBase64: String
)

@Serializable
data class MediaCommandPayload(
    val sessionKey: String,
    val command: String,
    val positionMs: Long? = null,
    val deltaMs: Long? = null
)

@Serializable
data class MediaCommandAckPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val sessionKey: String,
    val command: String,
    val status: String,
    val detail: String? = null
)

@Serializable
data class MediaRequestPayload(
    val reason: String,
    val sessionKey: String? = null,
    val artworkHash: String? = null
)

data class ArtworkValidationResult(
    val validation: ValidationResult,
    val encodedBytes: ByteArray? = null
)

data class PackedMediaStateResult(
    val serialized: SerializedEnvelopeResult,
    val payload: MediaStatePayload
)

/**
 * Validates `media.controls.v1` payloads cleanly across Android and Windows:
 * strict UTC parsing, control-character blocking, command parameter enforcement,
 * container dimension verification, and SHA-256 over exact encoded image bytes.
 */
object MediaControlsProtocolValidator {
    private val allowedSharingStatuses = setOf(
        MediaSharingStatuses.ENABLED,
        MediaSharingStatuses.SHARING_PAUSED,
        MediaSharingStatuses.DISABLED,
        MediaSharingStatuses.PERMISSION_DENIED,
        MediaSharingStatuses.LISTENER_DISCONNECTED
    )

    private val allowedStatusReasons = setOf(
        MediaSharingStatusReasons.SESSION_START,
        MediaSharingStatusReasons.SESSION_CHANGED,
        MediaSharingStatusReasons.USER_DISABLED,
        MediaSharingStatusReasons.USER_ENABLED,
        MediaSharingStatusReasons.PERMISSION_REVOKED,
        MediaSharingStatusReasons.LISTENER_RECONNECTING
    )

    private val allowedPlaybackStates = setOf(
        MediaPlaybackStates.PLAYING,
        MediaPlaybackStates.PAUSED,
        MediaPlaybackStates.STOPPED,
        MediaPlaybackStates.BUFFERING,
        MediaPlaybackStates.CONNECTING,
        MediaPlaybackStates.ERROR,
        MediaPlaybackStates.NONE,
        MediaPlaybackStates.UNKNOWN
    )

    private val allowedCommands = setOf(
        MediaCommands.PLAY,
        MediaCommands.PAUSE,
        MediaCommands.TOGGLE_PLAY_PAUSE,
        MediaCommands.NEXT,
        MediaCommands.PREVIOUS,
        MediaCommands.STOP,
        MediaCommands.SEEK_TO,
        MediaCommands.SEEK_FORWARD,
        MediaCommands.SEEK_BACKWARD
    )

    private val allowedAckStatuses = setOf(
        MediaCommandAckStatuses.EXECUTED,
        MediaCommandAckStatuses.UNSUPPORTED,
        MediaCommandAckStatuses.SESSION_NOT_FOUND,
        MediaCommandAckStatuses.PERMISSION_DENIED,
        MediaCommandAckStatuses.LISTENER_DISCONNECTED,
        MediaCommandAckStatuses.DISABLED,
        MediaCommandAckStatuses.SHARING_PAUSED,
        MediaCommandAckStatuses.RATE_LIMITED,
        MediaCommandAckStatuses.INVALID_PARAMETER,
        MediaCommandAckStatuses.FAILED
    )

    private val allowedMimeTypes = setOf(
        MediaArtworkMimeTypes.JPEG,
        MediaArtworkMimeTypes.PNG
    )

    private val allowedRequestReasons = setOf(
        MediaRequestReasons.MANUAL_REFRESH,
        MediaRequestReasons.RECONNECT,
        MediaRequestReasons.USER_ENABLED,
        MediaRequestReasons.ARTWORK_MISSING
    )

    private val jpegSofMarkers = setOf(
        0xC0, 0xC1, 0xC2, 0xC3,
        0xC5, 0xC6, 0xC7,
        0xC9, 0xCA, 0xCB,
        0xCD, 0xCE, 0xCF
    )

    fun resolveExpectedSharingStatus(
        sharingEnabled: Boolean,
        permissionGranted: Boolean,
        sharingPaused: Boolean,
        listenerBound: Boolean
    ): String {
        if (!sharingEnabled) return MediaSharingStatuses.DISABLED
        if (!permissionGranted) return MediaSharingStatuses.PERMISSION_DENIED
        if (!listenerBound) return MediaSharingStatuses.LISTENER_DISCONNECTED
        if (sharingPaused) return MediaSharingStatuses.SHARING_PAUSED
        return MediaSharingStatuses.ENABLED
    }

    fun isValidSessionKey(sessionKey: String?): Boolean {
        if (sessionKey.isNullOrEmpty() || sessionKey.length > MediaControlsProtocolBounds.MAX_SESSION_KEY_LENGTH) {
            return false
        }
        for (ch in sessionKey) {
            val ok = (ch in 'a'..'z') || (ch in 'A'..'Z') || (ch in '0'..'9') || ch == '_' || ch == '-'
            if (!ok) return false
        }
        return true
    }

    fun isValidLowercaseSha256Hex(hex: String?): Boolean {
        if (hex.isNullOrEmpty() || hex.length != MediaControlsProtocolBounds.ARTWORK_HASH_HEX_LENGTH) {
            return false
        }
        for (ch in hex) {
            if (ch !in '0'..'9' && ch !in 'a'..'f') return false
        }
        return true
    }

    fun computeEncodedArtworkSha256Hex(encodedBytes: ByteArray): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(encodedBytes)
        val sb = StringBuilder(digest.size * 2)
        for (b in digest) {
            val v = b.toInt() and 0xFF
            sb.append("0123456789abcdef"[v ushr 4])
            sb.append("0123456789abcdef"[v and 0x0F])
        }
        return sb.toString()
    }

    fun packAndSerializeState(
        sequenceNumber: Long,
        capturedAtUtc: String,
        activeSessionKey: String?,
        initiallyTruncated: Boolean,
        sessions: List<MediaSessionItem>,
        envelopeId: String = UUID.randomUUID().toString(),
        timestampUtc: String = capturedAtUtc
    ): PackedMediaStateResult {
        var current = sessions.take(MediaControlsProtocolBounds.MAX_SESSIONS_PER_STATE).map { item ->
            normalizeSessionItemForWire(item)
        }.toMutableList()
        var truncated = initiallyTruncated || sessions.size > MediaControlsProtocolBounds.MAX_SESSIONS_PER_STATE

        fun trySerialize(list: List<MediaSessionItem>, isTruncated: Boolean): PackedMediaStateResult {
            val active = activeSessionKey?.takeIf { key -> list.any { it.sessionKey == key } }
            val payload = MediaStatePayload(
                sequenceNumber = sequenceNumber,
                capturedAtUtc = capturedAtUtc,
                activeSessionKey = active,
                truncated = isTruncated,
                sessions = list
            )
            val env = ProtocolEnvelope(
                v = 1,
                type = MessageTypes.MEDIA_STATE,
                id = envelopeId,
                timestampUtc = timestampUtc,
                payload = ProtocolJson.json.encodeToJsonElement(payload)
            )
            val serialized = ProtocolEnvelopeSerializer.serializeAndValidate(
                env,
                MediaControlsProtocolBounds.SAFE_TARGET_ENVELOPE_BYTES
            )
            return PackedMediaStateResult(serialized, payload)
        }

        var attempt = trySerialize(current, truncated)
        if (attempt.serialized.isValid) return attempt

        // Deterministically compact metadata fields (album -> artist -> title) across sessions if close to 15 KB.
        val caps = intArrayOf(64, 32, 0)
        for (cap in caps) {
            for (i in current.lastIndex downTo 0) {
                val item = current[i]
                current[i] = item.copy(
                    album = item.album?.takeIf { cap > 0 }?.let {
                        NotificationProtocolValidator.truncateSurrogateSafe(it, cap, cap * 2).ifEmpty { null }
                    },
                    artist = item.artist?.let {
                        val limit = maxOf(cap, 48)
                        NotificationProtocolValidator.truncateSurrogateSafe(it, limit, limit * 2).ifEmpty { null }
                    },
                    title = item.title?.let {
                        val limit = maxOf(cap, 80)
                        NotificationProtocolValidator.truncateSurrogateSafe(it, limit, limit * 2).ifEmpty { null }
                    }
                )
            }
            attempt = trySerialize(current, truncated)
            if (attempt.serialized.isValid) return attempt
        }

        while (current.size > 1) {
            current.removeAt(current.lastIndex)
            truncated = true
            attempt = trySerialize(current, truncated)
            if (attempt.serialized.isValid) return attempt
        }

        // Final check up to hard 16,384-byte wire ceiling.
        val active = activeSessionKey?.takeIf { key -> current.any { it.sessionKey == key } }
        val finalPayload = MediaStatePayload(sequenceNumber, capturedAtUtc, active, truncated, current)
        val env = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.MEDIA_STATE,
            id = envelopeId,
            timestampUtc = timestampUtc,
            payload = ProtocolJson.json.encodeToJsonElement(finalPayload)
        )
        return PackedMediaStateResult(
            ProtocolEnvelopeSerializer.serializeAndValidate(env, MediaControlsProtocolBounds.MAX_ENVELOPE_BYTES),
            finalPayload
        )
    }

    private fun normalizeSessionItemForWire(item: MediaSessionItem): MediaSessionItem {
        fun cleanField(raw: String?, maxChars: Int): String? {
            if (raw == null) return null
            val single = NotificationProtocolValidator.sanitizeSingleLineLabel(raw)
            if (single.isEmpty()) return null
            return NotificationProtocolValidator.truncateSurrogateSafe(single, maxChars, maxChars * 3)
                .ifEmpty { null }
        }

        val cleanPkg = cleanField(item.packageName, MediaControlsProtocolBounds.MAX_PACKAGE_NAME_LENGTH) ?: "unknown"
        val cleanApp = cleanField(item.appName, MediaControlsProtocolBounds.MAX_APP_NAME_LENGTH) ?: cleanPkg
        return item.copy(
            packageName = cleanPkg,
            appName = cleanApp,
            title = cleanField(item.title, MediaControlsProtocolBounds.MAX_TITLE_LENGTH),
            artist = cleanField(item.artist, MediaControlsProtocolBounds.MAX_ARTIST_LENGTH),
            album = cleanField(item.album, MediaControlsProtocolBounds.MAX_ALBUM_LENGTH)
        )
    }

    fun validateStatus(payload: MediaStatusPayload?, serializedEnvelopeBytes: Int? = null): ValidationResult {
        NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes).let {
            if (!it.isValid) return it
        }
        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.status payload is required.")
        }
        if (payload.sequenceNumber < 1) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.")
        }
        if (payload.sharingStatus !in allowedSharingStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid sharingStatus.")
        }
        if (!payload.permissionGranted && payload.listenerBound) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "listenerBound cannot be true when permissionGranted is false.")
        }
        val expected = resolveExpectedSharingStatus(
            sharingEnabled = payload.sharingEnabled,
            permissionGranted = payload.permissionGranted,
            sharingPaused = payload.sharingPaused,
            listenerBound = payload.listenerBound
        )
        if (payload.sharingStatus != expected) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "sharingStatus '${payload.sharingStatus}' disagrees with precedence status '$expected'."
            )
        }
        if (payload.reason != null &&
            (payload.reason.length > MediaControlsProtocolBounds.MAX_REASON_LENGTH ||
                ProtocolValidator.containsControlCharacters(payload.reason) ||
                payload.reason !in allowedStatusReasons)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid media.status reason.")
        }
        return ValidationResult.ok()
    }

    fun validateState(payload: MediaStatePayload?, serializedEnvelopeBytes: Int? = null): ValidationResult {
        NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes).let {
            if (!it.isValid) return it
        }
        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.state payload is required.")
        }
        if (payload.sequenceNumber < 1) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.")
        }
        val sessions = payload.sessions
            ?: return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sessions array is required.")
        if (sessions.size > MediaControlsProtocolBounds.MAX_SESSIONS_PER_STATE) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "sessions cannot exceed ${MediaControlsProtocolBounds.MAX_SESSIONS_PER_STATE}."
            )
        }
        val seenKeys = HashSet<String>(sessions.size)
        for (item in sessions) {
            val itemCheck = validateSessionItem(item)
            if (!itemCheck.isValid) return itemCheck
            if (!seenKeys.add(item.sessionKey)) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Duplicate sessionKey in media.state.")
            }
        }
        if (payload.activeSessionKey != null &&
            (!isValidSessionKey(payload.activeSessionKey) || payload.activeSessionKey !in seenKeys)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "activeSessionKey must match a session in sessions.")
        }
        return ValidationResult.ok()
    }

    fun validateSessionItem(item: MediaSessionItem?): ValidationResult {
        if (item == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Media session item cannot be null.")
        }
        if (!isValidSessionKey(item.sessionKey)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid sessionKey.")
        }
        if (item.packageName.isBlank() ||
            item.packageName.length > MediaControlsProtocolBounds.MAX_PACKAGE_NAME_LENGTH ||
            ProtocolValidator.containsControlCharacters(item.packageName)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid packageName.")
        }
        if (item.appName.isBlank() ||
            item.appName.length > MediaControlsProtocolBounds.MAX_APP_NAME_LENGTH ||
            ProtocolValidator.containsControlCharacters(item.appName)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid appName.")
        }
        if (item.playbackState !in allowedPlaybackStates) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid playbackState.")
        }
        if (item.title != null &&
            (item.title.length > MediaControlsProtocolBounds.MAX_TITLE_LENGTH ||
                ProtocolValidator.containsControlCharacters(item.title))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid media title.")
        }
        if (item.artist != null &&
            (item.artist.length > MediaControlsProtocolBounds.MAX_ARTIST_LENGTH ||
                ProtocolValidator.containsControlCharacters(item.artist))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid media artist.")
        }
        if (item.album != null &&
            (item.album.length > MediaControlsProtocolBounds.MAX_ALBUM_LENGTH ||
                ProtocolValidator.containsControlCharacters(item.album))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid media album.")
        }
        if (item.positionMs != null && item.positionMs !in 0L..MediaControlsProtocolBounds.MAX_POSITION_MS) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "positionMs is out of range.")
        }
        if (item.durationMs != null && item.durationMs !in 0L..MediaControlsProtocolBounds.MAX_DURATION_MS) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "durationMs is out of range.")
        }
        if (item.playbackSpeed != null &&
            (!item.playbackSpeed.isFinite() ||
                item.playbackSpeed < 0.0 ||
                item.playbackSpeed > MediaControlsProtocolBounds.MAX_PLAYBACK_SPEED)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "playbackSpeed is out of range.")
        }
        if (item.positionUpdatedAtUtc != null &&
            NotificationProtocolValidator.parseStrictUtcTimestamp(item.positionUpdatedAtUtc) == null
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "positionUpdatedAtUtc must be a strict ISO-8601 UTC timestamp.")
        }
        if (item.artworkHash != null && !isValidLowercaseSha256Hex(item.artworkHash)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "artworkHash must be 64 lowercase hex characters.")
        }
        val cmds = item.supportedCommands
        if (cmds != null) {
            if (cmds.size > MediaControlsProtocolBounds.MAX_SUPPORTED_COMMANDS_PER_SESSION) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "supportedCommands exceeds bound.")
            }
            val unique = HashSet<String>(cmds.size)
            for (c in cmds) {
                if (c !in allowedCommands || !unique.add(c)) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "supportedCommands contains invalid or duplicate entry.")
                }
            }
        }
        return ValidationResult.ok()
    }

    fun validateArtwork(payload: MediaArtworkPayload?, serializedEnvelopeBytes: Int? = null): ArtworkValidationResult {
        NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes).let {
            if (!it.isValid) return ArtworkValidationResult(it)
        }
        if (payload == null) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.artwork payload is required."))
        }
        if (payload.sequenceNumber < 1) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1."))
        }
        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "capturedAtUtc must be a strict ISO-8601 UTC timestamp."))
        }
        if (!isValidSessionKey(payload.sessionKey)) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid media.artwork sessionKey."))
        }
        if (!isValidLowercaseSha256Hex(payload.artworkHash)) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "artworkHash must be 64 lowercase hex characters."))
        }
        if (payload.mimeType !in allowedMimeTypes) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported artwork mimeType."))
        }
        if (payload.width !in MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX..MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX ||
            payload.height !in MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX..MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX
        ) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Artwork dimensions must be within 16..256 px."))
        }
        if (payload.width.toLong() * payload.height.toLong() * 4L > MediaControlsProtocolBounds.MAX_DECODED_BITMAP_BYTES) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Artwork decoded memory footprint exceeds bound."))
        }
        if (payload.dataBase64.isBlank() ||
            payload.dataBase64.length > MediaControlsProtocolBounds.MAX_ARTWORK_BASE64_LENGTH ||
            ProtocolValidator.containsControlCharacters(payload.dataBase64)
        ) {
            return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid or oversized artwork dataBase64."))
        }

        val decoded = runCatching { Base64.getDecoder().decode(payload.dataBase64) }.getOrNull()
            ?: return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Malformed artwork dataBase64."))

        if (decoded.isEmpty() || decoded.size > MediaControlsProtocolBounds.MAX_ENCODED_ARTWORK_BYTES) {
            return ArtworkValidationResult(
                ValidationResult.fail(
                    ProtocolErrorCodes.PAYLOAD_TOO_LARGE,
                    "Encoded artwork bytes (${decoded.size}) must be 1..${MediaControlsProtocolBounds.MAX_ENCODED_ARTWORK_BYTES}."
                )
            )
        }

        val actualHash = computeEncodedArtworkSha256Hex(decoded)
        if (actualHash != payload.artworkHash) {
            return ArtworkValidationResult(
                ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "artworkHash does not match SHA-256 of encoded artwork bytes.")
            )
        }

        val dims = inspectImageHeaderDimensions(decoded, payload.mimeType)
            ?: return ArtworkValidationResult(ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Malformed or unsupported image header dimensions."))

        if (dims.first != payload.width || dims.second != payload.height) {
            return ArtworkValidationResult(
                ValidationResult.fail(
                    ProtocolErrorCodes.INVALID_ENVELOPE,
                    "Declared artwork dimensions (${payload.width}x${payload.height}) do not match image header (${dims.first}x${dims.second})."
                )
            )
        }

        return ArtworkValidationResult(ValidationResult.ok(), decoded)
    }

    fun inspectImageHeaderDimensions(encodedBytes: ByteArray, mimeType: String): Pair<Int, Int>? {
        if (mimeType == MediaArtworkMimeTypes.PNG) {
            if (encodedBytes.size < 24 ||
                (encodedBytes[0].toInt() and 0xFF) != 0x89 ||
                (encodedBytes[1].toInt() and 0xFF) != 0x50 ||
                (encodedBytes[2].toInt() and 0xFF) != 0x4E ||
                (encodedBytes[3].toInt() and 0xFF) != 0x47 ||
                (encodedBytes[4].toInt() and 0xFF) != 0x0D ||
                (encodedBytes[5].toInt() and 0xFF) != 0x0A ||
                (encodedBytes[6].toInt() and 0xFF) != 0x1A ||
                (encodedBytes[7].toInt() and 0xFF) != 0x0A
            ) {
                return null
            }
            val chunkLen = readUInt32Be(encodedBytes, 8)
            if (chunkLen != 13L ||
                encodedBytes[12] != 'I'.code.toByte() ||
                encodedBytes[13] != 'H'.code.toByte() ||
                encodedBytes[14] != 'D'.code.toByte() ||
                encodedBytes[15] != 'R'.code.toByte()
            ) {
                return null
            }
            val w = readUInt32Be(encodedBytes, 16)
            val h = readUInt32Be(encodedBytes, 20)
            if (w !in MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX..MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX ||
                h !in MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX..MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX
            ) {
                return null
            }
            if (w * h * 4L > MediaControlsProtocolBounds.MAX_DECODED_BITMAP_BYTES) return null
            return w.toInt() to h.toInt()
        }

        if (mimeType == MediaArtworkMimeTypes.JPEG) {
            if (encodedBytes.size < 4 ||
                (encodedBytes[0].toInt() and 0xFF) != 0xFF ||
                (encodedBytes[1].toInt() and 0xFF) != 0xD8 ||
                (encodedBytes[2].toInt() and 0xFF) != 0xFF
            ) {
                return null
            }
            var pos = 2
            while (pos < encodedBytes.size) {
                while (pos < encodedBytes.size && (encodedBytes[pos].toInt() and 0xFF) != 0xFF) pos++
                while (pos < encodedBytes.size && (encodedBytes[pos].toInt() and 0xFF) == 0xFF) pos++
                if (pos >= encodedBytes.size) break

                val marker = encodedBytes[pos++].toInt() and 0xFF
                if (marker == 0x00 || marker == 0x01 || marker in 0xD0..0xD8) continue
                if (marker == 0xD9 || marker == 0xDA) break
                if (pos + 2 > encodedBytes.size) break

                val segLen = ((encodedBytes[pos].toInt() and 0xFF) shl 8) or (encodedBytes[pos + 1].toInt() and 0xFF)
                if (segLen < 2 || pos + segLen > encodedBytes.size) return null

                if (marker in jpegSofMarkers) {
                    if (segLen < 8 || pos + 7 > encodedBytes.size) return null
                    val h = ((encodedBytes[pos + 3].toInt() and 0xFF) shl 8) or (encodedBytes[pos + 4].toInt() and 0xFF)
                    val w = ((encodedBytes[pos + 5].toInt() and 0xFF) shl 8) or (encodedBytes[pos + 6].toInt() and 0xFF)
                    if (w !in MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX..MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX ||
                        h !in MediaControlsProtocolBounds.MIN_ARTWORK_DIMENSION_PX..MediaControlsProtocolBounds.MAX_ARTWORK_DIMENSION_PX
                    ) {
                        return null
                    }
                    if (w.toLong() * h.toLong() * 4L > MediaControlsProtocolBounds.MAX_DECODED_BITMAP_BYTES) return null
                    return w to h
                }
                pos += segLen
            }
            return null
        }

        return null
    }

    private fun readUInt32Be(bytes: ByteArray, offset: Int): Long =
        ((bytes[offset].toLong() and 0xFFL) shl 24) or
            ((bytes[offset + 1].toLong() and 0xFFL) shl 16) or
            ((bytes[offset + 2].toLong() and 0xFFL) shl 8) or
            (bytes[offset + 3].toLong() and 0xFFL)

    fun validateCommand(
        payload: MediaCommandPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes).let {
            if (!it.isValid) return it
        }
        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.command requires a valid envelope id.")
        }
        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.command payload is required.")
        }
        if (!isValidSessionKey(payload.sessionKey)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid media.command sessionKey.")
        }
        if (payload.command !in allowedCommands) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported media command '${payload.command}'.")
        }

        when (payload.command) {
            MediaCommands.SEEK_TO -> {
                if (payload.positionMs == null ||
                    payload.positionMs !in 0L..MediaControlsProtocolBounds.MAX_POSITION_MS ||
                    payload.deltaMs != null
                ) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "seek_to requires valid positionMs and null deltaMs.")
                }
            }
            MediaCommands.SEEK_FORWARD,
            MediaCommands.SEEK_BACKWARD -> {
                if (payload.positionMs != null) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "${payload.command} must have null positionMs.")
                }
                val delta = payload.deltaMs
                if (delta != null && delta !in MediaControlsProtocolBounds.MIN_SEEK_DELTA_MS..MediaControlsProtocolBounds.MAX_SEEK_DELTA_MS) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "deltaMs must be within 1,000..300,000 ms.")
                }
            }
            else -> {
                if (payload.positionMs != null || payload.deltaMs != null) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "${payload.command} does not accept positionMs or deltaMs.")
                }
            }
        }
        return ValidationResult.ok()
    }

    fun validateCommandAck(
        payload: MediaCommandAckPayload?,
        replyTo: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes).let {
            if (!it.isValid) return it
        }
        if (!ProtocolValidator.validateTransferId(replyTo).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.command.ack requires valid replyTo.")
        }
        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.command.ack payload is required.")
        }
        if (payload.sequenceNumber < 1) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.")
        }
        if (!isValidSessionKey(payload.sessionKey)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid sessionKey in media.command.ack.")
        }
        if (payload.command !in allowedCommands) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid command in media.command.ack.")
        }
        if (payload.status !in allowedAckStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid status in media.command.ack.")
        }
        if (payload.detail != null &&
            (payload.detail.length > MediaControlsProtocolBounds.MAX_DETAIL_LENGTH ||
                ProtocolValidator.containsControlCharacters(payload.detail))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid detail in media.command.ack.")
        }
        return ValidationResult.ok()
    }

    fun validateRequest(
        payload: MediaRequestPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes).let {
            if (!it.isValid) return it
        }
        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media.request requires a valid envelope id.")
        }
        if (payload == null || payload.reason !in allowedRequestReasons) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid media.request reason.")
        }
        if (payload.reason == MediaRequestReasons.ARTWORK_MISSING) {
            if (!isValidSessionKey(payload.sessionKey) || !isValidLowercaseSha256Hex(payload.artworkHash)) {
                return ValidationResult.fail(
                    ProtocolErrorCodes.INVALID_ENVELOPE,
                    "artwork_missing request requires valid sessionKey and 64-hex artworkHash."
                )
            }
        } else if (payload.sessionKey != null || payload.artworkHash != null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Non-artwork request must have null sessionKey and artworkHash.")
        }
        return ValidationResult.ok()
    }
}
