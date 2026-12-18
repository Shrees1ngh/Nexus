package com.nexus.android.audio

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import androidx.core.content.ContextCompat
import com.nexus.android.transport.NexusWebSocketClient
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.OkHttpClient
import java.lang.ref.WeakReference

data class AudioBridgeUiState(
    val isActive: Boolean = false,
    val isConnecting: Boolean = false,
    val mode: String? = null,
    val error: String? = null
)

object AudioBridgeController {
    @Volatile
    private var transportRef: WeakReference<NexusWebSocketClient>? = null

    @Volatile
    private var appContext: Context? = null

    private val _uiState = MutableStateFlow(AudioBridgeUiState())
    val uiState: StateFlow<AudioBridgeUiState> = _uiState.asStateFlow()

    fun attachTransport(context: Context, client: NexusWebSocketClient) {
        appContext = context.applicationContext
        transportRef = WeakReference(client)
    }

    fun activePinnedOkHttpClient(): OkHttpClient? = transportRef?.get()?.activePinnedOkHttpClient()

    fun requestStartFromPhone(mode: String): Boolean {
        if (!AudioBridgeProtocol.isSupportedMode(mode)) return false
        _uiState.value = AudioBridgeUiState(
            isActive = false,
            isConnecting = true,
            mode = mode,
            error = null
        )
        val ok = sendControl(
            AudioBridgeProtocol.MSG_CLIENT_REQUEST,
            buildJsonObject {
                put("action", "start")
                put("mode", mode)
            }
        )
        if (!ok) {
            _uiState.value = AudioBridgeUiState(
                isActive = false,
                isConnecting = false,
                mode = null,
                error = "PC connection is not ready."
            )
        }
        return ok
    }

    fun requestStopFromPhone(): Boolean {
        val currentMode = _uiState.value.mode
        appContext?.let { stopService(it) }
        val sent = sendControl(
            AudioBridgeProtocol.MSG_CLIENT_REQUEST,
            buildJsonObject {
                put("action", "stop")
                if (!currentMode.isNullOrBlank()) put("mode", currentMode)
            }
        )
        _uiState.value = AudioBridgeUiState()
        return sent
    }

    fun sendAccept(sessionId: String, mode: String) {
        _uiState.value = AudioBridgeUiState(
            isActive = true,
            isConnecting = false,
            mode = mode,
            error = null
        )
        sendControl(
            AudioBridgeProtocol.MSG_SESSION_ACCEPT,
            buildJsonObject {
                put("sessionId", sessionId)
                put("mode", mode)
            }
        )
    }

    fun sendStop(sessionId: String, error: String? = null) {
        _uiState.update { cur ->
            AudioBridgeUiState(
                isActive = false,
                isConnecting = false,
                mode = null,
                error = error?.takeIf { it.isNotBlank() } ?: cur.error
            )
        }
        sendControl(
            AudioBridgeProtocol.MSG_SESSION_STOP,
            buildJsonObject {
                put("sessionId", sessionId)
                if (!error.isNullOrBlank()) put("error", error)
            }
        )
    }

    fun sendState(sessionId: String, state: String, error: String? = null) {
        if (state == "stopped" || state == "denied" || state == "error") {
            _uiState.value = AudioBridgeUiState(
                isActive = false,
                isConnecting = false,
                mode = null,
                error = error?.takeIf { it.isNotBlank() }
            )
        }
        sendControl(
            AudioBridgeProtocol.MSG_STATE,
            buildJsonObject {
                put("sessionId", sessionId)
                put("state", state)
                if (!error.isNullOrBlank()) put("error", error)
            }
        )
    }

    fun reportLocalError(error: String) {
        _uiState.value = AudioBridgeUiState(
            isActive = false,
            isConnecting = false,
            mode = null,
            error = error
        )
    }

    fun clearError() {
        _uiState.update { it.copy(error = null) }
    }

    private fun sendControl(type: String, payload: JsonObject): Boolean =
        transportRef?.get()?.sendWebcamControlMessage(type, payload) == true

