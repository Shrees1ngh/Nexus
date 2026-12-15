package com.nexus.android.protocol

import kotlinx.serialization.Serializable

object DeviceControlsProtocolBounds {
    const val MAX_ENVELOPE_BYTES = 16 * 1024
    const val MAX_REASON_LENGTH = 64
    const val MAX_DETAIL_LENGTH = 160
    const val MIN_PERCENT = 0
    const val MAX_PERCENT = 100
    const val MAX_VOLUME_STEPS = 1000
}

object DeviceControlsSharingStatuses {
    const val ENABLED = "enabled"
    const val DISABLED = "disabled"
}

object DeviceControlsStatusReasons {
    const val SESSION_START = "session_start"
    const val USER_ENABLED = "user_enabled"
    const val USER_DISABLED = "user_disabled"
    const val PERMISSIONS_CHANGED = "permissions_changed"
    const val STATE_CHANGED = "state_changed"
}

object DeviceControlTargets {
    const val MEDIA_VOLUME = "media_volume"
    const val BRIGHTNESS = "brightness"
    const val AUDIO_ROUTE = "audio_route"
    const val DND = "dnd"
    const val TORCH = "torch"
    const val RING_MODE = "ring_mode"
}

object DeviceControlActions {
    const val SET_PERCENT = "set_percent"
    const val SET_BOOL = "set_bool"
    const val TOGGLE = "toggle"
    const val SET_MODE = "set_mode"
    const val CYCLE_RING = "cycle_ring"
}

object DeviceAudioRoutes {
    const val SPEAKER = "speaker"
    const val BLUETOOTH = "bluetooth"
    const val WIRED_HEADSET = "wired_headset"
    const val USB_AUDIO = "usb_audio"
    const val EARPIECE = "earpiece"
    const val DEFAULT_ROUTE = "default"
    const val UNKNOWN = "unknown"
}

object DeviceRingModes {
    const val NORMAL = "normal"
    const val VIBRATE = "vibrate"
    const val SILENT = "silent"
    const val UNKNOWN = "unknown"
}

object DeviceControlAckStatuses {
    const val EXECUTED = "executed"
    const val PERMISSION_DENIED = "permission_denied"
    const val UNSUPPORTED = "unsupported"
    const val BUSY = "busy"
    const val DISABLED = "disabled"
    const val RATE_LIMITED = "rate_limited"
    const val INVALID_PARAMETER = "invalid_parameter"
    const val FAILED = "failed"
}

object DeviceControlsRequestReasons {
    const val MANUAL_REFRESH = "manual_refresh"
    const val USER_ENABLED = "user_enabled"
    const val RECONNECT = "reconnect"
}

@Serializable
data class DeviceControlsStatusPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val status: String,
    val writeSettingsGranted: Boolean,
    val dndAccessGranted: Boolean,
    val reason: String? = null
)

@Serializable
data class DeviceControlsStatePayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val mediaVolume: Int,
    val mediaVolumeMax: Int,
    val mediaMuted: Boolean,
    val brightnessPercent: Int? = null,
    val brightnessAuto: Boolean? = null,
    val brightnessWritable: Boolean,
    val audioRoute: String,
    val inCallRoutingSupported: Boolean,
    val dndEnabled: Boolean,
    val dndAccessGranted: Boolean,
    val torchSupported: Boolean,
    val torchAvailable: Boolean,
    val torchEnabled: Boolean,
    val ringMode: String
)

@Serializable
data class DeviceControlsCommandPayload(
    val target: String,
    val action: String,
    val intValue: Int? = null,
    val boolValue: Boolean? = null,
    val modeValue: String? = null
)

@Serializable
data class DeviceControlsCommandAckPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val target: String,
    val status: String,
    val detail: String? = null
)

@Serializable
data class DeviceControlsRequestPayload(
    val reason: String
)

/**
 * Parity validator for `device.controls.v1` envelopes and closed-enum control contracts.
 */
object DeviceControlsProtocolValidator {

    private val allowedStatuses = setOf(
        DeviceControlsSharingStatuses.ENABLED,
        DeviceControlsSharingStatuses.DISABLED
    )

