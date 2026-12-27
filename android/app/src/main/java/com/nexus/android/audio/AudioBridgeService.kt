package com.nexus.android.audio

import android.annotation.SuppressLint
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.AudioTrack
import android.media.MediaRecorder
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import com.nexus.android.R
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

class AudioBridgeService : Service() {
    companion object {
        const val ACTION_START_PC_TO_PHONE = "com.nexus.android.audio.START_PC_TO_PHONE"
        const val ACTION_START_PHONE_TO_PC = "com.nexus.android.audio.START_PHONE_TO_PC"
        const val ACTION_START_MIC_TO_PC = "com.nexus.android.audio.START_MIC_TO_PC"
        const val ACTION_STOP = "com.nexus.android.audio.STOP"

        const val EXTRA_SESSION_ID = "sessionId"
        const val EXTRA_TOKEN = "token"
        const val EXTRA_WS_URL = "wsUrl"
        const val EXTRA_RESULT_CODE = "resultCode"
        const val EXTRA_RESULT_DATA = "resultData"

        private const val CHANNEL_ID = "nexus_audio_bridge"
        private const val NOTIFICATION_ID = 4108
    }

    private var activeSessionId: String? = null
    private var activeMode: String? = null
    private var webSocket: WebSocket? = null
    private val running = AtomicBoolean(false)

    private var audioTrack: AudioTrack? = null
    private val playbackQueue = ArrayBlockingQueue<ByteArray>(48)
    private var playbackThread: Thread? = null

