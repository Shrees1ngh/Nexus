package com.nexus.android.protocol

import kotlinx.serialization.Serializable

object DeviceInfoProtocolBounds {
    const val MAX_ENVELOPE_BYTES = NotificationProtocolBounds.MAX_ENVELOPE_BYTES
    const val MAX_DEVICE_NAME_LENGTH = ProtocolValidator.MAX_DEVICE_NAME_LENGTH
    const val MAX_MANUFACTURER_LENGTH = 64
    const val MAX_MODEL_LENGTH = 64
    const val MAX_ANDROID_VERSION_LENGTH = 32
    const val MAX_REASON_LENGTH = 32
    const val MIN_SUPPORTED_SDK_INT = 26
    const val MAX_SUPPORTED_SDK_INT = 100
    const val MIN_BATTERY_TEMP_CELSIUS = -40.0
    const val MAX_BATTERY_TEMP_CELSIUS = 120.0
}

object DeviceChargingStates {
    const val CHARGING = "charging"
    const val DISCHARGING = "discharging"
    const val FULL = "full"
    const val NOT_CHARGING = "not_charging"
    const val UNKNOWN = "unknown"
}

object DevicePowerSources {
    const val AC = "ac"
    const val USB = "usb"
    const val WIRELESS = "wireless"
    const val DOCK = "dock"
    const val NONE = "none"
    const val UNKNOWN = "unknown"
}

object DeviceBatteryHealthStates {
    const val GOOD = "good"
    const val OVERHEAT = "overheat"
    const val DEAD = "dead"
    const val OVER_VOLTAGE = "over_voltage"
    const val UNSPECIFIED_FAILURE = "unspecified_failure"
    const val COLD = "cold"
    const val UNKNOWN = "unknown"
}

object DeviceNetworkTransports {
    const val WIFI = "wifi"
    const val CELLULAR = "cellular"
    const val ETHERNET = "ethernet"
    const val OTHER = "other"
    const val NONE = "none"
    const val UNKNOWN = "unknown"
}

object DeviceInfoStatuses {
    const val ENABLED = "enabled"
    const val DISABLED = "disabled"
}

object DeviceInfoStatusReasons {
    const val SESSION_START = "session_start"
    const val USER_DISABLED = "user_disabled"
    const val USER_ENABLED = "user_enabled"
}

object DeviceInfoRequestReasons {
    const val MANUAL_REFRESH = "manual_refresh"
    const val RECONNECT = "reconnect"
}

@Serializable
data class DeviceInfoPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val deviceName: String,
    val manufacturer: String? = null,
    val model: String? = null,
    val androidVersion: String = "",
    val sdkInt: Int = 0,
    val batteryPresent: Boolean? = null,
    val batteryPercent: Int? = null,
    val chargingState: String = DeviceChargingStates.UNKNOWN,
    val powerSource: String = DevicePowerSources.UNKNOWN,
    val batteryHealth: String = DeviceBatteryHealthStates.UNKNOWN,
    val batteryTemperatureCelsius: Double? = null,
    val powerSaveMode: Boolean? = null,
    val networkTransport: String? = null,
    val storageTotalBytes: Long? = null,
    val storageAvailableBytes: Long? = null
)

@Serializable
data class DeviceInfoStatusPayload(
    val sequenceNumber: Long,
    val capturedAtUtc: String,
    val status: String,
    val reason: String? = null
)

@Serializable
data class DeviceInfoRequestPayload(
    val reason: String
)

/**
 * Validates `device.info.v1` payloads while reusing shared envelope, UTF-8 size,
 * control-character, and strict UTC parsing helpers from [ProtocolValidator]
 * and [NotificationProtocolValidator].
 */
object DeviceInfoProtocolValidator {
    private val allowedChargingStates = setOf(
        DeviceChargingStates.CHARGING,
        DeviceChargingStates.DISCHARGING,
        DeviceChargingStates.FULL,
        DeviceChargingStates.NOT_CHARGING,
        DeviceChargingStates.UNKNOWN
    )

    private val allowedPowerSources = setOf(
        DevicePowerSources.AC,
        DevicePowerSources.USB,
        DevicePowerSources.WIRELESS,
        DevicePowerSources.DOCK,
        DevicePowerSources.NONE,
        DevicePowerSources.UNKNOWN
    )

    private val allowedBatteryHealthStates = setOf(
        DeviceBatteryHealthStates.GOOD,
        DeviceBatteryHealthStates.OVERHEAT,
        DeviceBatteryHealthStates.DEAD,
        DeviceBatteryHealthStates.OVER_VOLTAGE,
        DeviceBatteryHealthStates.UNSPECIFIED_FAILURE,
        DeviceBatteryHealthStates.COLD,
        DeviceBatteryHealthStates.UNKNOWN
    )

    private val allowedNetworkTransports = setOf(
        DeviceNetworkTransports.WIFI,
        DeviceNetworkTransports.CELLULAR,
        DeviceNetworkTransports.ETHERNET,
        DeviceNetworkTransports.OTHER,
        DeviceNetworkTransports.NONE,
        DeviceNetworkTransports.UNKNOWN
    )

    private val allowedStatuses = setOf(
        DeviceInfoStatuses.ENABLED,
        DeviceInfoStatuses.DISABLED
    )

    private val allowedStatusReasons = setOf(
        DeviceInfoStatusReasons.SESSION_START,
        DeviceInfoStatusReasons.USER_DISABLED,
        DeviceInfoStatusReasons.USER_ENABLED
    )

    private val allowedRequestReasons = setOf(
        DeviceInfoRequestReasons.MANUAL_REFRESH,
        DeviceInfoRequestReasons.RECONNECT
    )

    fun validateDeviceInfo(
        payload: DeviceInfoPayload?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.info payload is required.")
        }

