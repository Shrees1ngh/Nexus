package com.nexus.android.audio

import android.content.Context
import android.content.Intent
import androidx.core.content.ContextCompat
import com.nexus.android.transport.NexusWebSocketClient
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.OkHttpClient
import java.lang.ref.WeakReference

object AudioBridgeController {
    @Volatile
    private var transportRef: WeakReference<NexusWebSocketClient>? = null

    @Volatile
    private var appContext: Context? = null

    fun attachTransport(context: Context, client: NexusWebSocketClient) {
        appContext = context.applicationContext
        transportRef = WeakReference(client)
    }

    fun activePinnedOkHttpClient(): OkHttpClient? = transportRef?.get()?.activePinnedOkHttpClient()

    fun sendAccept(sessionId: String, mode: String) {
        sendControl(
            AudioBridgeProtocol.MSG_SESSION_ACCEPT,
            buildJsonObject {
                put("sessionId", sessionId)
                put("mode", mode)
            }
        )
    }

    fun sendStop(sessionId: String, error: String? = null) {
        sendControl(
            AudioBridgeProtocol.MSG_SESSION_STOP,
            buildJsonObject {
                put("sessionId", sessionId)
                if (!error.isNullOrBlank()) put("error", error)
            }
        )
    }

    fun sendState(sessionId: String, state: String, error: String? = null) {
        sendControl(
            AudioBridgeProtocol.MSG_STATE,
            buildJsonObject {
                put("sessionId", sessionId)
                put("state", state)
                if (!error.isNullOrBlank()) put("error", error)
            }
        )
    }

    private fun sendControl(type: String, payload: JsonObject) {
        transportRef?.get()?.sendWebcamControlMessage(type, payload)
    }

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

                if (mode == AudioBridgeProtocol.MODE_PC_TO_PHONE) {
                    val intent = Intent(context, AudioBridgeService::class.java).apply {
                        action = AudioBridgeService.ACTION_START_PC_TO_PHONE
                        putExtra(AudioBridgeService.EXTRA_SESSION_ID, sessionId)
                        putExtra(AudioBridgeService.EXTRA_TOKEN, token)
                        putExtra(AudioBridgeService.EXTRA_WS_URL, wsUrl)
                    }
                    ContextCompat.startForegroundService(context.applicationContext, intent)
                } else if (mode == AudioBridgeProtocol.MODE_PHONE_TO_PC) {
                    val intent = Intent(context, MediaProjectionConsentActivity::class.java).apply {
                        addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                        putExtra(AudioBridgeService.EXTRA_SESSION_ID, sessionId)
                        putExtra(AudioBridgeService.EXTRA_TOKEN, token)
                        putExtra(AudioBridgeService.EXTRA_WS_URL, wsUrl)
                    }
                    context.applicationContext.startActivity(intent)
                }
            }

            AudioBridgeProtocol.MSG_SESSION_STOP -> {
                stopService(context)
            }
        }
    }

    fun onTransportDisconnected() {
        val ctx = appContext ?: return
        stopService(ctx)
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