    fun handleControlMessage(
        context: Context,
        client: NexusWebSocketClient,
        type: String,
        payload: JsonElement?
    ) {
        attachTransport(context, client)
        val obj = runCatching { payload?.jsonObject }.getOrNull() ?: return
        when (type) {
            AudioBridgeProtocol.MSG_SESSION_REQUEST -> {
                val sessionId = obj["sessionId"]?.jsonPrimitive?.content ?: return
                val token = obj["token"]?.jsonPrimitive?.content ?: return
                val mode = obj["mode"]?.jsonPrimitive?.content ?: return
                val wsUrl = buildAudioWsUrl(client.activeEndpointUrl()) ?: return

                _uiState.value = AudioBridgeUiState(
                    isActive = false,
                    isConnecting = true,
                    mode = mode,
                    error = null
                )

                when (mode) {
                    AudioBridgeProtocol.MODE_PC_TO_PHONE -> {
                        val intent = Intent(context, AudioBridgeService::class.java).apply {
                            action = AudioBridgeService.ACTION_START_PC_TO_PHONE
                            putExtra(AudioBridgeService.EXTRA_SESSION_ID, sessionId)
                            putExtra(AudioBridgeService.EXTRA_TOKEN, token)
                            putExtra(AudioBridgeService.EXTRA_WS_URL, wsUrl)
                        }
                        ContextCompat.startForegroundService(context.applicationContext, intent)
                    }

                    AudioBridgeProtocol.MODE_PHONE_TO_PC -> {
                        val intent = Intent(context, MediaProjectionConsentActivity::class.java).apply {
                            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                            putExtra(AudioBridgeService.EXTRA_SESSION_ID, sessionId)
                            putExtra(AudioBridgeService.EXTRA_TOKEN, token)
                            putExtra(AudioBridgeService.EXTRA_WS_URL, wsUrl)
                        }
                        context.applicationContext.startActivity(intent)
                    }

                    AudioBridgeProtocol.MODE_MIC_TO_PC -> {
                        val granted = ContextCompat.checkSelfPermission(
                            context,
                            Manifest.permission.RECORD_AUDIO
                        ) == PackageManager.PERMISSION_GRANTED
                        if (granted) {
                            val intent = Intent(context, AudioBridgeService::class.java).apply {
                                action = AudioBridgeService.ACTION_START_MIC_TO_PC
                                putExtra(AudioBridgeService.EXTRA_SESSION_ID, sessionId)
                                putExtra(AudioBridgeService.EXTRA_TOKEN, token)
                                putExtra(AudioBridgeService.EXTRA_WS_URL, wsUrl)
                            }
                            ContextCompat.startForegroundService(context.applicationContext, intent)
                        } else {
                            val intent = Intent(context, AudioMicConsentActivity::class.java).apply {
                                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                                putExtra(AudioBridgeService.EXTRA_SESSION_ID, sessionId)
                                putExtra(AudioBridgeService.EXTRA_TOKEN, token)
                                putExtra(AudioBridgeService.EXTRA_WS_URL, wsUrl)
                            }
                            context.applicationContext.startActivity(intent)
                        }
                    }
                }
            }

            AudioBridgeProtocol.MSG_SESSION_STOP -> {
                stopService(context)
                _uiState.value = AudioBridgeUiState()
            }

            AudioBridgeProtocol.MSG_STATE -> {
                val state = obj["state"]?.jsonPrimitive?.content ?: return
                val mode = obj["mode"]?.jsonPrimitive?.content
                val error = obj["error"]?.jsonPrimitive?.content
                when (state) {
                    "streaming" -> _uiState.value = AudioBridgeUiState(
                        isActive = true,
                        isConnecting = false,
                        mode = mode ?: _uiState.value.mode,
                        error = null
                    )
                    "starting" -> _uiState.value = AudioBridgeUiState(
                        isActive = false,
                        isConnecting = true,
                        mode = mode ?: _uiState.value.mode,
                        error = null
                    )
                    "stopped", "denied", "error" -> _uiState.value = AudioBridgeUiState(
                        isActive = false,
                        isConnecting = false,
                        mode = null,
                        error = error?.takeIf { it.isNotBlank() }
                    )
                }
            }
        }
    }

    fun onTransportDisconnected() {
        val ctx = appContext
        if (ctx != null) stopService(ctx)
        _uiState.value = AudioBridgeUiState()
    }

    fun stopService(context: Context) {
        val intent = Intent(context.applicationContext, AudioBridgeService::class.java).apply {
            action = AudioBridgeService.ACTION_STOP
        }
        runCatching { context.applicationContext.startService(intent) }
    }

    private fun buildAudioWsUrl(endpointUrl: String?): String? {
        val raw = endpointUrl?.trim() ?: return null
        if (raw.isEmpty()) return null
        return if (raw.endsWith("/ws")) {
            raw.dropLast(3) + AudioBridgeProtocol.WEBSOCKET_AUDIO_PATH
        } else {
            raw.trimEnd('/') + AudioBridgeProtocol.WEBSOCKET_AUDIO_PATH
        }
    }
}
