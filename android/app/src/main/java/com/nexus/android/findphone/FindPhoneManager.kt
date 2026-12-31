package com.nexus.android.findphone

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.media.AudioAttributes
import android.media.AudioManager
import android.media.MediaPlayer
import android.media.RingtoneManager
import android.os.Build
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import androidx.core.app.NotificationCompat
import com.nexus.android.MainActivity
import com.nexus.android.R
import com.nexus.android.protocol.FindPhoneAckStatuses
import com.nexus.android.protocol.FindPhoneActions
import com.nexus.android.protocol.FindPhoneCommandAckPayload
import com.nexus.android.protocol.FindPhoneCommandPayload
import com.nexus.android.protocol.FindPhonePeer
import com.nexus.android.protocol.FindPhoneProtocolBounds
import com.nexus.android.protocol.FindPhoneProtocolValidator
import com.nexus.android.protocol.FindPhoneStates
import com.nexus.android.protocol.FindPhoneStatusPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.service.NexusNotificationActionReceiver
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.cancel
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.time.Instant
import java.util.UUID
import java.util.concurrent.Executors

data class FindPhoneUiState(
    val isRinging: Boolean = false,
    val remainingSeconds: Int = 0,
    val statusMessage: String = "Idle",
    val activeHostName: String? = null
)

interface FindPhoneAlarmGateway {
    fun startAlarm(flashTorch: Boolean): Boolean
    fun stopAlarm()
    fun shutdown() = stopAlarm()
}

class AndroidFindPhoneAlarmGateway(private val context: Context) : FindPhoneAlarmGateway {
    private val lock = Any()
    private var mediaPlayer: MediaPlayer? = null
    private var vibrator: Vibrator? = null
    private var previousAlarmVolume: Int? = null
    private var torchJob: Job? = null
    private var torchCameraId: String? = null
    private var torchEnabled = false
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    override fun shutdown() {
        stopAlarm()
        scope.cancel()
    }

    override fun startAlarm(flashTorch: Boolean): Boolean {
        synchronized(lock) {
            stopAlarmLocked()

            val audioManager = context.getSystemService(AudioManager::class.java)
            if (audioManager != null) {
                val maxVol = audioManager.getStreamMaxVolume(AudioManager.STREAM_ALARM)
                val currentVol = audioManager.getStreamVolume(AudioManager.STREAM_ALARM)
                if (maxVol > 0 && currentVol == 0) {
                    previousAlarmVolume = currentVol
                    runCatching {
                        audioManager.setStreamVolume(
                            AudioManager.STREAM_ALARM,
                            (maxVol * 0.85f).toInt().coerceAtLeast(1),
                            0
                        )
                    }
                }
            }

            val soundUri = RingtoneManager.getDefaultUri(RingtoneManager.TYPE_ALARM)
                ?: RingtoneManager.getDefaultUri(RingtoneManager.TYPE_RINGTONE)
                ?: RingtoneManager.getDefaultUri(RingtoneManager.TYPE_NOTIFICATION)

            val startedAudio = runCatching {
                if (soundUri != null) {
                    val mp = MediaPlayer()
                    mp.setAudioAttributes(
                        AudioAttributes.Builder()
                            .setUsage(AudioAttributes.USAGE_ALARM)
                            .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION)
                            .build()
                    )
                    mp.setDataSource(context, soundUri)
                    mp.isLooping = true
                    mp.prepare()
                    mp.start()
                    mediaPlayer = mp
                    true
                } else false
            }.getOrElse { false }

            val startedVibrate = runCatching {
                val vib = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    context.getSystemService(VibratorManager::class.java)?.defaultVibrator
                } else {
                    @Suppress("DEPRECATION")
                    context.getSystemService(Vibrator::class.java)
                }
                if (vib?.hasVibrator() == true) {
                    val effect = VibrationEffect.createWaveform(longArrayOf(0, 600, 350), 0)
                    vib.vibrate(effect)
                    vibrator = vib
                    true
                } else false
            }.getOrElse { false }

            if (flashTorch) {
                startTorchBlinkLocked()
            }

