package com.nexus.android.protocol

import kotlinx.serialization.encodeToString
import java.security.MessageDigest
import java.time.Instant
import java.time.OffsetDateTime
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Locale
import java.util.UUID

object NotificationProtocolBounds {
    const val MAX_ENVELOPE_BYTES = 16 * 1024
    const val SAFE_SPLIT_BUDGET_BYTES = 15 * 1024
    const val MAX_MANAGED_NOTIFICATIONS_PER_DEVICE = 100
    const val MAX_DISMISS_BATCH_SIZE = 32
    const val MAX_MANIFEST_CHUNK_KEYS = 25
    const val MAX_KEY_LENGTH = 256
    const val MAX_PACKAGE_LENGTH = 255
    const val MAX_APP_NAME_LENGTH = 128
    const val MAX_TITLE_LENGTH = 200
    const val MAX_TEXT_LENGTH = 1500
    const val MAX_SUB_TEXT_LENGTH = 200
    const val MAX_REASON_LENGTH = 128
    const val MAX_REPLY_ACTION_LABEL_LENGTH = 48
    const val MAX_REPLY_TEXT_LENGTH = 1000
    const val MAX_REPLY_TEXT_UTF8_BYTES = 4096
    const val MAX_COMBINED_FIELDS_UTF8_BYTES = 12 * 1024
}

data class SerializedEnvelopeResult(
    val isValid: Boolean,
    val rawJson: String? = null,
    val utf8ByteCount: Int = 0,
    val errorCode: String? = null,
    val errorMessage: String? = null
)

data class PackedNotificationBatch<T>(
    val envelopeId: String,
    val rawJson: String,
    val utf8ByteCount: Int,
    val items: List<T>
)

object ProtocolEnvelopeSerializer {
    fun serializeAndValidate(
        envelope: ProtocolEnvelope,
        maxBytes: Int = NotificationProtocolBounds.MAX_ENVELOPE_BYTES
    ): SerializedEnvelopeResult {
        val envCheck = ProtocolValidator.validateEnvelope(envelope)
        if (!envCheck.isValid) {
            return SerializedEnvelopeResult(
                isValid = false,
                errorCode = envCheck.errorCode,
                errorMessage = envCheck.errorMessage
            )
        }

        val rawJson = ProtocolJson.json.encodeToString(envelope)
        val utf8Bytes = rawJson.toByteArray(Charsets.UTF_8).size
        if (utf8Bytes > maxBytes) {
            return SerializedEnvelopeResult(
                isValid = false,
                utf8ByteCount = utf8Bytes,
                errorCode = ProtocolErrorCodes.PAYLOAD_TOO_LARGE,
                errorMessage = "Serialized envelope ($utf8Bytes UTF-8 bytes) exceeds $maxBytes byte limit."
            )
        }

        return SerializedEnvelopeResult(isValid = true, rawJson = rawJson, utf8ByteCount = utf8Bytes)
    }

    fun <T> tryPackBatches(
        items: List<T>,
        maxCountPerBatch: Int,
        safeBudgetBytes: Int = NotificationProtocolBounds.SAFE_SPLIT_BUDGET_BYTES,
        buildEnvelope: (envelopeId: String, chunk: List<T>) -> ProtocolEnvelope
    ): Pair<List<PackedNotificationBatch<T>>?, String?> {
        if (maxCountPerBatch <= 0) return null to "maxCountPerBatch must be >= 1."
        if (items.isEmpty()) return emptyList<PackedNotificationBatch<T>>() to null
        val batches = mutableListOf<PackedNotificationBatch<T>>()
        val current = mutableListOf<T>()
        var index = 0
        while (index < items.size) {
            val next = items[index]
            current.add(next)
            val probeId = UUID.randomUUID().toString()
            val probeEnv = buildEnvelope(probeId, current)
            val probe = serializeAndValidate(probeEnv, safeBudgetBytes)

            if (probe.isValid && current.size <= maxCountPerBatch) {
                if (current.size == maxCountPerBatch || index == items.lastIndex) {
                    batches.add(PackedNotificationBatch(probeId, probe.rawJson!!, probe.utf8ByteCount, current.toList()))
                    current.clear()
                }
                index++
                continue
            }

            if (current.size == 1) {
                val hardFit = serializeAndValidate(probeEnv, NotificationProtocolBounds.MAX_ENVELOPE_BYTES)
                if (!hardFit.isValid) {
                    return null to (hardFit.errorMessage ?: "Single item exceeds maximum envelope limit.")
                }
                batches.add(PackedNotificationBatch(probeId, hardFit.rawJson!!, hardFit.utf8ByteCount, current.toList()))
                current.clear()
                index++
                continue
            }

            current.removeAt(current.lastIndex)
            val commitId = UUID.randomUUID().toString()
            val commitEnv = buildEnvelope(commitId, current)
            val committed = serializeAndValidate(commitEnv, NotificationProtocolBounds.MAX_ENVELOPE_BYTES)
            if (!committed.isValid) {
                return null to (committed.errorMessage ?: "Failed to pack notification batch within envelope limit.")
            }
            batches.add(PackedNotificationBatch(commitId, committed.rawJson!!, committed.utf8ByteCount, current.toList()))
            current.clear()
        }

        if (current.isNotEmpty()) {
            val tailId = UUID.randomUUID().toString()
            val tailEnv = buildEnvelope(tailId, current)
            val serializedTail = serializeAndValidate(tailEnv, NotificationProtocolBounds.MAX_ENVELOPE_BYTES)
            if (!serializedTail.isValid) {
                return null to (serializedTail.errorMessage ?: "Failed to pack trailing notification batch.")
            }
            batches.add(PackedNotificationBatch(tailId, serializedTail.rawJson!!, serializedTail.utf8ByteCount, current.toList()))
        }

        return batches to null
    }
}

