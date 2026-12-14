package com.nexus.android.webcam

import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString.Companion.toByteString
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * Dedicated authenticated binary WSS video streamer implementing [EncodedFrameConsumer].
 *
 * Keeps high-bandwidth H.264 video completely separate from the Nexus JSON control plane.
 * Uses the existing pinned TLS [OkHttpClient] factory for certificate pinning and never
 * blocks Camera2 or MediaCodec callbacks on network writes.
 */
class WebcamVideoStreamer(
    private val client: OkHttpClient,
    private val maxQueuedBytes: Long = 2L * 1024L * 1024L,
    private val onStateChanged: (connected: Boolean, error: String?) -> Unit = { _, _ -> }
) : EncodedFrameConsumer {
    private var webSocket: WebSocket? = null
    private val connected = AtomicBoolean(false)
    private val packetsSent = AtomicLong(0)
    private val bytesSent = AtomicLong(0)

    fun connect(baseWssUrl: String, sessionId: String, sessionToken: String) {
        disconnect()

        val wsUrl = buildVideoUrl(baseWssUrl)
        val request = Request.Builder()
            .url(wsUrl)
            .header(HEADER_SESSION_ID, sessionId)
            .header(HEADER_SESSION_TOKEN, sessionToken)
            .build()

        val videoClient = client.newBuilder()
            .pingInterval(15, TimeUnit.SECONDS)
            .build()

        webSocket = videoClient.newWebSocket(
            request,
            object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    connected.set(true)
                    onStateChanged(true, null)
                }

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    connected.set(false)
                    onStateChanged(false, t.message ?: "Video stream connection failed.")
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                    connected.set(false)
                    onStateChanged(false, if (code == 1000) null else "Video stream closed ($code): $reason")
                }
            }
        )
    }

    override fun onEncodedFrame(frame: EncodedVideoAccessUnit): Boolean {
        val ws = webSocket ?: return false
        if (!connected.get()) return false

        // Prevent head-of-line latency growth on slow LAN links.
        if (ws.queueSize() > maxQueuedBytes) {
            return false
        }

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
        connected.set(false)
        runCatching { webSocket?.close(1000, "Webcam stopped") }
        webSocket = null
        packetsSent.set(0)
        bytesSent.set(0)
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
