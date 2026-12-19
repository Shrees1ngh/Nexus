package com.nexus.android.protocol

import kotlinx.serialization.Serializable
import java.time.Instant

data class CallsPeer(
    val id: String,
    val session: Long,
    val supported: Boolean
)

object CallsProtocolBounds {
    const val MAX_ENVELOPE_BYTES = 16 * 1024
    const val SAFE_CHUNK_BUDGET_BYTES = 15 * 1024
    const val MAX_RECENT_ITEMS = 100
    const val MAX_CONTACT_ITEMS = 400
    const val MAX_CHUNK_SIZE_RECENTS = 20
    const val MAX_CHUNK_SIZE_CONTACTS = 25
    const val MAX_CHUNKS_PER_SYNC = 32
    const val MAX_PHONE_NUMBER_LENGTH = 40
    const val MAX_DISPLAY_NAME_LENGTH = 128
    const val MAX_ID_LENGTH = 128
    const val MAX_DETAIL_LENGTH = 180
}

object CallsSnapshotKinds {
    const val RECENTS = "recents"
    const val CONTACTS = "contacts"
}

object CallEntryTypes {
    const val INCOMING = "incoming"
    const val OUTGOING = "outgoing"
    const val MISSED = "missed"
    const val REJECTED = "rejected"
    const val BLOCKED = "blocked"
    const val VOICEMAIL = "voicemail"
    const val UNKNOWN = "unknown"
}

object CallsLiveStates {
    const val IDLE = "idle"
    const val RINGING = "ringing"
    const val OFFHOOK = "offhook"
}

object CallsActions {
    const val DIAL = "dial"
    const val OPEN_SMS = "open_sms"
    const val ANSWER = "answer"
    const val END = "end"
    const val REFRESH = "refresh"
}

object CallsProviders {
    const val SIM = "sim"
    const val WHATSAPP = "whatsapp"
}

object CallsAckStatuses {
    const val EXECUTED = "executed"
    const val DIALER_OPENED = "dialer_opened"
    const val DISABLED = "disabled"
    const val PERMISSION_REQUIRED = "permission_required"
    const val INVALID_PARAMETER = "invalid_parameter"
    const val UNSUPPORTED = "unsupported"
    const val FAILED = "failed"
}

@Serializable
data class CallEntryDto(
    val id: String,
    val number: String,
    val displayName: String,
    val callType: String,
    val timestampUtc: String,
    val durationSeconds: Long
)

@Serializable
data class ContactEntryDto(
    val id: String,
    val displayName: String,
    val number: String,
    val numberType: String
)

@Serializable
data class CallSimAccountDto(
    val id: String,
    val label: String,
    val carrierName: String,
    val slotIndex: Int
)

@Serializable
data class CallsStatusPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val enabledForHost: Boolean,
    val hasCallLogPermission: Boolean,
    val hasContactsPermission: Boolean,
    val hasCallPhonePermission: Boolean,
    val hasPhoneStatePermission: Boolean,
    val hasAnswerCallsPermission: Boolean,
    val hasTelephony: Boolean,
    val reason: String = "session_start",
    val simAccounts: List<CallSimAccountDto>? = null,
    val hasWhatsApp: Boolean = false,
    val hasBluetoothConnectPermission: Boolean = false,
    val hasCallScreeningRole: Boolean = false,
    val bluetoothDeviceName: String? = null
)

@Serializable
data class CallsSnapshotPayload(
    val sequenceNumber: Long,
    val syncId: String,
    val kind: String,
    val chunkIndex: Int,
    val totalChunks: Int,
    val totalItems: Int,
    val recents: List<CallEntryDto>? = null,
    val contacts: List<ContactEntryDto>? = null
)

@Serializable
data class CallsLiveStatePayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val callState: String,
    val phoneNumber: String? = null,
    val displayName: String? = null,
    val startedAtUtc: String? = null,
    val canAnswer: Boolean = false,
    val canEnd: Boolean = false
)

@Serializable
data class CallsCommandPayload(
    val commandId: String,
    val action: String,
    val phoneNumber: String? = null,
    val provider: String? = null,
    val simId: String? = null
)

@Serializable
data class CallsCommandAckPayload(
    val commandId: String,
    val action: String,
    val status: String,
    val detail: String? = null
)

@Serializable
data class CallsRequestPayload(
    val reason: String = "manual_refresh"
)

object CallsProtocolValidator {
    private val allowedKinds = setOf(CallsSnapshotKinds.RECENTS, CallsSnapshotKinds.CONTACTS)
    private val allowedCallTypes = setOf(
        CallEntryTypes.INCOMING, CallEntryTypes.OUTGOING, CallEntryTypes.MISSED,
        CallEntryTypes.REJECTED, CallEntryTypes.BLOCKED, CallEntryTypes.VOICEMAIL,
        CallEntryTypes.UNKNOWN
    )
    private val allowedLiveStates = setOf(
        CallsLiveStates.IDLE, CallsLiveStates.RINGING, CallsLiveStates.OFFHOOK
    )
    private val allowedActions = setOf(
        CallsActions.DIAL, CallsActions.OPEN_SMS, CallsActions.ANSWER, CallsActions.END, CallsActions.REFRESH
    )
    private val allowedProviders = setOf(CallsProviders.SIM, CallsProviders.WHATSAPP)
    private val allowedAckStatuses = setOf(
        CallsAckStatuses.EXECUTED, CallsAckStatuses.DIALER_OPENED, CallsAckStatuses.DISABLED,
        CallsAckStatuses.PERMISSION_REQUIRED, CallsAckStatuses.INVALID_PARAMETER,
        CallsAckStatuses.UNSUPPORTED, CallsAckStatuses.FAILED
    )