object NotificationProtocolValidator {
    private val canonicalUtcFormatter: DateTimeFormatter =
        DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'", Locale.ROOT).withZone(ZoneOffset.UTC)

    private val allowedRemoveReasons = setOf(
        NotificationRemoveReasons.USER_DISMISSED,
        NotificationRemoveReasons.MARKED_READ,
        NotificationRemoveReasons.CANCELED,
        NotificationRemoveReasons.APP_BLOCKED,
        NotificationRemoveReasons.CAP_EVICTED,
        NotificationRemoveReasons.EXPIRED
    )

    private val allowedDismissAckStatuses = setOf(
        NotificationDismissAckStatuses.ACCEPTED,
        NotificationDismissAckStatuses.NOT_FOUND,
        NotificationDismissAckStatuses.NOT_CLEARABLE,
        NotificationDismissAckStatuses.LISTENER_DISCONNECTED,
        NotificationDismissAckStatuses.PERMISSION_DENIED,
        NotificationDismissAckStatuses.SYNC_DISABLED,
        NotificationDismissAckStatuses.PAUSED,
        NotificationDismissAckStatuses.FAILED
    )

    private val allowedReplyAckStatuses = setOf(
        NotificationReplyAckStatuses.SENT,
        NotificationReplyAckStatuses.NOT_FOUND,
        NotificationReplyAckStatuses.NOT_REPLYABLE,
        NotificationReplyAckStatuses.LISTENER_DISCONNECTED,
        NotificationReplyAckStatuses.PERMISSION_DENIED,
        NotificationReplyAckStatuses.SYNC_DISABLED,
        NotificationReplyAckStatuses.PAUSED,
        NotificationReplyAckStatuses.FAILED
    )

    fun resolveExpectedStatus(
        mirroringEnabled: Boolean,
        permissionGranted: Boolean,
        paused: Boolean,
        listenerBound: Boolean
    ): String {
        if (!mirroringEnabled) return NotificationMirrorStatuses.DISABLED
        if (!permissionGranted) return NotificationMirrorStatuses.PERMISSION_DENIED
        if (paused) return NotificationMirrorStatuses.PAUSED
        if (!listenerBound) return NotificationMirrorStatuses.LISTENER_DISCONNECTED
        return NotificationMirrorStatuses.CONNECTED
    }

    fun containsStrictControlCharacters(value: String?): Boolean =
        ProtocolValidator.containsControlCharacters(value)

    fun containsDisallowedTextControlCharacters(value: String?): Boolean {
        if (value.isNullOrEmpty()) return false
        for (ch in value) {
            val code = ch.code
            if ((code < 0x20 && ch != '\n' && ch != '\t') || (code in 0x7F..0x9F)) {
                return true
            }
        }
        return false
    }

    fun sanitizeBodyText(raw: String?): String? {
        if (raw == null) return null
        val normalizedNewlines = raw.replace("\r\n", "\n").replace('\r', '\n')
        val sb = StringBuilder(normalizedNewlines.length)
        for (ch in normalizedNewlines) {
            val code = ch.code
            if ((code < 0x20 && ch != '\n' && ch != '\t') || (code in 0x7F..0x9F)) {
                sb.append(' ')
            } else {
                sb.append(ch)
            }
        }
        return sb.toString().trimEnd()
    }

