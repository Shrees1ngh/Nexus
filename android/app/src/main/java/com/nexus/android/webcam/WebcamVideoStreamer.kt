package com.nexus.android.webcam

import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString.Companion.toByteString
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * Dedicated authenticated binary WSS video streamer implementing [EncodedFrameConsumer].
 *
 * Keeps high-bandwidth H.264 video completely separate from the Nexus JSON control plane.
 * Uses an independent pinned TLS [OkHttpClient] per connection attempt so `/ws` control
 * reconnects never shut down the active video dispatcher, and guards callbacks by socket
 * instance so stale sockets closing asynchronously never disrupt newer attempts.
 */
class WebcamVideoStreamer(
    private val clientProvider: () -> OkHttpClient?,
    private val ownsClient: Boolean = false,
    private val maxQueuedBytes: Long = 256L * 1024L,
    private val onQueueSample: (queuedBytes: Long) -> Unit = {},
    private val onKeyframeNeeded: () -> Unit = {},
    private val onStateChanged: (connected: Boolean, error: String?) -> Unit = { _, _ -> }
) : EncodedFrameConsumer {
    constructor(
        client: OkHttpClient,
        maxQueuedBytes: Long = 256L * 1024L,
        onQueueSample: (queuedBytes: Long) -> Unit = {},
        onKeyframeNeeded: () -> Unit = {},
        onStateChanged: (connected: Boolean, error: String?) -> Unit = { _, _ -> }
    ) : this(
        clientProvider = { client },
        ownsClient = false,
        maxQueuedBytes = maxQueuedBytes,
        onQueueSample = onQueueSample,
        onKeyframeNeeded = onKeyframeNeeded,
        onStateChanged = onStateChanged
    )

    private val stateLock = Any()
    @Volatile
    private var webSocket: WebSocket? = null
    @Volatile
    private var ownedVideoClient: OkHttpClient? = null
    private val connected = AtomicBoolean(false)
    private val awaitingKeyFrame = AtomicBoolean(false)
    private val packetsSent = AtomicLong(0)
    private val bytesSent = AtomicLong(0)
    private val closeExecutor = Executors.newCachedThreadPool { r ->
        Thread(r, "nexus-webcam-ws-close").apply { isDaemon = true }
    }

    fun connect(baseWssUrl: String, sessionId: String, sessionToken: String) {
        disconnect()

        val baseClient = clientProvider()
        if (baseClient == null) {
            onStateChanged(false, "Trusted PC connection unavailable for video stream.")
            return
        }

        val wsUrl = buildVideoUrl(baseWssUrl)
        val request = Request.Builder()
            .url(wsUrl)
            .header(HEADER_SESSION_ID, sessionId)
            .header(HEADER_SESSION_TOKEN, sessionToken)
            .build()

        val videoClient = baseClient.newBuilder()
            .pingInterval(15, TimeUnit.SECONDS)
            .writeTimeout(0, TimeUnit.SECONDS)
            .build()

        var createdSocket: WebSocket? = null
        val listener = object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                if (this@WebcamVideoStreamer.webSocket !== webSocket) return
                connected.set(true)
                awaitingKeyFrame.set(true)
                android.util.Log.i("Nexus", "[Webcam] Video socket connected.")
                onStateChanged(true, null)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (this@WebcamVideoStreamer.webSocket !== webSocket) return
                connected.set(false)
                val msg = t.message ?: "Video stream connection failed."
                android.util.Log.i("Nexus", "[Webcam] Video socket failure: $msg")
                onStateChanged(false, msg)
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                // Answer the PC's close frame; without this OkHttp never calls onClosed.
                webSocket.close(1000, null)
                if (this@WebcamVideoStreamer.webSocket !== webSocket) return
                connected.set(false)
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (this@WebcamVideoStreamer.webSocket !== webSocket) return
                connected.set(false)
                android.util.Log.i("Nexus", "[Webcam] Video socket closed ($code: $reason).")
                onStateChanged(false, if (code == 1000) null else "Video stream closed ($code): $reason")
            }
        }

        synchronized(stateLock) {
            ownedVideoClient = if (ownsClient) videoClient else null
            createdSocket = videoClient.newWebSocket(request, listener)
            webSocket = createdSocket
        }
    }

    override fun onEncodedFrame(frame: EncodedVideoAccessUnit): Boolean {
        val ws = webSocket ?: return false
        if (!connected.get()) return false

        val queued = ws.queueSize()
        onQueueSample(queued)

        // Never drop codec config (SPS/PPS).
        if (frame.isCodecConfig) {
            return sendPacket(ws, frame)
        }

        // After any drop, skip dependent P-frames until a fresh KeyFrame arrives.
        if (awaitingKeyFrame.get()) {
            if (!frame.isKeyFrame) return false
            awaitingKeyFrame.set(false)
        }

        // Prevent head-of-line latency growth on slow LAN links, giving keyframes slight headroom.
        val limit = if (frame.isKeyFrame) maxQueuedBytes + 128L * 1024L else maxQueuedBytes
        if (queued > limit) {
            if (awaitingKeyFrame.compareAndSet(false, true)) {
                onKeyframeNeeded()
            }
            return false
        }

        return sendPacket(ws, frame)
    }

    private fun sendPacket(ws: WebSocket, frame: EncodedVideoAccessUnit): Boolean {
        val packet = WebcamBinaryProtocol.encode(frame)
        val sent = ws.send(packet.toByteString())
        if (sent) {
            packetsSent.incrementAndGet()
            bytesSent.addAndGet(packet.size.toLong())
        }
        return sent
    }

    fun isConnected(): Boolean = connected.get()
    fun totalPacketsSent(): Long = packetsSent.get()
    fun totalBytesSent(): Long = bytesSent.get()

    fun disconnect() {
        val oldSocket: WebSocket?
        val oldClient: OkHttpClient?
        synchronized(stateLock) {
            connected.set(false)
            oldSocket = webSocket
            oldClient = ownedVideoClient
            webSocket = null
            ownedVideoClient = null
            packetsSent.set(0)
            bytesSent.set(0)
        }
        if (oldSocket != null || oldClient != null) {
            runCatching {
                closeExecutor.execute {
                    runCatching { oldSocket?.close(1000, "Webcam stopped") }
                    runCatching { oldClient?.dispatcher?.executorService?.shutdown() }
                    runCatching { oldClient?.connectionPool?.evictAll() }
                }
            }
        }
    }

    companion object {
        const val HEADER_SESSION_ID = "X-Nexus-Webcam-Session"
        const val HEADER_SESSION_TOKEN = "X-Nexus-Webcam-Token"

        fun buildVideoUrl(baseWssUrl: String): String {
            val base = baseWssUrl.substringBefore("/ws").trimEnd('/')
            return "$base${WebcamBinaryProtocol.WS_VIDEO_PATH}"
        }
    }
}
