package com.nexus.android.telemetry

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

data class HostTelemetry(
    val hostName: String? = null,
    val batteryPercent: Int? = null,
    val chargingState: String = "unknown",
    val osVersion: String = "Windows",
    val networkTransport: String = "wifi"
)

/**
 * In-memory holder for live telemetry received from the connected Windows PC ("host.info.v1").
 */
object HostTelemetryStore {
    const val MSG_HOST_INFO = "host.info.v1"

    private val _state = MutableStateFlow<HostTelemetry?>(null)
    val state: StateFlow<HostTelemetry?> = _state.asStateFlow()

    fun updateFromPayload(payload: JsonElement?) {
        val obj = payload?.jsonObject ?: return
        val pct = obj["batteryPercent"]?.jsonPrimitive?.intOrNull?.coerceIn(0, 100)
        val info = HostTelemetry(
            hostName = obj["hostName"]?.jsonPrimitive?.contentOrNull,
            batteryPercent = pct,
            chargingState = obj["chargingState"]?.jsonPrimitive?.contentOrNull ?: "unknown",
            osVersion = obj["osVersion"]?.jsonPrimitive?.contentOrNull ?: "Windows",
            networkTransport = obj["networkTransport"]?.jsonPrimitive?.contentOrNull ?: "wifi"
        )
        _state.value = info
    }

    fun clear() {
        _state.value = null
    }
}