    fun sanitizeSingleLineLabel(raw: String?): String {
        if (raw.isNullOrEmpty()) return ""
        val sb = StringBuilder(raw.length)
        for (ch in raw) {
            sb.append(if (ch.isISOControl()) ' ' else ch)
        }
        return sb.toString().trim()
    }

    fun parseStrictUtcTimestamp(raw: String?): Instant? {
        if (raw.isNullOrBlank() || raw.length > 64 || containsStrictControlCharacters(raw)) return null
        if (!raw.endsWith("Z") && !raw.endsWith("+00:00")) return null
        val parsed = runCatching { OffsetDateTime.parse(raw) }.getOrNull() ?: return null
        if (parsed.offset != ZoneOffset.UTC) return null
        return Instant.ofEpochMilli(parsed.toInstant().toEpochMilli())
    }

    fun formatCanonicalUtcTimestamp(instant: Instant): String =
        canonicalUtcFormatter.format(Instant.ofEpochMilli(instant.toEpochMilli()))

    fun truncateSurrogateSafe(value: String, maxUtf16Chars: Int, maxUtf8Bytes: Int): String {
        if (value.isEmpty() || maxUtf16Chars <= 0 || maxUtf8Bytes <= 0) return ""
        var limit = minOf(value.length, maxUtf16Chars)
        if (limit < value.length && limit > 0 && value[limit - 1].isHighSurrogate() && value[limit].isLowSurrogate()) {
            limit--
        }
        while (limit > 0) {
            val candidate = value.substring(0, limit)
            if (candidate.toByteArray(Charsets.UTF_8).size <= maxUtf8Bytes) {
                return candidate
            }
            limit--
            if (limit > 0 && value[limit - 1].isHighSurrogate() && value[limit].isLowSurrogate()) {
                limit--
            }
        }
        return ""
    }

    fun computeCanonicalContentHash(
        notificationKey: String,
        packageName: String,
        appName: String,
        title: String?,
        text: String?,
        subText: String?,
        postedAtUtc: Instant,
        canDismiss: Boolean
    ): String {
        val normTitle = title.orEmpty()
        val normText = text.orEmpty()
        val normSubText = subText.orEmpty()
        val canonicalTs = formatCanonicalUtcTimestamp(postedAtUtc)
        val canDismissLiteral = if (canDismiss) "true" else "false"

        fun lenPart(value: String): String {
            val len = value.toByteArray(Charsets.UTF_8).size.toString()
            return "$len:$value"
        }

        val canonical = buildString {
            append(lenPart(notificationKey)).append('|')
            append(lenPart(packageName)).append('|')
            append(lenPart(appName)).append('|')
            append(lenPart(normTitle)).append('|')
            append(lenPart(normText)).append('|')
            append(lenPart(normSubText)).append('|')
            append(canonicalTs).append('|')
            append(canDismissLiteral)
        }

        val digest = MessageDigest.getInstance("SHA-256").digest(canonical.toByteArray(Charsets.UTF_8))
        return digest.joinToString("") { "%02x".format(Locale.ROOT, it) }
    }

    fun validateEnvelopeByteSize(serializedEnvelopeBytes: Int?): ValidationResult {
        if (serializedEnvelopeBytes != null && serializedEnvelopeBytes > NotificationProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(
                ProtocolErrorCodes.PAYLOAD_TOO_LARGE,
                "Serialized envelope exceeds ${NotificationProtocolBounds.MAX_ENVELOPE_BYTES} UTF-8 bytes."
            )
        }
        return ValidationResult.ok()
    }

    fun validateNotificationKey(key: String?): ValidationResult {
        if (key.isNullOrBlank() ||
            key.length > NotificationProtocolBounds.MAX_KEY_LENGTH ||
            containsStrictControlCharacters(key)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid notificationKey.")
        }
        return ValidationResult.ok()
    }