    private val allowedStatusReasons = setOf(
        DeviceControlsStatusReasons.SESSION_START,
        DeviceControlsStatusReasons.USER_ENABLED,
        DeviceControlsStatusReasons.USER_DISABLED,
        DeviceControlsStatusReasons.PERMISSIONS_CHANGED,
        DeviceControlsStatusReasons.STATE_CHANGED
    )

    private val allowedTargets = setOf(
        DeviceControlTargets.MEDIA_VOLUME,
        DeviceControlTargets.BRIGHTNESS,
        DeviceControlTargets.AUDIO_ROUTE,
        DeviceControlTargets.DND,
        DeviceControlTargets.TORCH,
        DeviceControlTargets.RING_MODE
    )

    private val allowedActions = setOf(
        DeviceControlActions.SET_PERCENT,
        DeviceControlActions.SET_BOOL,
        DeviceControlActions.TOGGLE,
        DeviceControlActions.SET_MODE,
        DeviceControlActions.CYCLE_RING
    )

    private val allowedAudioRoutes = setOf(
        DeviceAudioRoutes.SPEAKER,
        DeviceAudioRoutes.BLUETOOTH,
        DeviceAudioRoutes.WIRED_HEADSET,
        DeviceAudioRoutes.USB_AUDIO,
        DeviceAudioRoutes.EARPIECE,
        DeviceAudioRoutes.UNKNOWN
    )

    private val allowedRingModes = setOf(
        DeviceRingModes.NORMAL,
        DeviceRingModes.VIBRATE,
        DeviceRingModes.SILENT,
        DeviceRingModes.UNKNOWN
    )

    private val allowedMutableRingModes = setOf(
        DeviceRingModes.NORMAL,
        DeviceRingModes.VIBRATE,
        DeviceRingModes.SILENT
    )

    private val allowedAckStatuses = setOf(
        DeviceControlAckStatuses.EXECUTED,
        DeviceControlAckStatuses.PERMISSION_DENIED,
        DeviceControlAckStatuses.UNSUPPORTED,
        DeviceControlAckStatuses.BUSY,
        DeviceControlAckStatuses.DISABLED,
        DeviceControlAckStatuses.RATE_LIMITED,
        DeviceControlAckStatuses.INVALID_PARAMETER,
        DeviceControlAckStatuses.FAILED
    )

    private val allowedRequestReasons = setOf(
        DeviceControlsRequestReasons.MANUAL_REFRESH,
        DeviceControlsRequestReasons.USER_ENABLED,
        DeviceControlsRequestReasons.RECONNECT
    )

