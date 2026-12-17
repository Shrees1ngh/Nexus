package com.nexus.android.protocol

import kotlinx.serialization.Serializable
import java.time.Instant

data class FindPhonePeer(
    val id: String,
    val session: Long,
    val supported: Boolean
)

object FindPhoneProtocolBounds {
    const val MAX_ENVELOPE_BYTES = 16 * 1024
    const val MIN_DURATION_SECONDS = 5
    const val MAX_DURATION_SECONDS = 120
    const val MAX_DETAIL_LENGTH = 160
    const val MAX_REASON_LENGTH = 64
    const val MAX_ID_LENGTH = 128
}

object FindPhoneActions {
    const val RING = "ring"
    const val STOP = "stop"
}

object FindPhoneStates {
    const val IDLE = "idle"
    const val RINGING = "ringing"
    const val DISABLED = "disabled"
}

object FindPhoneAckStatuses {
    const val EXECUTED = "executed"
    const val ALREADY_ACTIVE = "already_active"
    const val DISABLED = "disabled"
    const val UNSUPPORTED = "unsupported"
    const val RATE_LIMITED = "rate_limited"
    const val INVALID_PARAMETER = "invalid_parameter"
    const val FAILED = "failed"
}

@Serializable
data class FindPhoneCommandPayload(
    val sessionId: String,
    val action: String,
    val durationSeconds: Int = 60,
    val flashTorch: Boolean = false,
    val commandId: String? = null
)

@Serializable
data class FindPhoneCommandAckPayload(
    val sessionId: String,
    val commandId: String? = null,
    val action: String,
    val status: String,
    val isRinging: Boolean,
    val detail: String? = null
)

@Serializable
data class FindPhoneStatusPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val state: String,
    val enabledForHost: Boolean,
    val remainingSeconds: Int = 0,
    val reason: String? = null
)

object FindPhoneProtocolValidator {
    private val allowedActions = setOf(FindPhoneActions.RING, FindPhoneActions.STOP)
    private val allowedStates = setOf(FindPhoneStates.IDLE, FindPhoneStates.RINGING, FindPhoneStates.DISABLED)
    private val allowedAckStatuses = setOf(
        FindPhoneAckStatuses.EXECUTED,
        FindPhoneAckStatuses.ALREADY_ACTIVE,
        FindPhoneAckStatuses.DISABLED,
        FindPhoneAckStatuses.UNSUPPORTED,
        FindPhoneAckStatuses.RATE_LIMITED,
        FindPhoneAckStatuses.INVALID_PARAMETER,
        FindPhoneAckStatuses.FAILED
    )

    fun validateCommand(payload: FindPhoneCommandPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > FindPhoneProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Find phone command envelope exceeds 16 KB.")
        }
        if (payload == null || payload.sessionId.isBlank() || payload.sessionId.length > FindPhoneProtocolBounds.MAX_ID_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Find phone command requires valid sessionId.")
        }
        if (payload.action !in allowedActions) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported find phone action.")
        }
        if (payload.durationSeconds !in FindPhoneProtocolBounds.MIN_DURATION_SECONDS..FindPhoneProtocolBounds.MAX_DURATION_SECONDS) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Find phone durationSeconds must be between 5 and 120.")
        }
        if (payload.commandId != null && payload.commandId.length > FindPhoneProtocolBounds.MAX_ID_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Find phone commandId exceeds length limit.")
        }
        return ValidationResult.ok()
    }

    fun validateCommandAck(payload: FindPhoneCommandAckPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > FindPhoneProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Find phone ack envelope exceeds 16 KB.")
        }
        if (payload == null || payload.sessionId.isBlank() || payload.sessionId.length > FindPhoneProtocolBounds.MAX_ID_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Find phone ack requires valid sessionId.")
        }
        if (payload.action !in allowedActions || payload.status !in allowedAckStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported find phone ack action or status.")
        }
        if (payload.detail != null && payload.detail.length > FindPhoneProtocolBounds.MAX_DETAIL_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Find phone ack detail exceeds limit.")
        }
        return ValidationResult.ok()
    }

    fun validateStatus(payload: FindPhoneStatusPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > FindPhoneProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Find phone status exceeds 16 KB.")
        }
        if (payload == null || payload.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Find phone status sequenceNumber must be >= 1.")
        }
        if (runCatching { Instant.parse(payload.capturedAtUtc) }.isFailure) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Find phone status capturedAtUtc must be valid ISO-8601.")
        }
        if (payload.state !in allowedStates) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported find phone state.")
        }
        if (payload.remainingSeconds !in 0..FindPhoneProtocolBounds.MAX_DURATION_SECONDS) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid remainingSeconds value.")
        }
        if (payload.reason != null && payload.reason.length > FindPhoneProtocolBounds.MAX_REASON_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Reason exceeds limit.")
        }
        return ValidationResult.ok()
    }
}
