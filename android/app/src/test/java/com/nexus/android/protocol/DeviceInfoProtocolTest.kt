package com.nexus.android.protocol

import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DeviceInfoProtocolTest {

    private fun baselinePayload() = DeviceInfoPayload(
        sequenceNumber = 1L,
        capturedAtUtc = "2026-12-11T07:00:00.000Z",
        deviceName = "SM-A166P",
        manufacturer = "samsung",
        model = "SM-A166P",
        androidVersion = "15",
        sdkInt = 35,
        batteryPresent = true,
        batteryPercent = 84,
        chargingState = DeviceChargingStates.CHARGING,
        powerSource = DevicePowerSources.USB,
        batteryHealth = DeviceBatteryHealthStates.GOOD,
        batteryTemperatureCelsius = 31.4,
        powerSaveMode = false,
        networkTransport = DeviceNetworkTransports.WIFI
    )

    @Test
    fun roundTripSerializationMatchesCamelCaseAndValidatesWithinLimit() {
        val payload = baselinePayload()
        val envelope = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.DEVICE_INFO_SNAPSHOT,
            id = "di-kt-1",
            timestampUtc = "2026-12-11T07:00:00.000Z",
            payload = ProtocolJson.json.encodeToJsonElement(DeviceInfoPayload.serializer(), payload)
        )
        val packed = ProtocolEnvelopeSerializer.serializeAndValidate(envelope)
        assertTrue(packed.isValid)
        val raw = packed.rawJson
        assertNotNull(raw)
        assertTrue(raw!!.contains("\"batteryPercent\":84"))
        assertTrue(raw.contains("\"networkTransport\":\"wifi\""))

        val decodedEnv = ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw)
        val decodedPayload = ProtocolJson.json.decodeFromJsonElement(DeviceInfoPayload.serializer(), decodedEnv.payload!!)
        assertTrue(DeviceInfoProtocolValidator.validateDeviceInfo(decodedPayload, packed.utf8ByteCount).isValid)
    }

    @Test
    fun rejectsMalformedBoundsEnumsControlCharsAndNonUtcTimestamps() {
        val valid = baselinePayload()
        assertTrue(DeviceInfoProtocolValidator.validateDeviceInfo(valid).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(sequenceNumber = 0L)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(capturedAtUtc = "2026-12-11T07:00:00+05:30")).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(sdkInt = 25)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(batteryPercent = 101)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(batteryPercent = -1)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(batteryPresent = false, batteryPercent = 50)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(batteryPresent = false, batteryTemperatureCelsius = 25.0)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(batteryTemperatureCelsius = Double.NaN)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(batteryTemperatureCelsius = 121.0)).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(chargingState = "invalid")).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(deviceName = "Bad\u0007")).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateDeviceInfo(valid.copy(networkTransport = "5g_sa")).isValid)
        assertFalse(
            DeviceInfoProtocolValidator.validateDeviceInfo(
                valid,
                serializedEnvelopeBytes = DeviceInfoProtocolBounds.MAX_ENVELOPE_BYTES + 1
            ).isValid
        )

        val oemMinimal = valid.copy(
            batteryPresent = null,
            batteryPercent = null,
            batteryTemperatureCelsius = null,
            powerSaveMode = null,
            networkTransport = null
        )
        assertTrue(DeviceInfoProtocolValidator.validateDeviceInfo(oemMinimal).isValid)
    }

    @Test
    fun statusRequestAndCoexistenceWithNotificationsV1ValidateProperly() {
        val status = DeviceInfoStatusPayload(
            sequenceNumber = 2L,
            capturedAtUtc = "2026-12-11T07:05:00.000Z",
            status = DeviceInfoStatuses.DISABLED,
            reason = DeviceInfoStatusReasons.USER_DISABLED
        )
        assertTrue(DeviceInfoProtocolValidator.validateStatus(status).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateStatus(status.copy(status = "paused")).isValid)
        assertFalse(DeviceInfoProtocolValidator.validateStatus(status.copy(reason = "unknown")).isValid)

        val req = DeviceInfoRequestPayload(DeviceInfoRequestReasons.MANUAL_REFRESH)
        assertTrue(DeviceInfoProtocolValidator.validateRequest(req, "req-1").isValid)
        assertFalse(DeviceInfoProtocolValidator.validateRequest(req, "").isValid)
        assertFalse(DeviceInfoProtocolValidator.validateRequest(DeviceInfoRequestPayload("poll"), "req-1").isValid)

        val hello = HelloPayload(
            protocolVersion = ProtocolNegotiator.CURRENT_PROTOCOL_VERSION,
            minProtocolVersion = ProtocolNegotiator.CURRENT_MIN_PROTOCOL_VERSION,
            deviceId = "android-1",
            deviceName = "SM-A166P",
            deviceKind = "android",
            osVersion = "Android 15",
            capabilities = listOf(
                "heartbeat.v1",
                Capabilities.NOTIFICATIONS_V1,
                Capabilities.DEVICE_INFO_V1
            )
        )
        assertTrue(ProtocolValidator.validateHello(hello).isValid)
    }
}
