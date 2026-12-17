package com.nexus.android.pcdisplay

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PcDisplayBinaryProtocol
import com.nexus.android.protocol.PcDisplayInputPayload
import com.nexus.android.protocol.PcDisplayMonitorInfo
import com.nexus.android.protocol.PcDisplayProtocolConstants
import com.nexus.android.protocol.PcDisplaySessionAcceptPayload
import com.nexus.android.protocol.PcDisplaySessionRejectPayload
import com.nexus.android.protocol.PcDisplaySessionRequestPayload
import com.nexus.android.protocol.PcDisplaySessionStopPayload
import com.nexus.android.protocol.PcDisplayStatePayload
import com.nexus.android.protocol.ProtocolJson
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString

data class PcDisplayNormalizedPoint(
    val normX: Double,
    val normY: Double
)

object PcDisplayViewportMath {
    fun clampPan(
        panX: Float,
        panY: Float,
        viewportWidth: Float,
        viewportHeight: Float,
        bitmapWidth: Int,
        bitmapHeight: Int,
        zoom: Float
    ): Pair<Float, Float> {
        if (viewportWidth <= 0f || viewportHeight <= 0f || bitmapWidth <= 0 || bitmapHeight <= 0 || zoom <= 1f) {
            return 0f to 0f
        }
        val fitScale = minOf(viewportWidth / bitmapWidth.toFloat(), viewportHeight / bitmapHeight.toFloat())
        val drawnW = bitmapWidth * fitScale * zoom
        val drawnH = bitmapHeight * fitScale * zoom
        val maxPanX = maxOf(0f, (drawnW - viewportWidth) / 2f)
        val maxPanY = maxOf(0f, (drawnH - viewportHeight) / 2f)
        return panX.coerceIn(-maxPanX, maxPanX) to panY.coerceIn(-maxPanY, maxPanY)
    }

    /**
     * Maps a pointer tap inside the black letterboxed viewport back into 0.0..1.0 display coordinates,
     * returning null when the tap lands on empty letterbox margins outside the rendered video frame.
     */
    fun mapViewportPointToDisplayNormalized(
        tapX: Float,
        tapY: Float,
        viewportWidth: Float,
        viewportHeight: Float,
        bitmapWidth: Int,
        bitmapHeight: Int,
        zoom: Float = 1f,
        panX: Float = 0f,
        panY: Float = 0f
    ): PcDisplayNormalizedPoint? {
        if (viewportWidth <= 0f || viewportHeight <= 0f || bitmapWidth <= 0 || bitmapHeight <= 0 || zoom <= 0f) {
            return null
        }
        val fitScale = minOf(viewportWidth / bitmapWidth.toFloat(), viewportHeight / bitmapHeight.toFloat())
        val drawnW = bitmapWidth * fitScale * zoom
        val drawnH = bitmapHeight * fitScale * zoom
        if (drawnW <= 0f || drawnH <= 0f) return null

        val left = (viewportWidth - drawnW) / 2f + panX
        val top = (viewportHeight - drawnH) / 2f + panY
        val relX = tapX - left
        val relY = tapY - top
        if (relX < 0f || relX > drawnW || relY < 0f || relY > drawnH) {
            return null
        }
        return PcDisplayNormalizedPoint(
            normX = (relX / drawnW).toDouble().coerceIn(0.0, 1.0),
            normY = (relY / drawnH).toDouble().coerceIn(0.0, 1.0)
        )
    }
}

data class PcDisplayUiState(
    val isConnected: Boolean = false,
    val isStreaming: Boolean = false,
    val monitors: List<PcDisplayMonitorInfo> = emptyList(),
    val activeDisplayId: String? = null,
    val canInjectTouch: Boolean = false,
    val virtualDriverInstalled: Boolean = false,
    val latestBitmap: Bitmap? = null,
    val width: Int = 0,
    val height: Int = 0,
    val statusMessage: String = "Tap Start to cast a Windows monitor."
)

interface PcDisplayTransportBridge {
    fun activeHostName(): String?
    fun activeEndpointUrl(): String?
    fun activePinnedClient(): OkHttpClient?
    fun sendControlMessage(type: String, payload: JsonElement): Boolean
}

