package com.nexus.android.protocol

import kotlinx.serialization.Serializable
import java.time.Instant
import kotlin.math.abs

data class PcRemotePeer(
    val id: String,
    val session: Long,
    val supported: Boolean
)

object PcRemoteProtocolBounds {
    const val MAX_ENVELOPE_BYTES = 16 * 1024
    const val MAX_POINTER_DELTA = 2000
    const val MAX_SCROLL_DELTA = 1000
    const val MAX_TEXT_LENGTH = 256
    const val MAX_DETAIL_LENGTH = 160
    const val MAX_HOST_NAME_LENGTH = 128
    const val MAX_ID_LENGTH = 128
}

object PcRemoteActions {
    const val POINTER_MOVE = "pointer_move"
    const val POINTER_CLICK = "pointer_click"
    const val POINTER_DOWN = "pointer_down"
    const val POINTER_UP = "pointer_up"
    const val POINTER_SCROLL = "pointer_scroll"
    const val TYPE_TEXT = "type_text"
    const val KEY_TAP = "key_tap"
    const val PRESENTATION = "presentation"
    const val SET_VOLUME = "set_volume"
    const val TOGGLE_MUTE = "toggle_mute"
    const val LOCK_PC = "lock_pc"
    const val FIND_PC = "find_pc"
    const val RING_PC = "ring_pc"
    const val STOP_RING_PC = "stop_ring_pc"
    const val SLEEP_PC = "sleep_pc"
    const val HIBERNATE_PC = "hibernate_pc"
    const val RESTART_PC = "restart_pc"
    const val SHUTDOWN_PC = "shutdown_pc"
}

object PcRemoteButtons {
    const val LEFT = "left"
    const val RIGHT = "right"
    const val MIDDLE = "middle"
}

object PcRemotePresentationCommands {
    const val START_CURRENT = "start_current"
    const val START_BEGINNING = "start_beginning"
    const val NEXT = "next"
    const val PREVIOUS = "previous"
    const val BLACK_SCREEN = "black_screen"
    const val EXIT = "exit"
}

object PcRemoteAckStatuses {
    const val EXECUTED = "executed"
    const val DISABLED = "disabled"
    const val RATE_LIMITED = "rate_limited"
    const val CONFIRMATION_REQUIRED = "confirmation_required"
    const val UNSUPPORTED = "unsupported"
    const val INVALID_PARAMETER = "invalid_parameter"
    const val FAILED = "failed"
}

@Serializable
data class PcRemoteStatusPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val enabledForDevice: Boolean,
    val reason: String = "session_start"
)

@Serializable
data class PcRemoteStatePayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val volumePercent: Int,
    val isMuted: Boolean,
    val canControlInput: Boolean,
    val hostName: String,
    val allowPowerActions: Boolean = true,
    val isRinging: Boolean = false,
    val canHibernate: Boolean = false,
    val endpointHint: String? = null
)

@Serializable
data class PcRemoteCommandPayload(
    val sessionId: String,
    val action: String,
    val dx: Int = 0,
    val dy: Int = 0,
    val button: String? = null,
    val doubleClick: Boolean = false,
    val text: String? = null,
    val key: String? = null,
    val percent: Int? = null,
    val confirmed: Boolean = false
)

@Serializable
data class PcRemoteCommandAckPayload(
    val sessionId: String,
    val action: String,
    val status: String,
    val volumePercent: Int? = null,
    val isMuted: Boolean? = null,
    val detail: String? = null
)

@Serializable
data class PcRemoteRequestPayload(
    val sessionId: String,
    val reason: String = "manual_refresh"
)

object PcRemoteProtocolValidator {
    val allowedKeys = setOf(
        "enter", "backspace", "tab", "escape", "space",
        "up", "down", "left", "right", "home", "end",
        "page_up", "page_down", "f5", "b",
        "media_play_pause", "media_next", "media_prev", "media_stop",
        "volume_up", "volume_down", "volume_mute"
    )

    private val allowedButtons = setOf(PcRemoteButtons.LEFT, PcRemoteButtons.RIGHT, PcRemoteButtons.MIDDLE)
    private val allowedPresentation = setOf(
        PcRemotePresentationCommands.START_CURRENT,
        PcRemotePresentationCommands.START_BEGINNING,
        PcRemotePresentationCommands.NEXT,
        PcRemotePresentationCommands.PREVIOUS,
        PcRemotePresentationCommands.BLACK_SCREEN,
        PcRemotePresentationCommands.EXIT
    )
    private val allowedAckStatuses = setOf(
        PcRemoteAckStatuses.EXECUTED,
        PcRemoteAckStatuses.DISABLED,
        PcRemoteAckStatuses.RATE_LIMITED,
        PcRemoteAckStatuses.CONFIRMATION_REQUIRED,
        PcRemoteAckStatuses.UNSUPPORTED,
        PcRemoteAckStatuses.INVALID_PARAMETER,
        PcRemoteAckStatuses.FAILED
    )