            postStopNotification()
            return startedAudio || startedVibrate
        }
    }

    override fun stopAlarm() {
        synchronized(lock) {
            stopAlarmLocked()
        }
    }

    private fun stopAlarmLocked() {
        torchJob?.cancel()
        torchJob = null
        if (torchEnabled && torchCameraId != null) {
            runCatching {
                context.getSystemService(CameraManager::class.java)
                    ?.setTorchMode(torchCameraId!!, false)
            }
            torchEnabled = false
        }
        torchCameraId = null

        runCatching { mediaPlayer?.stop() }
        runCatching { mediaPlayer?.release() }
        mediaPlayer = null

        runCatching { vibrator?.cancel() }
        vibrator = null

        val restoreVol = previousAlarmVolume
        previousAlarmVolume = null
        if (restoreVol != null) {
            runCatching {
                context.getSystemService(AudioManager::class.java)
                    ?.setStreamVolume(AudioManager.STREAM_ALARM, restoreVol, 0)
            }
        }
        cancelStopNotification()
    }

    private fun startTorchBlinkLocked() {
        val camMgr = context.getSystemService(CameraManager::class.java) ?: return
        val rearTorchId = runCatching {
            camMgr.cameraIdList.firstOrNull { id ->
                val chars = camMgr.getCameraCharacteristics(id)
                val hasFlash = chars.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true
                val lensFacing = chars.get(CameraCharacteristics.LENS_FACING)
                hasFlash && lensFacing == CameraCharacteristics.LENS_FACING_BACK
            }
        }.getOrNull() ?: return

        torchCameraId = rearTorchId
        torchJob = scope.launch {
            while (true) {
                val on = synchronized(lock) {
                    if (torchCameraId == null) return@launch
                    val next = !torchEnabled
                    torchEnabled = next
                    next
                }
                runCatching { camMgr.setTorchMode(rearTorchId, on) }
                delay(450)
            }
        }
    }

    private fun postStopNotification() {
        val manager = context.getSystemService(NotificationManager::class.java) ?: return
        if (manager.getNotificationChannel(FIND_PHONE_CHANNEL_ID) == null) {
            val ch = NotificationChannel(
                FIND_PHONE_CHANNEL_ID,
                "Find My Device",
                NotificationManager.IMPORTANCE_HIGH
            ).apply {
                description = "Active alert notification when locating this phone from Windows."
                setSound(null, null)
            }
            manager.createNotificationChannel(ch)
        }

        val openIntent = PendingIntent.getActivity(
            context,
            4051,
            Intent(context, MainActivity::class.java).apply {
                `package` = context.packageName
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val stopIntent = PendingIntent.getBroadcast(
            context,
            4052,
            Intent(context, NexusNotificationActionReceiver::class.java).apply {
                `package` = context.packageName
                action = NexusNotificationActionReceiver.ACTION_STOP_FIND_PHONE
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val notif = NotificationCompat.Builder(context, FIND_PHONE_CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nexus_notification)
            .setContentTitle("Find My Phone is ringing")
            .setContentText("Triggered from your Windows PC")
            .setPriority(NotificationCompat.PRIORITY_MAX)
            .setCategory(NotificationCompat.CATEGORY_ALARM)
            .setOngoing(true)
            .setContentIntent(openIntent)
            .addAction(0, "Stop ringing", stopIntent)
            .build()

        runCatching { manager.notify(FIND_PHONE_NOTIFICATION_ID, notif) }
    }

    private fun cancelStopNotification() {
        runCatching {
            context.getSystemService(NotificationManager::class.java)?.cancel(FIND_PHONE_NOTIFICATION_ID)
        }
    }

    companion object {
        private const val FIND_PHONE_CHANNEL_ID = "nexus_find_phone_channel"
        private const val FIND_PHONE_NOTIFICATION_ID = 4050
    }
}

class FindPhoneManager(
    private val gateway: FindPhoneAlarmGateway,
    private val activePeer: () -> FindPhonePeer?,
    private val sendSerializedEnvelope: (FindPhonePeer, String) -> Boolean,
    private val isEnabledForHost: (String) -> Boolean,
    private val hostDisplayName: (String) -> String = { "Windows PC" },
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    private val executor = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "NexusFindPhone").apply { isDaemon = true }
    }
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    private val _uiState = MutableStateFlow(FindPhoneUiState())
    val uiState: StateFlow<FindPhoneUiState> = _uiState.asStateFlow()

    private var sequenceNumber: Long = 0L
    private var isRinging: Boolean = false
    private var remainingSeconds: Int = 0
    private var lastTriggerAtMs: Long = 0L
    private var countdownJob: Job? = null
    private var currentSessionKey: String? = null

    fun onSessionChanged(peer: FindPhonePeer?) {
        executor.execute {
            val nextKey = peer?.let { "${it.id}#${it.session}" }
            if (currentSessionKey != nextKey) {
                currentSessionKey = nextKey
                sequenceNumber = 0L
                if (peer != null && peer.supported) {
                    sendStatusLocked(peer, "session_start")
                }
            }
        }
    }

    fun onHostSettingChanged(hostId: String) {
        executor.execute {
            val peer = activePeer()
            if (peer != null && peer.id == hostId) {
                if (!isEnabledForHost(hostId) && isRinging) {
                    stopAlarmInternal("host_disabled", peer)
                } else {
                    sendStatusLocked(peer, "setting_changed")
                }
            }
        }
    }

    fun stopFromLocalUser() {
        executor.execute {
            stopAlarmInternal("stopped_on_phone", activePeer())
        }
    }

    fun handleIncomingControlMessage(
        peer: FindPhonePeer,
        type: String,
        envelopeId: String,
        payload: JsonElement?
    ) {
        if (type != MessageTypes.DEVICE_FIND_COMMAND) return
        executor.execute {
            if (!peer.supported) return@execute
            val cmd = payload?.let {
                runCatching { ProtocolJson.json.decodeFromJsonElement<FindPhoneCommandPayload>(it) }.getOrNull()
            }
            val validation = FindPhoneProtocolValidator.validateCommand(cmd)
            if (!validation.isValid || cmd == null) {
                sendAckLocked(
                    peer, envelopeId,
                    FindPhoneCommandAckPayload(
                        sessionId = cmd?.sessionId ?: "unknown",
                        commandId = cmd?.commandId,
                        action = cmd?.action ?: FindPhoneActions.RING,
                        status = FindPhoneAckStatuses.INVALID_PARAMETER,
                        isRinging = isRinging,
                        detail = validation.errorMessage
                    )
                )
                return@execute
            }

            if (!isEnabledForHost(peer.id)) {
                sendAckLocked(
                    peer, envelopeId,
                    FindPhoneCommandAckPayload(
                        sessionId = cmd.sessionId,
                        commandId = cmd.commandId,
                        action = cmd.action,
                        status = FindPhoneAckStatuses.DISABLED,
                        isRinging = false,
                        detail = "Find My Phone is disabled for ${hostDisplayName(peer.id)}."
                    )
                )
                sendStatusLocked(peer, "disabled")
                return@execute
            }

            if (cmd.action == FindPhoneActions.STOP) {
                val wasRinging = isRinging
                stopAlarmInternal("stopped_by_pc", peer)
                sendAckLocked(
                    peer, envelopeId,
                    FindPhoneCommandAckPayload(
                        sessionId = cmd.sessionId,
                        commandId = cmd.commandId,
                        action = cmd.action,
                        status = FindPhoneAckStatuses.EXECUTED,
                        isRinging = false,
                        detail = if (wasRinging) "Alarm stopped." else "Alarm was not ringing."
                    )
                )
                return@execute
            }

            // Ring request
            val nowMs = System.currentTimeMillis()
            if (isRinging) {
                sendAckLocked(
                    peer, envelopeId,
                    FindPhoneCommandAckPayload(
                        sessionId = cmd.sessionId,
                        commandId = cmd.commandId,
                        action = cmd.action,
                        status = FindPhoneAckStatuses.ALREADY_ACTIVE,
                        isRinging = true,
                        detail = "Phone is already ringing (${remainingSeconds}s remaining)."
                    )
                )
                return@execute
            }
            if (nowMs - lastTriggerAtMs < 1_500L) {
                sendAckLocked(
                    peer, envelopeId,
                    FindPhoneCommandAckPayload(
                        sessionId = cmd.sessionId,
                        commandId = cmd.commandId,
                        action = cmd.action,
                        status = FindPhoneAckStatuses.RATE_LIMITED,
                        isRinging = isRinging,
                        detail = "Please wait a moment before ringing again."
                    )
                )
                return@execute
            }
            lastTriggerAtMs = nowMs

            val duration = cmd.durationSeconds.coerceIn(
                FindPhoneProtocolBounds.MIN_DURATION_SECONDS,
                FindPhoneProtocolBounds.MAX_DURATION_SECONDS
            )
            val started = gateway.startAlarm(cmd.flashTorch)
            if (!started) {
                sendAckLocked(
                    peer, envelopeId,
                    FindPhoneCommandAckPayload(
                        sessionId = cmd.sessionId,
                        commandId = cmd.commandId,
                        action = cmd.action,
                        status = FindPhoneAckStatuses.FAILED,
                        isRinging = false,
                        detail = "Failed to initialize alarm audio or vibration."
                    )
                )
                return@execute
            }

            isRinging = true
            remainingSeconds = duration
            _uiState.value = FindPhoneUiState(
                isRinging = true,
                remainingSeconds = remainingSeconds,
                statusMessage = "Ringing (${remainingSeconds}s left)",
                activeHostName = hostDisplayName(peer.id)
            )
            onDiagnosticLog("[FindPhone] Started alarm for ${duration}s (requested by ${hostDisplayName(peer.id)}).")

            sendAckLocked(
                peer, envelopeId,
                FindPhoneCommandAckPayload(
                    sessionId = cmd.sessionId,
                    commandId = cmd.commandId,
                    action = cmd.action,
                    status = FindPhoneAckStatuses.EXECUTED,
                    isRinging = true,
                    detail = "Alarm ringing for ${duration}s."
                )
            )
            sendStatusLocked(peer, "ring_started")
            startCountdownLocked()
        }
    }

    private fun startCountdownLocked() {
        countdownJob?.cancel()
        countdownJob = scope.launch {
            while (true) {
                delay(1_000L)
                var expired = false
                executor.submit {
                    if (!isRinging) return@submit
                    remainingSeconds = (remainingSeconds - 1).coerceAtLeast(0)
                    if (remainingSeconds <= 0) {
                        expired = true
                        stopAlarmInternal("timeout_expired", activePeer())
                    } else {
                        _uiState.value = _uiState.value.copy(
                            remainingSeconds = remainingSeconds,
                            statusMessage = "Ringing (${remainingSeconds}s left)"
                        )
                    }
                }.get()
                if (expired || !_uiState.value.isRinging) break
            }
        }
    }

    private fun stopAlarmInternal(reason: String, peer: FindPhonePeer?) {
        countdownJob?.cancel()
        countdownJob = null
        val wasRinging = isRinging
        isRinging = false
        remainingSeconds = 0
        gateway.stopAlarm()
        _uiState.value = FindPhoneUiState(
            isRinging = false,
            remainingSeconds = 0,
            statusMessage = "Idle",
            activeHostName = null
        )
        if (wasRinging) {
            onDiagnosticLog("[FindPhone] Alarm stopped ($reason).")
        }
        if (peer != null && peer.supported) {
            sendStatusLocked(peer, reason)
        }
    }

    private fun sendStatusLocked(peer: FindPhonePeer, reason: String) {
        val enabled = isEnabledForHost(peer.id)
        val state = when {
            !enabled -> FindPhoneStates.DISABLED
            isRinging -> FindPhoneStates.RINGING
            else -> FindPhoneStates.IDLE
        }
        sequenceNumber++
        val payload = FindPhoneStatusPayload(
            sequenceNumber = sequenceNumber,
            capturedAtUtc = Instant.now().toString(),
            state = state,
            enabledForHost = enabled,
            remainingSeconds = if (isRinging) remainingSeconds else 0,
            reason = reason
        )
        val env = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.DEVICE_FIND_STATUS,
            id = UUID.randomUUID().toString(),
            timestampUtc = Instant.now().toString(),
            payload = ProtocolJson.json.encodeToJsonElement(payload)
        )
        sendSerializedEnvelope(peer, ProtocolJson.json.encodeToString(env))
    }

    private fun sendAckLocked(peer: FindPhonePeer, replyTo: String, ack: FindPhoneCommandAckPayload) {
        val env = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.DEVICE_FIND_COMMAND_ACK,
            id = UUID.randomUUID().toString(),
            timestampUtc = Instant.now().toString(),
            payload = ProtocolJson.json.encodeToJsonElement(ack),
            replyTo = replyTo
        )
        sendSerializedEnvelope(peer, ProtocolJson.json.encodeToString(env))
    }

    private val isShutdown = java.util.concurrent.atomic.AtomicBoolean(false)

    fun shutdown() {
        if (!isShutdown.compareAndSet(false, true)) return
        countdownJob?.cancel()
        countdownJob = null
        scope.cancel()
        runCatching { gateway.shutdown() }
        executor.shutdown()
        runCatching {
            if (!executor.awaitTermination(500, TimeUnit.MILLISECONDS)) {
                executor.shutdownNow()
            }
        }
    }
}