    fun validateStatus(status: NotificationStatusPayload?, serializedEnvelopeBytes: Int? = null): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (status == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Notification status payload is required.")
        }
        if (status.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        if (parseStrictUtcTimestamp(status.updatedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "updatedAtUtc must be a strict ISO-8601 UTC timestamp.")
        }
        if (status.status.isBlank() || containsStrictControlCharacters(status.status)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid notification status string.")
        }
        if (!status.permissionGranted && status.listenerBound) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "listenerBound cannot be true when permissionGranted is false.")
        }

        val expected = resolveExpectedStatus(
            mirroringEnabled = status.mirroringEnabled,
            permissionGranted = status.permissionGranted,
            paused = status.paused,
            listenerBound = status.listenerBound
        )
        if (status.status != expected) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "Notification status '${status.status}' is inconsistent with flags (expected '$expected')."
            )
        }
        return ValidationResult.ok()
    }

    fun validatePost(post: NotificationPostPayload?, serializedEnvelopeBytes: Int? = null): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (post == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Notification post payload is required.")
        }
        val keyCheck = validateNotificationKey(post.notificationKey)
        if (!keyCheck.isValid) return keyCheck
        if (post.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        if (post.packageName.isBlank() ||
            post.packageName.length > NotificationProtocolBounds.MAX_PACKAGE_LENGTH ||
            containsStrictControlCharacters(post.packageName)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid packageName.")
        }
        if (post.appName.isBlank() ||
            post.appName.length > NotificationProtocolBounds.MAX_APP_NAME_LENGTH ||
            containsStrictControlCharacters(post.appName)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid appName.")
        }
        if (post.title != null &&
            (post.title.length > NotificationProtocolBounds.MAX_TITLE_LENGTH || containsDisallowedTextControlCharacters(post.title))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid notification title.")
        }
        if (post.text != null &&
            (post.text.length > NotificationProtocolBounds.MAX_TEXT_LENGTH || containsDisallowedTextControlCharacters(post.text))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid notification text.")
        }
        if (post.subText != null &&
            (post.subText.length > NotificationProtocolBounds.MAX_SUB_TEXT_LENGTH || containsDisallowedTextControlCharacters(post.subText))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid notification subText.")
        }
        if (post.replyActionLabel != null &&
            (post.replyActionLabel.length > NotificationProtocolBounds.MAX_REPLY_ACTION_LABEL_LENGTH || containsStrictControlCharacters(post.replyActionLabel))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid replyActionLabel.")
        }

        val combinedUtf8 =
            post.notificationKey.toByteArray(Charsets.UTF_8).size +
                post.packageName.toByteArray(Charsets.UTF_8).size +
                post.appName.toByteArray(Charsets.UTF_8).size +
                (post.title?.toByteArray(Charsets.UTF_8)?.size ?: 0) +
                (post.text?.toByteArray(Charsets.UTF_8)?.size ?: 0) +
                (post.subText?.toByteArray(Charsets.UTF_8)?.size ?: 0)
        if (combinedUtf8 > NotificationProtocolBounds.MAX_COMBINED_FIELDS_UTF8_BYTES) {
            return ValidationResult.fail(
                ProtocolErrorCodes.PAYLOAD_TOO_LARGE,
                "Combined notification fields ($combinedUtf8 UTF-8 bytes) exceed ${NotificationProtocolBounds.MAX_COMBINED_FIELDS_UTF8_BYTES} byte limit."
            )
        }

        val postedAt = parseStrictUtcTimestamp(post.postedAtUtc)
            ?: return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "postedAtUtc must be a strict ISO-8601 UTC timestamp.")

        if (post.isSnapshot) {
            if (!ProtocolValidator.validateTransferId(post.syncId).isValid) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot post requires a valid syncId.")
            }
        } else if (post.syncId != null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Live notification post must not specify syncId.")
        }

        if (!ProtocolValidator.isValidSha256Hex(post.contentHash)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid notification contentHash format.")
        }
        val expectedHash = computeCanonicalContentHash(
            notificationKey = post.notificationKey,
            packageName = post.packageName,
            appName = post.appName,
            title = post.title,
            text = post.text,
            subText = post.subText,
            postedAtUtc = postedAt,
            canDismiss = post.canDismiss
        )
        if (!post.contentHash.equals(expectedHash, ignoreCase = true)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Notification contentHash mismatch.")
        }
        return ValidationResult.ok()
    }

    fun validateRemove(remove: NotificationRemovePayload?, serializedEnvelopeBytes: Int? = null): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (remove == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Notification remove payload is required.")
        }
        if (remove.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        if (remove.reason !in allowedRemoveReasons) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid notification removal reason.")
        }
        if (remove.notificationKeys.isEmpty() || remove.notificationKeys.size > NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "notificationKeys must contain 1..${NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE} entries."
            )
        }
        val seen = HashSet<String>(remove.notificationKeys.size)
        for (key in remove.notificationKeys) {
            val keyCheck = validateNotificationKey(key)
            if (!keyCheck.isValid) return keyCheck
            if (!seen.add(key)) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Duplicate notificationKey in notification.remove.")
            }
        }
        return ValidationResult.ok()
    }

    fun validateSync(sync: NotificationSyncPayload?, serializedEnvelopeBytes: Int? = null): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (sync == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Notification sync payload is required.")
        }
        if (sync.action == NotificationSyncActions.REQUEST_SNAPSHOT ||
            sync.action == NotificationSyncActions.REQUEST_ENABLE
        ) {
            return ValidationResult.ok()
        }
        if (sync.action != NotificationSyncActions.SNAPSHOT) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported notification.sync action.")
        }
        val seq = sync.sequenceNumber ?: return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot sync requires sequenceNumber >= 1.")
        if (seq < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot sync requires sequenceNumber >= 1.")
        }
        if (!ProtocolValidator.validateTransferId(sync.syncId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot sync requires a valid syncId.")
        }

        return when (sync.stage) {
            NotificationSyncStages.BEGIN -> {
                val totalKeys = sync.totalSnapshotKeys
                    ?: return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "totalSnapshotKeys is required in snapshot begin.")
                if (totalKeys !in 0..NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE) {
                    return ValidationResult.fail(
                        ProtocolErrorCodes.INVALID_ENVELOPE,
                        "totalSnapshotKeys must be 0..${NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE}."
                    )
                }
                if (sync.expectedItemCount != totalKeys) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "expectedItemCount must equal totalSnapshotKeys in snapshot begin.")
                }
                val totalChunks = sync.totalManifestChunks
                    ?: return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "totalManifestChunks is required in snapshot begin.")
                if (totalKeys == 0) {
                    if (totalChunks != 0) {
                        return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Empty snapshot must declare totalManifestChunks = 0.")
                    }
                } else if (totalChunks !in 1..totalKeys) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid totalManifestChunks for non-empty snapshot.")
                }
                ValidationResult.ok()
            }

            NotificationSyncStages.MANIFEST_CHUNK -> {
                val totalChunks = sync.totalManifestChunks ?: 0
                val chunkIdx = sync.chunkIndex ?: -1
                if (totalChunks !in 1..NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE ||
                    chunkIdx !in 0 until totalChunks
                ) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid manifest chunk index or count.")
                }
                val keys = sync.snapshotKeys
                if (keys.isNullOrEmpty() || keys.size > NotificationProtocolBounds.MAX_MANIFEST_CHUNK_KEYS) {
                    return ValidationResult.fail(
                        ProtocolErrorCodes.INVALID_ENVELOPE,
                        "snapshotKeys must contain 1..${NotificationProtocolBounds.MAX_MANIFEST_CHUNK_KEYS} entries."
                    )
                }
                val seen = HashSet<String>(keys.size)
                for (key in keys) {
                    val keyCheck = validateNotificationKey(key)
                    if (!keyCheck.isValid) return keyCheck
                    if (!seen.add(key)) {
                        return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Duplicate notificationKey in manifest_chunk.")
                    }
                }
                ValidationResult.ok()
            }

            NotificationSyncStages.END -> {
                if (sync.complete != true) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot end requires complete = true.")
                }
                val totalKeys = sync.totalSnapshotKeys
                if (totalKeys == null ||
                    totalKeys !in 0..NotificationProtocolBounds.MAX_MANAGED_NOTIFICATIONS_PER_DEVICE ||
                    sync.expectedItemCount != totalKeys ||
                    sync.sentItemCount != totalKeys
                ) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot end counts are inconsistent.")
                }
                val endChunks = sync.totalManifestChunks
                if (endChunks != null) {
                    if (totalKeys == 0 && endChunks != 0) {
                        return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Empty snapshot end cannot declare non-zero totalManifestChunks.")
                    }
                    if (totalKeys > 0 && endChunks !in 1..totalKeys) {
                        return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot end totalManifestChunks out of range.")
                    }
                }
                ValidationResult.ok()
            }

            NotificationSyncStages.ABORT -> {
                if (sync.complete == true) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Snapshot abort cannot declare complete = true.")
                }
                val reason = sync.reason
                if (reason != null && (reason.length > NotificationProtocolBounds.MAX_REASON_LENGTH || containsStrictControlCharacters(reason))) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid snapshot abort reason.")
                }
                ValidationResult.ok()
            }

            else -> ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported notification.sync stage.")
        }
    }

    fun validateDismiss(
        dismiss: NotificationDismissPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult = validateSingleKeyAction(dismiss, envelopeId, serializedEnvelopeBytes, MessageTypes.NOTIFICATION_DISMISS)

    fun validateMarkRead(
        markRead: NotificationDismissPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult = validateSingleKeyAction(markRead, envelopeId, serializedEnvelopeBytes, MessageTypes.NOTIFICATION_MARK_READ)

    private fun validateSingleKeyAction(
        payload: NotificationDismissPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int?,
        messageTypeLabel: String
    ): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "$messageTypeLabel requires valid envelope id.")
        }
        return if (payload == null) {
            ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Payload for $messageTypeLabel is required.")
        } else {
            validateNotificationKey(payload.notificationKey)
        }
    }

    fun validateDismissAll(
        dismissAll: NotificationDismissAllPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "notification.dismiss_all requires valid envelope id.")
        }
        val keys = dismissAll?.notificationKeys
        if (keys.isNullOrEmpty() || keys.size > NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "notificationKeys must contain 1..${NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE} entries."
            )
        }
        val seen = HashSet<String>(keys.size)
        for (key in keys) {
            val keyCheck = validateNotificationKey(key)
            if (!keyCheck.isValid) return keyCheck
            if (!seen.add(key)) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Duplicate notificationKey in notification.dismiss_all.")
            }
        }
        return ValidationResult.ok()
    }

    fun validateDismissAck(
        ack: NotificationDismissAckPayload?,
        replyTo: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult = validateKeyActionAck(ack, replyTo, serializedEnvelopeBytes, MessageTypes.NOTIFICATION_DISMISS_ACK)

    fun validateMarkReadAck(
        ack: NotificationDismissAckPayload?,
        replyTo: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult = validateKeyActionAck(ack, replyTo, serializedEnvelopeBytes, MessageTypes.NOTIFICATION_MARK_READ_ACK)

    private fun validateKeyActionAck(
        ack: NotificationDismissAckPayload?,
        replyTo: String?,
        serializedEnvelopeBytes: Int?,
        ackTypeLabel: String
    ): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (!ProtocolValidator.validateTransferId(replyTo).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "$ackTypeLabel requires envelope replyTo.")
        }
        if (ack == null || ack.results.isEmpty() || ack.results.size > NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "$ackTypeLabel results must contain 1..${NotificationProtocolBounds.MAX_DISMISS_BATCH_SIZE} entries."
            )
        }
        if (ack.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        val seen = HashSet<String>(ack.results.size)
        for (item in ack.results) {
            val keyCheck = validateNotificationKey(item.notificationKey)
            if (!keyCheck.isValid) return keyCheck
            if (!seen.add(item.notificationKey)) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Duplicate notificationKey in $ackTypeLabel.")
            }
            if (item.status !in allowedDismissAckStatuses) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid ack status '${item.status}'.")
            }
            val reason = item.reason
            if (reason != null && (reason.length > NotificationProtocolBounds.MAX_REASON_LENGTH || containsStrictControlCharacters(reason))) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid ack reason.")
            }
        }
        return ValidationResult.ok()
    }

    fun validateReply(
        reply: NotificationReplyPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "notification.reply requires valid envelope id.")
        }
        if (reply == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Payload for notification.reply is required.")
        }
        val keyCheck = validateNotificationKey(reply.notificationKey)
        if (!keyCheck.isValid) return keyCheck
        if (reply.replyText.isBlank() ||
            reply.replyText.length > NotificationProtocolBounds.MAX_REPLY_TEXT_LENGTH ||
            reply.replyText.toByteArray(Charsets.UTF_8).size > NotificationProtocolBounds.MAX_REPLY_TEXT_UTF8_BYTES ||
            containsDisallowedTextControlCharacters(reply.replyText)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid replyText.")
        }
        return ValidationResult.ok()
    }

    fun validateReplyAck(
        ack: NotificationReplyAckPayload?,
        replyTo: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck
        if (!ProtocolValidator.validateTransferId(replyTo).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "notification.reply.ack requires envelope replyTo.")
        }
        if (ack == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Payload for notification.reply.ack is required.")
        }
        val keyCheck = validateNotificationKey(ack.notificationKey)
        if (!keyCheck.isValid) return keyCheck
        if (ack.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }
        if (ack.status !in allowedReplyAckStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid reply ack status '${ack.status}'.")
        }
        val reason = ack.reason
        if (reason != null && (reason.length > NotificationProtocolBounds.MAX_REASON_LENGTH || containsStrictControlCharacters(reason))) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid reply ack reason.")
        }
        return ValidationResult.ok()
    }
}