    fun validateStatus(
        payload: DeviceControlsStatusPayload?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.controls.status payload is required.")
        }
        if (payload.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be positive.")
        }
        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid capturedAtUtc.")
        }
        if (payload.status !in allowedStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid device.controls.status value.")
        }
        if (payload.reason != null &&
            (payload.reason !in allowedStatusReasons || payload.reason.length > DeviceControlsProtocolBounds.MAX_REASON_LENGTH)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid device.controls.status reason.")
        }
        return ValidationResult.ok()
    }

    fun validateState(
        payload: DeviceControlsStatePayload?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.controls.state payload is required.")
        }
        if (payload.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be positive.")
        }
        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid capturedAtUtc.")
        }
        if (payload.mediaVolumeMax < 1 ||
            payload.mediaVolumeMax > DeviceControlsProtocolBounds.MAX_VOLUME_STEPS ||
            payload.mediaVolume < 0 ||
            payload.mediaVolume > payload.mediaVolumeMax
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid mediaVolume or mediaVolumeMax range.")
        }
        val b = payload.brightnessPercent
        if (b != null && (b < DeviceControlsProtocolBounds.MIN_PERCENT || b > DeviceControlsProtocolBounds.MAX_PERCENT)) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "brightnessPercent must be 0..100.")
        }
        if (payload.audioRoute !in allowedAudioRoutes) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid audioRoute value.")
        }
        if (payload.ringMode !in allowedRingModes) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid ringMode value.")
        }
        return ValidationResult.ok()
    }

    fun validateCommand(
        payload: DeviceControlsCommandPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.controls.command requires valid envelope id.")
        }
        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.controls.command payload is required.")
        }
        if (payload.target !in allowedTargets || payload.action !in allowedActions) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unsupported target or action.")
        }

        return when (payload.target) {
            DeviceControlTargets.MEDIA_VOLUME -> when (payload.action) {
                DeviceControlActions.SET_PERCENT -> {
                    val v = payload.intValue
                    if (v == null || v !in 0..100 || payload.boolValue != null || payload.modeValue != null) {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media_volume set_percent requires intValue 0..100.")
                    } else {
                        ValidationResult.ok()
                    }
                }
                DeviceControlActions.SET_BOOL -> {
                    if (payload.boolValue == null || payload.intValue != null || payload.modeValue != null) {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "media_volume set_bool requires boolValue.")
                    } else {
                        ValidationResult.ok()
                    }
                }
                else -> ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid action for media_volume.")
            }

            DeviceControlTargets.BRIGHTNESS -> {
                val v = payload.intValue
                if (payload.action != DeviceControlActions.SET_PERCENT ||
                    v == null || v !in 0..100 || payload.boolValue != null || payload.modeValue != null
                ) {
                    ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "brightness requires set_percent with intValue 0..100.")
                } else {
                    ValidationResult.ok()
                }
            }

            DeviceControlTargets.DND,
            DeviceControlTargets.TORCH -> when (payload.action) {
                DeviceControlActions.SET_BOOL -> {
                    if (payload.boolValue == null || payload.intValue != null || payload.modeValue != null) {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "${payload.target} set_bool requires boolValue.")
                    } else {
                        ValidationResult.ok()
                    }
                }
                DeviceControlActions.TOGGLE -> {
                    if (payload.intValue == null && payload.boolValue == null && payload.modeValue == null) {
                        ValidationResult.ok()
                    } else {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "toggle does not take extra parameters.")
                    }
                }
                else -> ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid action for ${payload.target}.")
            }

            DeviceControlTargets.RING_MODE -> when (payload.action) {
                DeviceControlActions.SET_MODE -> {
                    if (payload.modeValue == null ||
                        payload.modeValue !in allowedMutableRingModes ||
                        payload.intValue != null ||
                        payload.boolValue != null
                    ) {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "ring_mode set_mode requires normal, vibrate, or silent.")
                    } else {
                        ValidationResult.ok()
                    }
                }
                DeviceControlActions.CYCLE_RING -> {
                    if (payload.intValue == null && payload.boolValue == null && payload.modeValue == null) {
                        ValidationResult.ok()
                    } else {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "cycle_ring takes no parameters.")
                    }
                }
                else -> ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid action for ring_mode.")
            }

            DeviceControlTargets.AUDIO_ROUTE -> when (payload.action) {
                DeviceControlActions.TOGGLE -> {
                    if (payload.intValue == null && payload.boolValue == null && payload.modeValue == null) {
                        ValidationResult.ok()
                    } else {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "audio_route toggle takes no parameters.")
                    }
                }
                DeviceControlActions.SET_MODE -> {
                    if ((payload.modeValue == DeviceAudioRoutes.SPEAKER || payload.modeValue == DeviceAudioRoutes.DEFAULT_ROUTE) &&
                        payload.intValue == null &&
                        payload.boolValue == null
                    ) {
                        ValidationResult.ok()
                    } else {
                        ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "audio_route set_mode requires speaker or default.")
                    }
                }
                else -> ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid action for audio_route.")
            }

            else -> ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Unknown control target.")
        }
    }

    fun validateCommandAck(
        payload: DeviceControlsCommandAckPayload?,
        replyTo: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (!ProtocolValidator.validateTransferId(replyTo).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.controls.command.ack requires valid replyTo.")
        }
        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.controls.command.ack payload is required.")
        }
        if (payload.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be positive.")
        }
        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid capturedAtUtc.")
        }
        if (payload.target !in allowedTargets || payload.status !in allowedAckStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid command ack target or status.")
        }
        if (payload.detail != null &&
            (payload.detail.length > DeviceControlsProtocolBounds.MAX_DETAIL_LENGTH ||
                ProtocolValidator.containsControlCharacters(payload.detail))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid ack detail text.")
        }
        return ValidationResult.ok()
    }

    fun validateRequest(
        payload: DeviceControlsRequestPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.controls.request requires valid envelope id.")
        }
        if (payload == null || payload.reason !in allowedRequestReasons) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid device.controls.request reason.")
        }
        return ValidationResult.ok()
    }
}
