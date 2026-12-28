package com.nexus.android.screen

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Process
import android.view.Display
import android.view.WindowManager
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.nexus.android.MainActivity
import com.nexus.android.R
import com.nexus.android.audio.AudioBridgeProtocol
import com.nexus.android.protocol.ScreenMirrorBinaryProtocol
import com.nexus.android.protocol.ScreenMirrorProtocolConstants
import com.nexus.android.webcam.H264SurfaceEncoder
import com.nexus.android.webcam.WebcamVideoConfig
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString.Companion.toByteString
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlin.math.max
import kotlin.math.roundToInt

class ScreenMirrorService : Service() {
    companion object {
        const val ACTION_START = "com.nexus.android.screen.START"
        const val ACTION_STOP = "com.nexus.android.screen.STOP"

        const val EXTRA_SESSION_ID = "sessionId"
        const val EXTRA_TOKEN = "token"
        const val EXTRA_WS_URL = "wsUrl"
        const val EXTRA_GENERATION = "generation"
        const val EXTRA_MAX_LONG_EDGE = "maxLongEdge"
        const val EXTRA_TARGET_FPS = "targetFps"
        const val EXTRA_BITRATE_BPS = "bitrateBps"
        const val EXTRA_INCLUDE_AUDIO = "includeAudio"
        const val EXTRA_RESULT_CODE = "resultCode"
        const val EXTRA_RESULT_DATA = "resultData"

        private const val CHANNEL_ID = "nexus_screen_mirror"
        private const val NOTIFICATION_ID = 4112
    }