        if (payload.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }

        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.")
        }

        if (payload.deviceName.isBlank() ||
            payload.deviceName.length > DeviceInfoProtocolBounds.MAX_DEVICE_NAME_LENGTH ||
            ProtocolValidator.containsControlCharacters(payload.deviceName)
        ) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "deviceName must be 1..${DeviceInfoProtocolBounds.MAX_DEVICE_NAME_LENGTH} non-control characters."
            )
        }

        if (payload.manufacturer != null &&
            (payload.manufacturer.length > DeviceInfoProtocolBounds.MAX_MANUFACTURER_LENGTH ||
                ProtocolValidator.containsControlCharacters(payload.manufacturer))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid manufacturer.")
        }

        if (payload.model != null &&
            (payload.model.length > DeviceInfoProtocolBounds.MAX_MODEL_LENGTH ||
                ProtocolValidator.containsControlCharacters(payload.model))
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid model.")
        }

        if (payload.androidVersion.isBlank() ||
            payload.androidVersion.length > DeviceInfoProtocolBounds.MAX_ANDROID_VERSION_LENGTH ||
            ProtocolValidator.containsControlCharacters(payload.androidVersion)
        ) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "androidVersion must be 1..${DeviceInfoProtocolBounds.MAX_ANDROID_VERSION_LENGTH} non-control characters."
            )
        }

        if (payload.sdkInt !in DeviceInfoProtocolBounds.MIN_SUPPORTED_SDK_INT..DeviceInfoProtocolBounds.MAX_SUPPORTED_SDK_INT) {
            return ValidationResult.fail(
                ProtocolErrorCodes.INVALID_ENVELOPE,
                "sdkInt must be ${DeviceInfoProtocolBounds.MIN_SUPPORTED_SDK_INT}..${DeviceInfoProtocolBounds.MAX_SUPPORTED_SDK_INT}."
            )
        }

        if (payload.batteryPresent == false && payload.batteryPercent != null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "batteryPercent must be null when batteryPresent is false.")
        }

        if (payload.batteryPresent == false && payload.batteryTemperatureCelsius != null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "batteryTemperatureCelsius must be null when batteryPresent is false.")
        }

        val percent = payload.batteryPercent
        if (percent != null && percent !in 0..100) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "batteryPercent must be 0..100 when present.")
        }

        if (payload.chargingState !in allowedChargingStates) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid chargingState.")
        }

        if (payload.powerSource !in allowedPowerSources) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid powerSource.")
        }

        if (payload.batteryHealth !in allowedBatteryHealthStates) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid batteryHealth.")
        }

        val temp = payload.batteryTemperatureCelsius
        if (temp != null) {
            if (!temp.isFinite() ||
                temp < DeviceInfoProtocolBounds.MIN_BATTERY_TEMP_CELSIUS ||
                temp > DeviceInfoProtocolBounds.MAX_BATTERY_TEMP_CELSIUS
            ) {
                return ValidationResult.fail(
                    ProtocolErrorCodes.INVALID_ENVELOPE,
                    "batteryTemperatureCelsius must be within [${DeviceInfoProtocolBounds.MIN_BATTERY_TEMP_CELSIUS}, ${DeviceInfoProtocolBounds.MAX_BATTERY_TEMP_CELSIUS}]."
                )
            }
        }

        if (payload.networkTransport != null && payload.networkTransport !in allowedNetworkTransports) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid networkTransport.")
        }

        val totalBytes = payload.storageTotalBytes
        if (totalBytes != null && totalBytes <= 0L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "storageTotalBytes must be > 0 when present.")
        }

        val availBytes = payload.storageAvailableBytes
        if (availBytes != null) {
            if (totalBytes == null) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "storageAvailableBytes requires storageTotalBytes.")
            }
            if (availBytes < 0L || availBytes > totalBytes) {
                return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "storageAvailableBytes must be within [0, storageTotalBytes].")
            }
        }

        return ValidationResult.ok()
    }

    fun validateStatus(
        payload: DeviceInfoStatusPayload?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (payload == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.info.status payload is required.")
        }

        if (payload.sequenceNumber < 1L) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "sequenceNumber must be >= 1.")
        }

        if (NotificationProtocolValidator.parseStrictUtcTimestamp(payload.capturedAtUtc) == null) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "capturedAtUtc must be a strict ISO-8601 UTC timestamp.")
        }

        if (payload.status !in allowedStatuses) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid device.info.status status.")
        }

        val reason = payload.reason
        if (reason != null &&
            (reason.length > DeviceInfoProtocolBounds.MAX_REASON_LENGTH ||
                ProtocolValidator.containsControlCharacters(reason) ||
                reason !in allowedStatusReasons)
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid device.info.status reason.")
        }

        return ValidationResult.ok()
    }

    fun validateRequest(
        payload: DeviceInfoRequestPayload?,
        envelopeId: String?,
        serializedEnvelopeBytes: Int? = null
    ): ValidationResult {
        val sizeCheck = NotificationProtocolValidator.validateEnvelopeByteSize(serializedEnvelopeBytes)
        if (!sizeCheck.isValid) return sizeCheck

        if (!ProtocolValidator.validateTransferId(envelopeId).isValid) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "device.info.request requires a valid envelope id.")
        }

        val reason = payload?.reason
        if (reason.isNullOrBlank() ||
            reason.length > DeviceInfoProtocolBounds.MAX_REASON_LENGTH ||
            ProtocolValidator.containsControlCharacters(reason) ||
            reason !in allowedRequestReasons
        ) {
            return ValidationResult.fail(ProtocolErrorCodes.INVALID_ENVELOPE, "Invalid device.info.request reason.")
        }

        return ValidationResult.ok()
    }
}