    fun validateCommand(payload: PcRemoteCommandPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "PC remote command exceeds 16 KB.")
        }
        if (payload == null || payload.sessionId.isBlank() || payload.sessionId.length > PcRemoteProtocolBounds.MAX_ID_LENGTH) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "PC remote command requires valid sessionId.")
        }
        return when (payload.action) {
            PcRemoteActions.POINTER_MOVE -> {
                if (abs(payload.dx) > PcRemoteProtocolBounds.MAX_POINTER_DELTA ||
                    abs(payload.dy) > PcRemoteProtocolBounds.MAX_POINTER_DELTA
                ) {
                    ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Pointer delta out of range.")
                } else ValidationResult.ok()
            }
            PcRemoteActions.POINTER_CLICK, PcRemoteActions.POINTER_DOWN, PcRemoteActions.POINTER_UP -> {
                val btn = payload.button ?: PcRemoteButtons.LEFT
                if (btn !in allowedButtons) ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid mouse button.")
                else ValidationResult.ok()
            }
            PcRemoteActions.POINTER_SCROLL -> {
                if (abs(payload.dx) > PcRemoteProtocolBounds.MAX_SCROLL_DELTA ||
                    abs(payload.dy) > PcRemoteProtocolBounds.MAX_SCROLL_DELTA
                ) {
                    ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Scroll delta out of range.")
                } else ValidationResult.ok()
            }
            PcRemoteActions.TYPE_TEXT -> {
                if (payload.text.isNullOrEmpty() || payload.text.length > PcRemoteProtocolBounds.MAX_TEXT_LENGTH) {
                    ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Text must be 1..256 characters.")
                } else ValidationResult.ok()
            }
            PcRemoteActions.KEY_TAP -> {
                if (payload.key == null || payload.key !in allowedKeys) {
                    ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Key is not in the permitted remote key whitelist.")
                } else ValidationResult.ok()
            }
            PcRemoteActions.PRESENTATION -> {
                if (payload.text == null || payload.text !in allowedPresentation) {
                    ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid presentation command.")
                } else ValidationResult.ok()
            }
            PcRemoteActions.SET_VOLUME -> {
                val pct = payload.percent
                if (pct == null || pct !in 0..100) {
                    ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Volume percent must be 0..100.")
                } else ValidationResult.ok()
            }
            PcRemoteActions.TOGGLE_MUTE,
            PcRemoteActions.LOCK_PC,
            PcRemoteActions.FIND_PC,
            PcRemoteActions.RING_PC,
            PcRemoteActions.STOP_RING_PC,
            PcRemoteActions.SLEEP_PC,
            PcRemoteActions.HIBERNATE_PC,
            PcRemoteActions.RESTART_PC,
            PcRemoteActions.SHUTDOWN_PC -> ValidationResult.ok()
            else -> ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported PC remote action.")
        }
    }

    fun validateStatus(payload: PcRemoteStatusPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "PC remote status exceeds 16 KB.")
        }
        if (payload == null || payload.sequenceNumber < 1L || runCatching { Instant.parse(payload.capturedAtUtc) }.isFailure) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid PC remote status payload.")
        }
        return ValidationResult.ok()
    }

    fun validateState(payload: PcRemoteStatePayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "PC remote state exceeds 16 KB.")
        }
        if (payload == null || payload.sequenceNumber < 1L ||
            payload.volumePercent !in 0..100 ||
            payload.hostName.isBlank() || payload.hostName.length > PcRemoteProtocolBounds.MAX_HOST_NAME_LENGTH ||
            (payload.endpointHint != null && payload.endpointHint.length > PcRemoteProtocolBounds.MAX_HOST_NAME_LENGTH) ||
            runCatching { Instant.parse(payload.capturedAtUtc) }.isFailure
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid PC remote state payload.")
        }
        return ValidationResult.ok()
    }

    fun validateCommandAck(payload: PcRemoteCommandAckPayload?, serializedEnvelopeBytes: Int = 0): ValidationResult {
        if (serializedEnvelopeBytes > PcRemoteProtocolBounds.MAX_ENVELOPE_BYTES) {
            return ValidationResult.fail(ProtocolErrorCodes.PAYLOAD_TOO_LARGE, "PC remote ack exceeds 16 KB.")
        }
        if (payload == null || payload.sessionId.isBlank() || payload.status !in allowedAckStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid PC remote ack payload.")
        }
        return ValidationResult.ok()
    }
}