    private val running = AtomicBoolean(false)
    private val socketOpened = AtomicBoolean(false)
    private var activeSessionId: String? = null
    private var mediaProjection: MediaProjection? = null
    private var projectionCallback: MediaProjection.Callback? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var encoder: H264SurfaceEncoder? = null
    private var encoderThread: HandlerThread? = null
    private var audioRecord: AudioRecord? = null
    private var audioCaptureThread: Thread? = null
    @Volatile
    private var webSocket: WebSocket? = null
    @Volatile
    private var latestCodecConfigPacket: ByteArray? = null
    private var senderThread: Thread? = null
    private val sendQueue = ArrayBlockingQueue<ByteArray>(32)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopMirror(notifyPeer = true, reason = "Stopped on phone.")
                stopSelf()
                return START_NOT_STICKY
            }

            ACTION_START -> {
                val sid = intent.getStringExtra(EXTRA_SESSION_ID) ?: return START_NOT_STICKY
                val tok = intent.getStringExtra(EXTRA_TOKEN) ?: return START_NOT_STICKY
                val url = intent.getStringExtra(EXTRA_WS_URL) ?: return START_NOT_STICKY
                val gen = intent.getLongExtra(EXTRA_GENERATION, 1L)
                val maxLong = intent.getIntExtra(EXTRA_MAX_LONG_EDGE, 1280)
                val fps = intent.getIntExtra(EXTRA_TARGET_FPS, 30)
                val bitrate = intent.getIntExtra(EXTRA_BITRATE_BPS, 4_000_000)
                val includeAudio = intent.getBooleanExtra(EXTRA_INCLUDE_AUDIO, true)
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED)
                @Suppress("DEPRECATION")
                val resultData: Intent? = intent.getParcelableExtra(EXTRA_RESULT_DATA)

                if (resultCode != Activity.RESULT_OK || resultData == null) {
                    ScreenMirrorController.sendReject(sid, "missing_consent", "Missing MediaProjection grant.")
                    stopSelf()
                    return START_NOT_STICKY
                }

                // Android 14+ requirement: MUST enter foreground service BEFORE getMediaProjection.
                ensureChannel()
                val notif = buildNotification()
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    startForeground(NOTIFICATION_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
                } else {
                    startForeground(NOTIFICATION_ID, notif)
                }

                startMirrorPipeline(sid, tok, url, gen, maxLong, fps, bitrate, includeAudio, resultCode, resultData)
            }
        }
        return START_NOT_STICKY
    }

    private fun startMirrorPipeline(
        sessionId: String,
        token: String,
        wsUrl: String,
        streamGen: Long,
        maxLongEdge: Int,
        fps: Int,
        bitrateBps: Int,
        includeAudio: Boolean,
        resultCode: Int,
        resultData: Intent
    ) {
        stopMirror(notifyPeer = false, reason = null)
        activeSessionId = sessionId
        running.set(true)

        val mgr = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val projection = mgr.getMediaProjection(resultCode, resultData)
        if (projection == null) {
            ScreenMirrorController.sendReject(sessionId, "projection_failed", "Unable to acquire screen projection.")
            stopSelf()
            return
        }
        mediaProjection = projection

        val thread = HandlerThread("NexusScreenEncoder").apply { start() }
        encoderThread = thread
        val handler = Handler(thread.looper)

        val cb = object : MediaProjection.Callback() {
            override fun onStop() {
                if (running.get()) {
                    stopMirror(notifyPeer = true, reason = "System screen capture ended.")
                    stopSelf()
                }
            }
        }
        projectionCallback = cb
        // Android 14+ requirement: MUST register Callback BEFORE createVirtualDisplay.
        projection.registerCallback(cb, handler)

        val (targetW, targetH, densityDpi) = resolveAlignedCaptureSize(maxLongEdge)
        val encConfig = WebcamVideoConfig(
            width = targetW,
            height = targetH,
            fps = fps,
            bitrateBps = bitrateBps,
            keyframeIntervalSeconds = 1
        )

        val enc = H264SurfaceEncoder(
            sessionId = sessionId,
            streamGeneration = streamGen,
            config = encConfig,
            rotationProvider = { 0 },
            callbackHandler = handler,
            onAccessUnit = { unit ->
                if (!running.get()) return@H264SurfaceEncoder
                var flags = ScreenMirrorProtocolConstants.FLAG_NONE
                if (unit.isKeyFrame) flags = flags or ScreenMirrorProtocolConstants.FLAG_KEY_FRAME
                if (unit.isCodecConfig) flags = flags or ScreenMirrorProtocolConstants.FLAG_CODEC_CONFIG

                val packet = ScreenMirrorBinaryProtocol.encode(
                    ScreenMirrorBinaryProtocol.FramePacket(
                        streamGeneration = unit.streamGeneration,
                        sequenceNumber = unit.sequenceNumber,
                        presentationTimeUs = unit.presentationTimeUs,
                        width = unit.width,
                        height = unit.height,
                        rotationDegrees = 0,
                        codecConfigVersion = unit.codecConfigVersion,
                        flags = flags,
                        payload = unit.payload
                    )
                )
                if (unit.isCodecConfig) {
                    latestCodecConfigPacket = packet
                }
                if (!sendQueue.offer(packet)) {
                    // Drop oldest frame under saturation, but preserve codec config in latestCodecConfigPacket.
                    sendQueue.poll()
                    sendQueue.offer(packet)
                }
            },
            onError = { msg ->
                ScreenMirrorController.sendState(sessionId, "error", targetW, targetH, fps, streamGen, msg)
                stopMirror(notifyPeer = false, reason = msg)
                stopSelf()
            }
        )
        encoder = enc

        val surface = runCatching { enc.start() }.getOrElse { ex ->
            ScreenMirrorController.sendState(sessionId, "error", targetW, targetH, fps, streamGen, "Encoder failed: ${ex.message}")
            stopMirror(notifyPeer = false, reason = ex.message)
            stopSelf()
            return
        }

        ScreenMirrorController.attachKeyframeHandler { enc.requestSyncFrame() }

        val vd = projection.createVirtualDisplay(
            "NexusScreenMirror",
            targetW,
            targetH,
            densityDpi,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
            surface,
            null,
            handler
        )
        if (vd == null) {
            ScreenMirrorController.sendState(sessionId, "error", targetW, targetH, fps, streamGen, "Failed to create VirtualDisplay.")
            stopMirror(notifyPeer = false, reason = "VirtualDisplay failed")
            stopSelf()
            return
        }
        virtualDisplay = vd

        ScreenMirrorController.onConsentApproved(sessionId, token, targetW, targetH, fps, streamGen, applicationContext)
        connectSocketAndPump(sessionId, token, wsUrl, targetW, targetH, fps, streamGen)

        if (includeAudio &&
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
        ) {
            runCatching { startAudioPlaybackCapture(projection) }
                .onFailure { ScreenMirrorController.setAudioStreaming(false) }
        } else {
            ScreenMirrorController.setAudioStreaming(false)
        }
    }

    @SuppressLint("MissingPermission")
    private fun startAudioPlaybackCapture(projection: MediaProjection) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return
        val captureConfig = AudioPlaybackCaptureConfiguration.Builder(projection)
            .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
            .addMatchingUsage(AudioAttributes.USAGE_GAME)
            .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
            .excludeUid(Process.myUid())
            .build()

        val format = AudioFormat.Builder()
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .setSampleRate(AudioBridgeProtocol.SAMPLE_RATE)
            .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
            .build()

        val minBuf = AudioRecord.getMinBufferSize(
            AudioBridgeProtocol.SAMPLE_RATE,
            AudioFormat.CHANNEL_IN_STEREO,
            AudioFormat.ENCODING_PCM_16BIT
        ).coerceAtLeast(AudioBridgeProtocol.PCM_BYTES_PER_FRAME * 4)

        val record = AudioRecord.Builder()
            .setAudioFormat(format)
            .setBufferSizeInBytes(minBuf)
            .setAudioPlaybackCaptureConfig(captureConfig)
            .build()

        audioRecord = record
        record.startRecording()
        ScreenMirrorController.setAudioStreaming(true)
        android.util.Log.i("Nexus", "[MirrorAudio] AudioPlaybackCapture started (state=${record.recordingState}).")

        val seq = AtomicInteger(0)
        audioCaptureThread = Thread({
            val buf = ByteArray(AudioBridgeProtocol.PCM_BYTES_PER_FRAME)
            while (running.get()) {
                var offset = 0
                while (offset < buf.size && running.get()) {
                    val read = record.read(buf, offset, buf.size - offset, AudioRecord.READ_BLOCKING)
                    if (read <= 0) break
                    offset += read
                }
                if (offset == buf.size && socketOpened.get()) {
                    val ws = webSocket ?: continue
                    // Give audio higher queue headroom than video so video spikes never starve sound.
                    if (ws.queueSize() > 1_048_576L) continue
                    val packet = AudioBridgeProtocol.encodePacket(
                        direction = AudioBridgeProtocol.DIRECTION_PHONE_TO_PC,
                        sequence = seq.incrementAndGet(),
                        pcmPayload = buf
                    )
                    runCatching { ws.send(packet.toByteString()) }
                }
            }
        }, "NexusMirrorAudioCapture").apply {
            isDaemon = true
            start()
        }
    }

    private fun connectSocketAndPump(
        sessionId: String,
        token: String,
        wsUrl: String,
        width: Int,
        height: Int,
        fps: Int,
        streamGen: Long
    ) {
        val baseClient = ScreenMirrorController.activePinnedClient()
        if (baseClient == null) {
            ScreenMirrorController.sendState(sessionId, "error", width, height, fps, streamGen, "No pinned connection active.")
            stopSelf()
            return
        }

        // Use an independent derived OkHttpClient so /ws control reconnects never abort /ws/screen.
        val client = baseClient.newBuilder()
            .pingInterval(15, TimeUnit.SECONDS)
            .writeTimeout(0, TimeUnit.SECONDS)
            .build()

        val maxAttempts = 6
        socketOpened.set(false)

        fun openAttempt(attempt: Int) {
            if (!running.get() || activeSessionId != sessionId) return
            socketOpened.set(false)
            val req = Request.Builder()
                .url(wsUrl)
                .addHeader(ScreenMirrorProtocolConstants.HEADER_SESSION, sessionId)
                .addHeader(ScreenMirrorProtocolConstants.HEADER_TOKEN, token)
                .build()

            webSocket = client.newWebSocket(req, object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    if (this@ScreenMirrorService.webSocket !== webSocket) return
                    // Clear pre-handshake delta backlog and send fresh SPS/PPS + IDR keyframe in order.
                    sendQueue.clear()
                    latestCodecConfigPacket?.let { sendQueue.offer(it) }
                    socketOpened.set(true)
                    encoder?.requestSyncFrame()
                    ScreenMirrorController.sendState(sessionId, "streaming", width, height, fps, streamGen)
                }

                override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                    // Answer the PC's close frame cleanly so OkHttp delivers onClosed immediately.
                    webSocket.close(1000, null)
                    if (this@ScreenMirrorService.webSocket === webSocket) {
                        socketOpened.set(false)
                    }
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                    if (running.get() && this@ScreenMirrorService.webSocket === webSocket) {
                        stopMirror(notifyPeer = false, reason = "Windows closed mirror stream.")
                        stopSelf()
                    }
                }

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    if (this@ScreenMirrorService.webSocket !== webSocket) return
                    if (!running.get() || activeSessionId != sessionId) return
                    // Retry brief 401/handshake race while Windows finishes reading SCREEN_MIRROR_SESSION_ACCEPT.
                    if (!socketOpened.get() && attempt < maxAttempts) {
                        val mainHandler = Handler(mainLooper)
                        mainHandler.postDelayed({ openAttempt(attempt + 1) }, 160L * attempt)
                        return
                    }
                    ScreenMirrorController.sendState(
                        sessionId,
                        "error",
                        width,
                        height,
                        fps,
                        streamGen,
                        t.message ?: "Mirror socket failed (${response?.code ?: 0})."
                    )
                    stopMirror(notifyPeer = false, reason = t.message)
                    stopSelf()
                }
            })
        }

        sendQueue.clear()
        // Give the control WSS frame (SESSION_ACCEPT) a tiny head start before upgrading /ws/screen.
        Handler(mainLooper).postDelayed({ openAttempt(1) }, 75L)

        senderThread = Thread({
            var awaitingKeyframe = false
            while (running.get()) {
                if (!socketOpened.get()) {
                    awaitingKeyframe = false
                    runCatching { Thread.sleep(25) }
                    continue
                }
                val frame = runCatching { sendQueue.poll(100, TimeUnit.MILLISECONDS) }.getOrNull() ?: continue
                val ws = webSocket ?: continue
                val isCodecConfig = frame === latestCodecConfigPacket
                if (!isCodecConfig && ws.queueSize() > 262_144L) {
                    // Drop delta frames under hotspot congestion to prevent queue bloat and keep audio fluid.
                    if (!awaitingKeyframe) {
                        awaitingKeyframe = true
                        encoder?.requestSyncFrame()
                    }
                    continue
                }
                awaitingKeyframe = false
                ws.send(frame.toByteString())
            }
        }, "NexusScreenMirrorSender").apply {
            isDaemon = true
            start()
        }
    }

    private fun resolveAlignedCaptureSize(maxLongEdge: Int): Triple<Int, Int, Int> {
        val displayMgr = getSystemService(DISPLAY_SERVICE) as? DisplayManager
            ?: getSystemService(DisplayManager::class.java)
        val defaultDisplay = displayMgr?.getDisplay(Display.DEFAULT_DISPLAY)
        val (rawW, rawH, dpi) = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && defaultDisplay != null) {
            val displayCtx = createDisplayContext(defaultDisplay)
            val wm = displayCtx.getSystemService(WindowManager::class.java)
            val bounds = wm.currentWindowMetrics.bounds
            val density = displayCtx.resources.displayMetrics.densityDpi
            Triple(bounds.width().coerceAtLeast(320), bounds.height().coerceAtLeast(320), density)
        } else {
            val dm = resources.displayMetrics
            Triple(dm.widthPixels.coerceAtLeast(320), dm.heightPixels.coerceAtLeast(320), dm.densityDpi)
        }

        val longSide = max(rawW, rawH).toDouble()
        val scale = if (longSide > maxLongEdge) maxLongEdge / longSide else 1.0
        val alignedW = (((rawW * scale) / 16.0).roundToInt() * 16).coerceIn(320, ScreenMirrorProtocolConstants.MAX_WIDTH)
        val alignedH = (((rawH * scale) / 16.0).roundToInt() * 16).coerceIn(320, ScreenMirrorProtocolConstants.MAX_HEIGHT)
        return Triple(alignedW, alignedH, dpi.coerceAtLeast(120))
    }

    private fun stopMirror(notifyPeer: Boolean, reason: String?) {
        ScreenMirrorController.revokeControl(activeSessionId)
        running.set(false)
        socketOpened.set(false)
        ScreenMirrorController.setAudioStreaming(false)
        ScreenMirrorController.attachKeyframeHandler(null)
        latestCodecConfigPacket = null

        val sid = activeSessionId
        activeSessionId = null

        runCatching { audioRecord?.stop() }
        runCatching { audioRecord?.release() }
        audioRecord = null
        runCatching { audioCaptureThread?.interrupt() }
        audioCaptureThread = null

        runCatching { webSocket?.close(1000, reason ?: "Stopped") }
        webSocket = null

        runCatching { senderThread?.interrupt() }
        senderThread = null
        sendQueue.clear()

        runCatching { virtualDisplay?.release() }
        virtualDisplay = null

        runCatching { encoder?.stopAndRelease() }
        encoder = null

        val proj = mediaProjection
        val cb = projectionCallback
        mediaProjection = null
        projectionCallback = null
        if (proj != null) {
            if (cb != null) runCatching { proj.unregisterCallback(cb) }
            runCatching { proj.stop() }
        }

        runCatching { encoderThread?.quitSafely() }
        encoderThread = null

        if (notifyPeer && sid != null) {
            ScreenMirrorController.sendState(sid, "idle", reason = reason)
        }
    }

    override fun onDestroy() {
        stopMirror(notifyPeer = false, reason = null)
        super.onDestroy()
    }

    private fun ensureChannel() {
        val manager = getSystemService(NotificationManager::class.java) ?: return
        if (manager.getNotificationChannel(CHANNEL_ID) != null) return
        val ch = NotificationChannel(
            CHANNEL_ID,
            "Screen Mirroring",
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = "Active wireless screen mirroring to your Windows PC."
            setSound(null, null)
        }
        manager.createNotificationChannel(ch)
    }

    private fun buildNotification(): Notification {
        val openIntent = PendingIntent.getActivity(
            this,
            4113,
            Intent(this, MainActivity::class.java).apply {
                `package` = packageName
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val stopIntent = PendingIntent.getService(
            this,
            4114,
            Intent(this, ScreenMirrorService::class.java).apply {
                `package` = packageName
                action = ACTION_STOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nexus_notification)
            .setContentTitle("Screen mirroring active")
            .setContentText("Sharing screen securely to Windows")
            .setOngoing(true)
            .setContentIntent(openIntent)
            .addAction(0, "Stop mirroring", stopIntent)
            .build()
    }
}
