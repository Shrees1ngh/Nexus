package com.nexus.android.protocol

import java.time.Instant

data class ValidationResult(
    val isValid: Boolean,
    val errorCode: String? = null,
    val errorMessage: String? = null
) {
    companion object {
        fun ok() = ValidationResult(true)
        fun fail(code: String, message: String) = ValidationResult(false, code, message)
    }
}

data class VersionRange(val protocolVersion: Int, val minProtocolVersion: Int) {
    val isValid: Boolean
        get() = minProtocolVersion >= 1 && protocolVersion >= minProtocolVersion
}

data class NegotiationResult(
    val isCompatible: Boolean,
    val selectedVersion: Int? = null,
    val errorCode: String? = null,
    val errorMessage: String? = null
)

object ProtocolNegotiator {
    const val CURRENT_PROTOCOL_VERSION = 1
    const val CURRENT_MIN_PROTOCOL_VERSION = 1

    fun negotiate(local: VersionRange, remote: VersionRange): NegotiationResult {
        if (!local.isValid || !remote.isValid) {
            return NegotiationResult(
                isCompatible = false,
                errorCode = ProtocolErrorCodes.INCOMPATIBLE_VERSION,
                errorMessage = "Invalid protocolVersion / minProtocolVersion range."
            )
        }

        val selected = minOf(local.protocolVersion, remote.protocolVersion)
        if (selected < local.minProtocolVersion || selected < remote.minProtocolVersion) {
            return NegotiationResult(
                isCompatible = false,
                errorCode = ProtocolErrorCodes.INCOMPATIBLE_VERSION,
                errorMessage = "Incompatible protocol versions (local=${local.minProtocolVersion}..${local.protocolVersion}, remote=${remote.minProtocolVersion}..${remote.protocolVersion})."
            )
        }

        return NegotiationResult(isCompatible = true, selectedVersion = selected)
    }
}

object ProtocolValidator {
    const val MAX_TYPE_LENGTH = 64
    const val MAX_ID_LENGTH = 64
    const val MAX_DEVICE_ID_LENGTH = 128
    const val MAX_DEVICE_NAME_LENGTH = 64
    const val MAX_DEVICE_KIND_LENGTH = 32
    const val MAX_CHAT_TEXT_LENGTH = 2000
    const val MAX_INCOMING_ENVELOPE_BYTES = 16 * 1024
    const val MAX_CAPABILITIES_COUNT = 64
    const val MAX_CAPABILITY_NAME_LENGTH = 64
    const val MAX_CLIPBOARD_TEXT_LENGTH = 8 * 1024
    const val MAX_CLIPBOARD_UTF8_BYTES = 12 * 1024

    fun containsControlCharacters(value: String?): Boolean =
        !value.isNullOrEmpty() && value.any { it.isISOControl() }

    fun isValidSha256Hex(hex: String?): Boolean {
        if (hex == null || hex.length != 64) return false
        return hex.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' }
    }

    fun validateTransferId(transferId: String?): ValidationResult {
        if (transferId.isNullOrBlank() || transferId.length > MAX_ID_LENGTH || containsControlCharacters(transferId)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid transferId.")
        }
        return ValidationResult.ok()
    }

