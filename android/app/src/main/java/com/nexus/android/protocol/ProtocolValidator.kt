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