    fun sanitizeDialableNumber(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        val sb = StringBuilder(raw.length)
        var hasDialableDigit = false
        for (ch in raw.trim()) {
            when (ch) {
                in '0'..'9', '*', '#' -> {
                    sb.append(ch)
                    hasDialableDigit = true
                }
                '+', '-', ' ', '(', ')' -> sb.append(ch)
                else -> return null
            }
        }
        val result = sb.toString().trim()
        if (!hasDialableDigit || result.isEmpty() || result.length > CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH) {
            return null
        }
        return result
    }

    fun validateCommand(payload: CallsCommandPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Calls command exceeds 16 KB.")
        }
        if (payload == null ||
            payload.commandId.isBlank() ||
            payload.commandId.length > CallsProtocolBounds.MAX_ID_LENGTH ||
            payload.action !in allowedActions
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid calls command payload.")
        }
        if ((payload.action == CallsActions.DIAL || payload.action == CallsActions.OPEN_SMS) &&
            sanitizeDialableNumber(payload.phoneNumber) == null
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Enter a valid phone number.")
        }
        if (payload.provider != null && payload.provider !in allowedProviders) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported call provider.")
        }
        if (payload.simId != null && payload.simId.length > CallsProtocolBounds.MAX_ID_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid SIM identifier.")
        }
        return ValidationResult.ok()
    }

    fun validateRequest(payload: CallsRequestPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Calls request exceeds 16 KB.")
        }
        if (payload == null || payload.reason.isBlank() || payload.reason.length > 64) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid calls request payload.")
        }
        return ValidationResult.ok()
    }

    fun validateSnapshot(payload: CallsSnapshotPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Calls snapshot exceeds 16 KB.")
        }
        if (payload == null ||
            payload.sequenceNumber < 1L ||
            payload.syncId.isBlank() ||
            payload.syncId.length > CallsProtocolBounds.MAX_ID_LENGTH ||
            payload.kind !in allowedKinds ||
            payload.totalChunks < 1 ||
            payload.totalChunks > CallsProtocolBounds.MAX_CHUNKS_PER_SYNC ||
            payload.chunkIndex !in 0 until payload.totalChunks ||
            payload.totalItems < 0
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid calls snapshot envelope metadata.")
        }
        if (payload.kind == CallsSnapshotKinds.RECENTS) {
            if (payload.totalItems > CallsProtocolBounds.MAX_RECENT_ITEMS) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Too many recent calls.")
            }
            val list = payload.recents.orEmpty()
            if (list.size > CallsProtocolBounds.MAX_CHUNK_SIZE_RECENTS) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Recents chunk exceeds limit.")
            }
            for (item in list) {
                if (item.id.isBlank() || item.id.length > CallsProtocolBounds.MAX_ID_LENGTH ||
                    item.number.length > CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH ||
                    item.displayName.length > CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH ||
                    item.callType !in allowedCallTypes ||
                    item.durationSeconds < 0L ||
                    runCatching { Instant.parse(item.timestampUtc) }.isFailure
                ) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid recent call entry.")
                }
            }
        } else {
            if (payload.totalItems > CallsProtocolBounds.MAX_CONTACT_ITEMS) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Too many contacts.")
            }
            val list = payload.contacts.orEmpty()
            if (list.size > CallsProtocolBounds.MAX_CHUNK_SIZE_CONTACTS) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Contacts chunk exceeds limit.")
            }
            for (item in list) {
                if (item.id.isBlank() || item.id.length > CallsProtocolBounds.MAX_ID_LENGTH ||
                    item.number.isBlank() || item.number.length > CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH ||
                    item.displayName.length > CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH
                ) {
                    return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid contact entry.")
                }
            }
        }
        return ValidationResult.ok()
    }

    fun validateStatus(payload: CallsStatusPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Calls status exceeds 16 KB.")
        }
        if (payload == null || payload.sequenceNumber < 1L ||
            runCatching { Instant.parse(payload.capturedAtUtc) }.isFailure
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid calls status payload.")
        }
        return ValidationResult.ok()
    }

    fun validateLiveState(payload: CallsLiveStatePayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Calls live state exceeds 16 KB.")
        }
        if (payload == null || payload.sequenceNumber < 1L ||
            payload.callState !in allowedLiveStates ||
            (payload.phoneNumber != null && payload.phoneNumber.length > CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH) ||
            (payload.displayName != null && payload.displayName.length > CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH) ||
            runCatching { Instant.parse(payload.capturedAtUtc) }.isFailure ||
            (payload.startedAtUtc != null && runCatching { Instant.parse(payload.startedAtUtc) }.isFailure)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid calls live state payload.")
        }
        return ValidationResult.ok()
    }

    fun validateCommandAck(payload: CallsCommandAckPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > CallsProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "Calls ack exceeds 16 KB.")
        }
        if (payload == null ||
            payload.commandId.isBlank() ||
            payload.action !in allowedActions ||
            payload.status !in allowedAckStatuses ||
            (payload.detail != null && payload.detail.length > CallsProtocolBounds.MAX_DETAIL_LENGTH)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid calls command ack payload.")
        }
        return ValidationResult.ok()
    }
}