class PcDisplayController(
    private val bridge: PcDisplayTransportBridge
) {
    private val _uiState = MutableStateFlow(PcDisplayUiState())
    val uiState: StateFlow<PcDisplayUiState> = _uiState.asStateFlow()

    private val decodeScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    @Volatile
    private var activeSessionId: String? = null
    @Volatile
    private var activeWebSocket: WebSocket? = null

    fun onConnectionChanged(connected: Boolean) {
        if (!connected) {
            closeSocket()
            _uiState.value = PcDisplayUiState(isConnected = false, statusMessage = "Connect to a Windows PC first.")
        } else {
            _uiState.update { it.copy(isConnected = true) }
        }
    }

    fun requestStart(displayId: String = "", maxWidth: Int = 1280, targetFps: Int = 15, quality: Int = 72): Boolean {
        val sid = "req-${System.currentTimeMillis()}"
        _uiState.update { it.copy(statusMessage = "Requesting PC monitor cast...") }
        return bridge.sendControlMessage(
            MessageTypes.PC_DISPLAY_SESSION_REQUEST,
            ProtocolJson.json.encodeToJsonElement(
                PcDisplaySessionRequestPayload(sid, displayId, maxWidth, targetFps, quality)
            )
        )
    }

    fun stopCasting(reason: String = "Stopped on phone.") {
        val sid = activeSessionId
        closeSocket()
        if (sid != null) {
            bridge.sendControlMessage(
                MessageTypes.PC_DISPLAY_SESSION_STOP,
                ProtocolJson.json.encodeToJsonElement(PcDisplaySessionStopPayload(sid, reason))
            )
        }
        _uiState.update {
            it.copy(isStreaming = false, latestBitmap = null, statusMessage = reason)
        }
    }

    fun sendTouchInput(action: String, normX: Double, normY: Double): Boolean {
        val sid = activeSessionId ?: return false
        val dispId = _uiState.value.activeDisplayId ?: return false
        if (!_uiState.value.canInjectTouch) return false
        return bridge.sendControlMessage(
            MessageTypes.PC_DISPLAY_INPUT,
            ProtocolJson.json.encodeToJsonElement(
                PcDisplayInputPayload(sid, dispId, action, normX.coerceIn(0.0, 1.0), normY.coerceIn(0.0, 1.0))
            )
        )
    }

    fun handleControlMessage(type: String, payload: JsonElement?) {
        when (type) {
            MessageTypes.PC_DISPLAY_STATE -> {
                val st = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<PcDisplayStatePayload>(it) }.getOrNull()
                } ?: return
                _uiState.update {
                    it.copy(
                        isConnected = true,
                        monitors = st.monitors,
                        activeDisplayId = st.activeDisplayId ?: it.activeDisplayId,
                        canInjectTouch = st.canInjectTouch,
                        virtualDriverInstalled = st.virtualDriverInstalled,
                        statusMessage = if (st.isStreaming) "Streaming PC monitor ${st.width}x${st.height}" else it.statusMessage
                    )
                }
            }

            MessageTypes.PC_DISPLAY_SESSION_ACCEPT -> {
                val acc = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<PcDisplaySessionAcceptPayload>(it) }.getOrNull()
                } ?: return
                openBinaryStream(acc)
            }

            MessageTypes.PC_DISPLAY_SESSION_REJECT -> {
                val rej = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<PcDisplaySessionRejectPayload>(it) }.getOrNull()
                }
                closeSocket()
                _uiState.update {
                    it.copy(
                        isStreaming = false,
                        statusMessage = rej?.message ?: "PC display cast rejected."
                    )
                }
            }

            MessageTypes.PC_DISPLAY_SESSION_STOP -> {
                val stop = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<PcDisplaySessionStopPayload>(it) }.getOrNull()
                }
                closeSocket()
                _uiState.update {
                    it.copy(
                        isStreaming = false,
                        latestBitmap = null,
                        statusMessage = stop?.reason ?: "Stopped on PC."
                    )
                }
            }
        }
    }

    private fun openBinaryStream(acc: PcDisplaySessionAcceptPayload) {
        closeSocket()
        val client = bridge.activePinnedClient() ?: return
        val endpoint = bridge.activeEndpointUrl() ?: return
        val wsBase = if (endpoint.startsWith("wss://")) endpoint.substringBefore("/ws") else "wss://${endpoint.removePrefix("https://").substringBefore("/")}"
        val fullUrl = "$wsBase${acc.webSocketPath}"

        activeSessionId = acc.sessionId
        _uiState.update {
            it.copy(
                isStreaming = true,
                activeDisplayId = acc.displayId,
                width = acc.width,
                height = acc.height,
                statusMessage = "Connecting to ${acc.width}x${acc.height}..."
            )
        }

        val req = Request.Builder()
            .url(fullUrl)
            .addHeader(PcDisplayProtocolConstants.HEADER_SESSION, acc.sessionId)
            .addHeader(PcDisplayProtocolConstants.HEADER_TOKEN, acc.token)
            .build()

        activeWebSocket = client.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                _uiState.update { it.copy(statusMessage = "Viewing ${acc.width}x${acc.height}") }
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                if (webSocket !== activeWebSocket) return
                val raw = bytes.toByteArray()
                decodeScope.launch {
                    val pkt = PcDisplayBinaryProtocol.tryDecode(raw) ?: return@launch
                    val bmp = BitmapFactory.decodeByteArray(pkt.payload, 0, pkt.payload.size) ?: return@launch
                    _uiState.update {
                        it.copy(
                            isStreaming = true,
                            latestBitmap = bmp,
                            width = pkt.width,
                            height = pkt.height
                        )
                    }
                }
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (webSocket === activeWebSocket) {
                    activeWebSocket = null
                    _uiState.update { it.copy(isStreaming = false, statusMessage = "PC display stream closed.") }
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (webSocket === activeWebSocket) {
                    activeWebSocket = null
                    _uiState.update { it.copy(isStreaming = false, statusMessage = t.message ?: "Stream error.") }
                }
            }
        })
    }

    private fun closeSocket() {
        activeSessionId = null
        val ws = activeWebSocket
        activeWebSocket = null
        runCatching { ws?.close(1000, "Stopped") }
    }
}