    private var mediaProjection: MediaProjection? = null
    private var audioRecord: AudioRecord? = null
    private var captureThread: Thread? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopBridge(notifyPeer = true, error = null)
                stopSelf()
                return START_NOT_STICKY
            }

            ACTION_START_PC_TO_PHONE -> {
                val sid = intent.getStringExtra(EXTRA_SESSION_ID) ?: return START_NOT_STICKY
                val tok = intent.getStringExtra(EXTRA_TOKEN) ?: return START_NOT_STICKY
                val url = intent.getStringExtra(EXTRA_WS_URL) ?: return START_NOT_STICKY
                startForegroundWithType(
                    mode = AudioBridgeProtocol.MODE_PC_TO_PHONE,
                    fgType = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK else 0
                )
                startPcToPhone(sid, tok, url)
            }

            ACTION_START_PHONE_TO_PC -> {
                val sid = intent.getStringExtra(EXTRA_SESSION_ID) ?: return START_NOT_STICKY
                val tok = intent.getStringExtra(EXTRA_TOKEN) ?: return START_NOT_STICKY
                val url = intent.getStringExtra(EXTRA_WS_URL) ?: return START_NOT_STICKY
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED)
                @Suppress("DEPRECATION")
                val resultData: Intent? = intent.getParcelableExtra(EXTRA_RESULT_DATA)
                if (resultCode != Activity.RESULT_OK || resultData == null) {
                    AudioBridgeController.sendState(sid, "denied", "Missing MediaProjection grant.")
                    stopSelf()
                    return START_NOT_STICKY
                }
                startForegroundWithType(
                    mode = AudioBridgeProtocol.MODE_PHONE_TO_PC,
                    fgType = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION else 0
                )
                startPhoneToPc(sid, tok, url, resultCode, resultData)
            }

            ACTION_START_MIC_TO_PC -> {
                val sid = intent.getStringExtra(EXTRA_SESSION_ID) ?: return START_NOT_STICKY
                val tok = intent.getStringExtra(EXTRA_TOKEN) ?: return START_NOT_STICKY
                val url = intent.getStringExtra(EXTRA_WS_URL) ?: return START_NOT_STICKY
                val micType = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
                } else {
                    0
                }
                startForegroundWithType(
                    mode = AudioBridgeProtocol.MODE_MIC_TO_PC,
                    fgType = micType
                )
                startMicToPc(sid, tok, url)
            }
        }
        return START_NOT_STICKY
    }

    private fun startForegroundWithType(mode: String, fgType: Int) {
        ensureNotificationChannel()
        val notif = buildNotification(mode)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && fgType != 0) {
            startForeground(NOTIFICATION_ID, notif, fgType)
        } else {
            startForeground(NOTIFICATION_ID, notif)
        }
    }

    private fun startPcToPhone(sessionId: String, token: String, wsUrl: String) {
        stopBridge(notifyPeer = false, error = null)
        activeSessionId = sessionId
        activeMode = AudioBridgeProtocol.MODE_PC_TO_PHONE
        running.set(true)

        val minBuf = AudioTrack.getMinBufferSize(
            AudioBridgeProtocol.SAMPLE_RATE,
            AudioFormat.CHANNEL_OUT_STEREO,
            AudioFormat.ENCODING_PCM_16BIT
        )
        // Use a larger jitter-resistant buffer so hotspot bursts never cause audible underruns.
        val bufferBytes = (minBuf * 4).coerceAtLeast(AudioBridgeProtocol.PCM_BYTES_PER_FRAME * 8)

        val track = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                    .build()
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setSampleRate(AudioBridgeProtocol.SAMPLE_RATE)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                    .build()
            )
            .setBufferSizeInBytes(bufferBytes)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .build()

        audioTrack = track
        track.play()

        playbackQueue.clear()
        playbackThread = Thread({
            runCatching { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_AUDIO) }
            var primed = false
            while (running.get()) {
                if (!primed) {
                    if (playbackQueue.size < 4) {
                        runCatching { Thread.sleep(10) }
                        continue
                    }
                    primed = true
                }
                val frame = runCatching { playbackQueue.poll(100, TimeUnit.MILLISECONDS) }.getOrNull()
                if (frame == null) {
                    primed = false
                    continue
                }
                runCatching { track.write(frame, 0, frame.size, AudioTrack.WRITE_BLOCKING) }
            }
        }, "NexusAudioPlayback").apply {
            isDaemon = true
            start()
        }

        connectWebSocket(sessionId, token, wsUrl, AudioBridgeProtocol.MODE_PC_TO_PHONE)
    }

    @SuppressLint("MissingPermission")
    private fun startPhoneToPc(
        sessionId: String,
        token: String,
        wsUrl: String,
        resultCode: Int,
        resultData: Intent
    ) {
        stopBridge(notifyPeer = false, error = null)
        activeSessionId = sessionId
        activeMode = AudioBridgeProtocol.MODE_PHONE_TO_PC
        running.set(true)

        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            stopBridge(notifyPeer = true, error = "Android 10+ required for playback audio capture.")
            stopSelf()
            return
        }

        val mgr = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val projection = mgr.getMediaProjection(resultCode, resultData)
        if (projection == null) {
            stopBridge(notifyPeer = true, error = "Unable to acquire MediaProjection.")
            stopSelf()
            return
        }
        mediaProjection = projection

        val captureConfig = AudioPlaybackCaptureConfiguration.Builder(projection)
            .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
            .addMatchingUsage(AudioAttributes.USAGE_GAME)
            .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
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
        connectWebSocket(sessionId, token, wsUrl, AudioBridgeProtocol.MODE_PHONE_TO_PC)

        val seq = AtomicInteger(0)
        record.startRecording()
        captureThread = Thread({
            val buf = ByteArray(AudioBridgeProtocol.PCM_BYTES_PER_FRAME)
            while (running.get()) {
                var offset = 0
                while (offset < buf.size && running.get()) {
                    val read = record.read(buf, offset, buf.size - offset, AudioRecord.READ_BLOCKING)
                    if (read <= 0) break
                    offset += read
                }
                if (offset == buf.size) {
                    val ws = webSocket ?: continue
                    if (ws.queueSize() > 131_072L) continue
                    val packet = AudioBridgeProtocol.encodePacket(
                        direction = AudioBridgeProtocol.DIRECTION_PHONE_TO_PC,
                        sequence = seq.incrementAndGet(),
                        pcmPayload = buf
                    )
                    ws.send(packet.toByteString())
                }
            }
        }, "NexusAudioCapture").apply {
            isDaemon = true
            start()
        }
    }

    @SuppressLint("MissingPermission")
    private fun startMicToPc(sessionId: String, token: String, wsUrl: String) {
        stopBridge(notifyPeer = false, error = null)
        activeSessionId = sessionId
        activeMode = AudioBridgeProtocol.MODE_MIC_TO_PC
        running.set(true)

        val minBuf = AudioRecord.getMinBufferSize(
            AudioBridgeProtocol.SAMPLE_RATE,
            AudioFormat.CHANNEL_IN_MONO,
            AudioFormat.ENCODING_PCM_16BIT
        ).coerceAtLeast(AudioBridgeProtocol.MONO_PCM_BYTES_PER_FRAME * 4)

        val record = runCatching {
            AudioRecord.Builder()
                .setAudioSource(MediaRecorder.AudioSource.MIC)
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(AudioBridgeProtocol.SAMPLE_RATE)
                        .setChannelMask(AudioFormat.CHANNEL_IN_MONO)
                        .build()
                )
                .setBufferSizeInBytes(minBuf)
                .build()
        }.getOrNull()

        if (record == null || record.state != AudioRecord.STATE_INITIALIZED) {
            runCatching { record?.release() }
            stopBridge(notifyPeer = true, error = "Unable to access phone microphone.")
            stopSelf()
            return
        }

        audioRecord = record
        connectWebSocket(sessionId, token, wsUrl, AudioBridgeProtocol.MODE_MIC_TO_PC)

        val seq = AtomicInteger(0)
        record.startRecording()
        captureThread = Thread({
            val monoBuf = ByteArray(AudioBridgeProtocol.MONO_PCM_BYTES_PER_FRAME)
            val stereoBuf = ByteArray(AudioBridgeProtocol.PCM_BYTES_PER_FRAME)
            while (running.get()) {
                var offset = 0
                while (offset < monoBuf.size && running.get()) {
                    val read = record.read(monoBuf, offset, monoBuf.size - offset, AudioRecord.READ_BLOCKING)
                    if (read <= 0) break
                    offset += read
                }
                if (offset == monoBuf.size) {
                    val ws = webSocket ?: continue
                    if (ws.queueSize() > 131_072L) continue
                    val stereoLen = AudioBridgeProtocol.monoToStereoPcm16(monoBuf, monoBuf.size, stereoBuf)
                    if (stereoLen > 0) {
                        val packet = AudioBridgeProtocol.encodePacket(
                            direction = AudioBridgeProtocol.DIRECTION_MIC_TO_PC,
                            sequence = seq.incrementAndGet(),
                            pcmPayload = stereoBuf,
                            payloadLength = stereoLen
                        )
                        ws.send(packet.toByteString())
                    }
                }
            }
        }, "NexusMicCapture").apply {
            isDaemon = true
            start()
        }
    }

    private fun connectWebSocket(sessionId: String, token: String, wsUrl: String, mode: String) {
        val baseClient = AudioBridgeController.activePinnedOkHttpClient()
        if (baseClient == null) {
            stopBridge(notifyPeer = true, error = "PC connection is not active.")
            stopSelf()
            return
        }

        val client = baseClient.newBuilder()
            .pingInterval(15, TimeUnit.SECONDS)
            .build()

        val request = Request.Builder()
            .url(wsUrl)
            .header(AudioBridgeProtocol.HEADER_SESSION, sessionId)
            .header(AudioBridgeProtocol.HEADER_TOKEN, token)
            .build()

        webSocket = client.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                if (this@AudioBridgeService.webSocket !== webSocket || !running.get()) return
                AudioBridgeController.sendAccept(sessionId, mode)
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                if (this@AudioBridgeService.webSocket !== webSocket || !running.get() || mode != AudioBridgeProtocol.MODE_PC_TO_PHONE) return
                val parsed = AudioBridgeProtocol.tryParsePacket(bytes.toByteArray()) ?: return
                if (parsed.first.direction != AudioBridgeProtocol.DIRECTION_PC_TO_PHONE) return
                while (playbackQueue.remainingCapacity() == 0) {
                    playbackQueue.poll()
                }
                playbackQueue.offer(parsed.second)
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (this@AudioBridgeService.webSocket !== webSocket) return
                if (running.get()) {
                    stopBridge(notifyPeer = false, error = null)
                    stopSelf()
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (this@AudioBridgeService.webSocket !== webSocket) return
                if (running.get()) {
                    stopBridge(notifyPeer = true, error = t.message ?: "Audio stream failed.")
                    stopSelf()
                }
            }
        })
    }

    private fun stopBridge(notifyPeer: Boolean, error: String?) {
        val sid = activeSessionId
        running.set(false)
        activeSessionId = null
        activeMode = null

        runCatching { webSocket?.close(1000, "Stopped") }
        webSocket = null

        runCatching { playbackThread?.join(500) }
        playbackThread = null
        playbackQueue.clear()
        runCatching {
            audioTrack?.stop()
            audioTrack?.release()
        }
        audioTrack = null

        runCatching { captureThread?.join(500) }
        captureThread = null
        runCatching {
            audioRecord?.stop()
            audioRecord?.release()
        }
        audioRecord = null
        runCatching { mediaProjection?.stop() }
        mediaProjection = null

        if (notifyPeer && sid != null) {
            AudioBridgeController.sendStop(sid, error)
        }
    }

    private fun ensureNotificationChannel() {
        val mgr = getSystemService(NOTIFICATION_SERVICE) as NotificationManager
        val channel = NotificationChannel(
            CHANNEL_ID,
            "Audio streaming",
            NotificationManager.IMPORTANCE_LOW
        )
        mgr.createNotificationChannel(channel)
    }

    private fun buildNotification(mode: String): Notification {
        val stopIntent = Intent(this, AudioBridgeService::class.java).apply { action = ACTION_STOP }
        val stopPending = PendingIntent.getService(
            this,
            0,
            stopIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val title = when (mode) {
            AudioBridgeProtocol.MODE_PC_TO_PHONE -> "Phone as speaker"
            AudioBridgeProtocol.MODE_MIC_TO_PC -> "Phone microphone"
            else -> "Phone sound on PC"
        }
        val text = when (mode) {
            AudioBridgeProtocol.MODE_PC_TO_PHONE -> "Playing PC audio on this phone"
            AudioBridgeProtocol.MODE_MIC_TO_PC -> "Streaming phone mic to PC speaker"
            else -> "Streaming phone audio to PC"
        }
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nexus_notification)
            .setContentTitle(title)
            .setContentText(text)
            .setOngoing(true)
            .addAction(0, "Stop", stopPending)
            .build()
    }

    override fun onDestroy() {
        stopBridge(notifyPeer = true, error = null)
        super.onDestroy()
    }
}