    fun validateFileOffer(offer: FileOfferPayload?): ValidationResult {
        if (offer == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "File offer payload is required.")
        }
        val idCheck = validateTransferId(offer.transferId)
        if (!idCheck.isValid) return idCheck
        if (offer.fileName.isBlank() || offer.fileName.length > 255 || containsControlCharacters(offer.fileName)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid file name.")
        }
        if (offer.fileSizeBytes < 0L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "File size cannot be negative.")
        }
        if (offer.isDirectory && offer.fileSizeBytes != 0L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Directory offer must have zero byte size.")
        }
        if (offer.relativePath != null && FileNameSanitizer.sanitizeRelativePath(offer.relativePath) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid or unsafe relative path.")
        }
        if (offer.resumeFromOffset != null && (offer.resumeFromOffset < 0L || offer.resumeFromOffset > offer.fileSizeBytes)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid resume offset.")
        }
        if (offer.sourceFingerprint != null && (offer.sourceFingerprint.length > 128 || containsControlCharacters(offer.sourceFingerprint))) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid source fingerprint.")
        }
        if (offer.sha256Hex != null && !isValidSha256Hex(offer.sha256Hex)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid SHA-256 hex digest.")
        }
        if (offer.clipboardAction != null &&
            offer.clipboardAction != com.nexus.android.protocol.ClipboardTransferActions.CLIPBOARD_IMAGE &&
            offer.clipboardAction != com.nexus.android.protocol.ClipboardTransferActions.CLIPBOARD_FILES
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid clipboardAction.")
        }
        return ValidationResult.ok()
    }

    fun validateFileAccept(accept: FileAcceptPayload?): ValidationResult {
        if (accept == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "File accept payload is required.")
        }
        val idCheck = validateTransferId(accept.transferId)
        if (!idCheck.isValid) return idCheck
        if (accept.resumeOffsetBytes != null && accept.resumeOffsetBytes < 0L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Resume offset cannot be negative.")
        }
        return ValidationResult.ok()
    }

    fun validateFilePause(pause: FilePausePayload?): ValidationResult {
        if (pause == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "File pause payload is required.")
        }
        val idCheck = validateTransferId(pause.transferId)
        if (!idCheck.isValid) return idCheck
        if (pause.reason != null && (pause.reason.length > MAX_TYPE_LENGTH || containsControlCharacters(pause.reason))) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid pause reason.")
        }
        return ValidationResult.ok()
    }

    fun validateFileResume(resume: FileResumePayload?): ValidationResult {
        if (resume == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "File resume payload is required.")
        }
        val idCheck = validateTransferId(resume.transferId)
        if (!idCheck.isValid) return idCheck
        if (resume.expectedOffsetBytes != null && resume.expectedOffsetBytes < 0L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Expected offset cannot be negative.")
        }
        if (resume.sourceFingerprint != null && (resume.sourceFingerprint.length > 128 || containsControlCharacters(resume.sourceFingerprint))) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid source fingerprint.")
        }
        return ValidationResult.ok()
    }

    fun computeUtf8Sha256Hex(text: String): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256").digest(text.toByteArray(Charsets.UTF_8))
        return digest.joinToString("") { "%02x".format(it) }
    }

    fun validateClipboardSync(clipboard: ClipboardSyncPayload?, serializedEnvelopeBytes: Int? = null): ValidationResult {
        if (clipboard == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Clipboard payload is required.")
        }
        if (serializedEnvelopeBytes != null && serializedEnvelopeBytes > 16 * 1024) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Clipboard envelope exceeds 16384 bytes.")
        }
        val idCheck = validateTransferId(clipboard.syncId)
        if (!idCheck.isValid) return idCheck
        if (clipboard.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Clipboard sequenceNumber must be >= 1.")
        }
        if (clipboard.contentType != "text/plain" && clipboard.contentType != "text/html") {
            return ValidationResult.fail(ProtocolErrorCodes.UNSUPPORTED_TYPE, "Unsupported clipboard contentType.")
        }
        if (clipboard.isSensitive) {
            return ValidationResult.fail(ProtocolErrorCodes.FORBIDDEN, "Sensitive clipboard content cannot be synced.")
        }
        if (clipboard.text.isEmpty() || clipboard.text.length > MAX_CLIPBOARD_TEXT_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Clipboard text must be 1..$MAX_CLIPBOARD_TEXT_LENGTH characters.")
        }
        val totalUtf8Bytes = clipboard.text.toByteArray(Charsets.UTF_8).size +
            (clipboard.htmlText?.toByteArray(Charsets.UTF_8)?.size ?: 0)
        if (totalUtf8Bytes > MAX_CLIPBOARD_UTF8_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Clipboard UTF-8 payload exceeds $MAX_CLIPBOARD_UTF8_BYTES bytes.")
        }
        if (clipboard.originDeviceId.isBlank() || clipboard.originDeviceId.length > MAX_DEVICE_ID_LENGTH || containsControlCharacters(clipboard.originDeviceId)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid originDeviceId.")
        }
        if (!isValidSha256Hex(clipboard.contentHash) ||
            !clipboard.contentHash.equals(computeUtf8Sha256Hex(clipboard.text), ignoreCase = true)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Clipboard contentHash mismatch.")
        }
        return ValidationResult.ok()
    }

    fun validateClipboardAck(ack: ClipboardAckPayload?): ValidationResult {
        if (ack == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Clipboard ack payload is required.")
        }
        val idCheck = validateTransferId(ack.syncId)
        if (!idCheck.isValid) return idCheck
        if (ack.status != null) {
            val validStatus = ack.status == com.nexus.android.protocol.ClipboardAckStatuses.APPLIED ||
                ack.status == com.nexus.android.protocol.ClipboardAckStatuses.PENDING_MANUAL_COPY ||
                ack.status == com.nexus.android.protocol.ClipboardAckStatuses.REJECTED ||
                ack.status == com.nexus.android.protocol.ClipboardAckStatuses.UNSUPPORTED
            if (!validStatus) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid clipboard ack status.")
            }
            if (ack.applied != (ack.status == com.nexus.android.protocol.ClipboardAckStatuses.APPLIED)) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Clipboard ack applied flag must match its status.")
            }
        }
        if (ack.reason != null && (ack.reason.length > MAX_TYPE_LENGTH || containsControlCharacters(ack.reason))) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid clipboard ack reason.")
        }
        return ValidationResult.ok()
    }

    fun validateFileComplete(complete: FileCompletePayload?): ValidationResult {
        if (complete == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "File complete payload is required.")
        }
        val idCheck = validateTransferId(complete.transferId)
        if (!idCheck.isValid) return idCheck
        if (complete.bytesTransferred < 0L || !isValidSha256Hex(complete.sha256Hex)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid completion byte count or SHA-256 digest.")
        }
        return ValidationResult.ok()
    }

    fun validateEnvelope(envelope: ProtocolEnvelope?): ValidationResult {
        if (envelope == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Envelope is required.")
        }
        if (envelope.v < 1) {
            return ValidationResult.fail(ProtocolErrorCodes.INCOMPATIBLE_VERSION, "Envelope version 'v' must be >= 1.")
        }
        if (envelope.type.isBlank() || envelope.type.length > MAX_TYPE_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Envelope 'type' must be 1..$MAX_TYPE_LENGTH characters.")
        }
        if (envelope.id.isBlank() || envelope.id.length > MAX_ID_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Envelope 'id' must be 1..$MAX_ID_LENGTH characters.")
        }
        if (envelope.replyTo != null && (envelope.replyTo.isBlank() || envelope.replyTo.length > MAX_ID_LENGTH)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Envelope 'replyTo' must be 1..$MAX_ID_LENGTH characters when provided.")
        }
        val parsedTs = runCatching { Instant.parse(envelope.timestampUtc) }.getOrNull()
        if (parsedTs == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Envelope 'timestampUtc' must be valid ISO-8601 UTC.")
        }
        return ValidationResult.ok()
    }

    fun validateHello(hello: HelloPayload?): ValidationResult {
        if (hello == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Hello payload is required.")
        }
        val range = VersionRange(hello.protocolVersion, hello.minProtocolVersion)
        if (!range.isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INCOMPATIBLE_VERSION, "Invalid protocolVersion / minProtocolVersion range.")
        }
        return validatePeerMetadata(hello.deviceId, hello.deviceName, hello.capabilities)
    }

    fun validateWelcome(welcome: WelcomePayload?): ValidationResult {
        if (welcome == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Welcome payload is required.")
        }
        val range = VersionRange(welcome.protocolVersion, welcome.minProtocolVersion)
        if (!range.isValid || welcome.selectedVersion < welcome.MinOrZero || welcome.selectedVersion > welcome.protocolVersion) {
            return ValidationResult.fail(ProtocolErrorCodes.INCOMPATIBLE_VERSION, "Invalid selectedVersion or version range.")
        }
        return validatePeerMetadata(welcome.deviceId, welcome.deviceName, welcome.capabilities)
    }

    private val WelcomePayload.MinOrZero: Int get() = minProtocolVersion

    private fun validatePeerMetadata(
        deviceId: String?,
        deviceName: String?,
        capabilities: List<String>?
    ): ValidationResult {
        if (deviceId.isNullOrBlank() || deviceId.length > MAX_DEVICE_ID_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "deviceId must be 1..$MAX_DEVICE_ID_LENGTH characters.")
        }
        if (deviceName.isNullOrBlank() || deviceName.length > MAX_DEVICE_NAME_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "deviceName must be 1..$MAX_DEVICE_NAME_LENGTH characters.")
        }
        if (capabilities == null || capabilities.size > MAX_CAPABILITIES_COUNT) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "capabilities must be non-null and <= $MAX_CAPABILITIES_COUNT entries.")
        }
        for (cap in capabilities) {
            if (cap.isBlank() || cap.length > MAX_CAPABILITY_NAME_LENGTH) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Each capability must be 1..$MAX_CAPABILITY_NAME_LENGTH characters.")
            }
        }
        return ValidationResult.ok()
    }

    fun validateSessionDisconnect(payload: SessionDisconnectPayload?): ValidationResult {
        val reason = payload?.reason
        if (reason != null && (reason.length > MAX_TYPE_LENGTH || reason.any { it.isISOControl() })) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid disconnect reason.")
        }
        return ValidationResult.ok()
    }
}
