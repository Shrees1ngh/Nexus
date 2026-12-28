package com.nexus.android.screen

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.core.app.NotificationCompat
import com.nexus.android.R
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ScreenMirrorKeyframeRequestPayload
import com.nexus.android.protocol.ScreenMirrorProtocolConstants
import com.nexus.android.protocol.ScreenMirrorSessionAcceptPayload
import com.nexus.android.protocol.ScreenMirrorSessionRejectPayload
import com.nexus.android.protocol.ScreenMirrorSessionStopPayload
import com.nexus.android.protocol.ScreenMirrorStartRequestPayload
import com.nexus.android.protocol.ScreenMirrorStatePayload
import com.nexus.android.crosscontrol.CrossControlPeer
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.OkHttpClient
import java.security.SecureRandom
import java.util.UUID
import java.util.concurrent.atomic.AtomicLong

data class ScreenMirrorUiState(
    val isMirroring: Boolean = false,
    val isRequestingConsent: Boolean = false,
    val statusMessage: String = "Idle",
    val width: Int = 0,
    val height: Int = 0,
    val fps: Int = 0,
    val lastError: String? = null,
    val includeAudio: Boolean = true,
    val isAudioStreaming: Boolean = false
)

interface ScreenMirrorTransportBridge {
    fun activeHostName(): String?
    fun activeEndpointUrl(): String?
    fun activePinnedClient(): OkHttpClient?
    fun sendControlMessage(type: String, payload: JsonElement): Boolean
}

object ScreenMirrorController {
    private const val APPROVAL_CHANNEL_ID = "nexus_screen_mirror_request"
    private const val APPROVAL_NOTIFICATION_ID = 4115

    private val _uiState = MutableStateFlow(ScreenMirrorUiState())
    val uiState: StateFlow<ScreenMirrorUiState> = _uiState.asStateFlow()

    @Volatile
    private var transportBridge: ScreenMirrorTransportBridge? = null
    @Volatile
    private var keyframeHandler: (() -> Unit)? = null
    @Volatile
    private var activeSessionId: String? = null

    fun isSessionActive(): Boolean = activeSessionId != null

    // A control grant belongs to one approved full-display capture and one
    // authenticated connection. View-only captures never get a grant.
    @Volatile private var controlGrant: Pair<String, CrossControlPeer>? = null

    internal fun allowControl(sessionId: String, peer: CrossControlPeer) {
        if (sessionId == activeSessionId) controlGrant = sessionId to peer
    }

    internal fun canControl(sessionId: String, peer: CrossControlPeer): Boolean =
        activeSessionId == sessionId && _uiState.value.isMirroring && controlGrant == (sessionId to peer)

    internal fun revokeControl(sessionId: String?) {
        if (sessionId == controlGrant?.first) controlGrant = null
    }
    @Volatile
    private var isAppForeground: Boolean = true
    private val generationCounter = AtomicLong(0L)
    private val secureRandom = SecureRandom()

    fun attachTransportBridge(bridge: ScreenMirrorTransportBridge) {
        transportBridge = bridge
    }

    fun setAppForeground(foreground: Boolean) {
        isAppForeground = foreground
    }

    internal fun attachKeyframeHandler(handler: (() -> Unit)?) {
        keyframeHandler = handler
    }

    fun setIncludeAudio(enabled: Boolean) {
        _uiState.update { it.copy(includeAudio = enabled) }
    }

    internal fun setAudioStreaming(streaming: Boolean) {
        _uiState.update { it.copy(isAudioStreaming = streaming) }
    }

    fun activePinnedClient(): OkHttpClient? = transportBridge?.activePinnedClient()

    fun requestStartFromAndroid(
        context: Context,
        maxLongEdge: Int = 1280,
        targetFps: Int = 30,
        bitrateBps: Int = 4_000_000,
        includeAudio: Boolean = _uiState.value.includeAudio
    ): Boolean {
        val bridge = transportBridge ?: return false
        val hostUrl = bridge.activeEndpointUrl() ?: return false
        val baseUrl = hostUrl.substringBefore("/ws").replace("wss://", "https://")
        val wsBase = if (hostUrl.startsWith("wss://")) hostUrl.substringBefore("/ws") else baseUrl.replace("https://", "wss://")
        val wsUrl = "$wsBase${ScreenMirrorProtocolConstants.WEBSOCKET_SCREEN_PATH}"

        val sessionId = UUID.randomUUID().toString()
        controlGrant = null
        val tokenBytes = ByteArray(24)
        secureRandom.nextBytes(tokenBytes)
        val token = tokenBytes.joinToString("") { "%02x".format(it) }
        val gen = generationCounter.incrementAndGet()

        activeSessionId = sessionId
        _uiState.update {
            it.copy(
                isRequestingConsent = true,
                includeAudio = includeAudio,
                isAudioStreaming = false,
                statusMessage = if (isAppForeground) {
                    "Approve screen capture on this phone..."
                } else {
                    "Tap the Nexus notification on your phone to start mirroring..."
                },
                lastError = null
            )
        }

        val intent = Intent(context, ScreenMirrorConsentActivity::class.java).apply {
            `package` = context.packageName
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            putExtra(ScreenMirrorService.EXTRA_SESSION_ID, sessionId)
            putExtra(ScreenMirrorService.EXTRA_TOKEN, token)
            putExtra(ScreenMirrorService.EXTRA_WS_URL, wsUrl)
            putExtra(ScreenMirrorService.EXTRA_GENERATION, gen)
            putExtra(ScreenMirrorService.EXTRA_MAX_LONG_EDGE, maxLongEdge)
            putExtra(ScreenMirrorService.EXTRA_TARGET_FPS, targetFps)
            putExtra(ScreenMirrorService.EXTRA_BITRATE_BPS, bitrateBps)
            putExtra(ScreenMirrorService.EXTRA_INCLUDE_AUDIO, includeAudio)
        }

        if (!isAppForeground) {
            postApprovalNotification(context, intent, bridge.activeHostName() ?: "Windows PC")
            return true
        }

        return runCatching {
            context.startActivity(intent)
            true
        }.onFailure { err ->
            // Fall back to notification if OS blocked activity launch
            if (!postApprovalNotification(context, intent, bridge.activeHostName() ?: "Windows PC")) {
                _uiState.update {
                    it.copy(
                        isRequestingConsent = false,
                        statusMessage = "Open Nexus on phone to approve screen capture.",
                        lastError = err.message
                    )
                }
                sendReject(sessionId, "consent_prompt_blocked", err.message)
            }
        }.getOrDefault(true)
    }

    fun onConsentApproved(
        sessionId: String,
        token: String,
        width: Int,
        height: Int,
        fps: Int,
        streamGeneration: Long,
        context: Context? = null
    ) {
        if (context != null) dismissApprovalNotification(context)
        activeSessionId = sessionId
        _uiState.update {
            it.copy(
                isMirroring = true,
                isRequestingConsent = false,
                width = width,
                height = height,
                fps = fps,
                statusMessage = "Mirroring ${width}x${height} @ ${fps}fps",
                lastError = null
            )
        }
        val payload = ScreenMirrorSessionAcceptPayload(
            sessionId = sessionId,
            token = token,
            webSocketPath = ScreenMirrorProtocolConstants.WEBSOCKET_SCREEN_PATH,
            width = width,
            height = height,
            fps = fps,
            streamGeneration = streamGeneration
        )
        transportBridge?.sendControlMessage(
            MessageTypes.SCREEN_MIRROR_SESSION_ACCEPT,
            ProtocolJson.json.encodeToJsonElement(payload)
        )
    }

    fun sendReject(sessionId: String, reason: String, message: String? = null, context: Context? = null) {
        if (context != null) dismissApprovalNotification(context)
        if (activeSessionId == sessionId) activeSessionId = null
        _uiState.update {
            it.copy(
                isMirroring = false,
                isRequestingConsent = false,
                isAudioStreaming = false,
                statusMessage = message ?: "Screen mirroring declined.",
                lastError = message
            )
        }
        val payload = ScreenMirrorSessionRejectPayload(sessionId = sessionId, reason = reason, message = message)
        transportBridge?.sendControlMessage(
            MessageTypes.SCREEN_MIRROR_SESSION_REJECT,
            ProtocolJson.json.encodeToJsonElement(payload)
        )
    }

    fun sendState(sessionId: String, state: String, width: Int = 0, height: Int = 0, fps: Int = 0, streamGen: Long = 0, reason: String? = null) {
        val active = state == "streaming"
        _uiState.update {
            it.copy(
                isMirroring = active,
                isRequestingConsent = false,
                isAudioStreaming = if (active) it.isAudioStreaming else false,
                width = if (width > 0) width else it.width,
                height = if (height > 0) height else it.height,
                fps = if (fps > 0) fps else it.fps,
                statusMessage = reason ?: if (active) "Mirroring active" else "Idle",
                lastError = if (state == "error") reason else null
            )
        }
        val payload = ScreenMirrorStatePayload(
            sessionId = sessionId,
            state = state,
            width = width,
            height = height,
            fps = fps,
            streamGeneration = streamGen,
            reason = reason
        )
        transportBridge?.sendControlMessage(
            MessageTypes.SCREEN_MIRROR_STATE,
            ProtocolJson.json.encodeToJsonElement(payload)
        )
    }

    fun stopFromAndroid(context: Context, reason: String = "Stopped on phone.") {
        dismissApprovalNotification(context)
        val sid = activeSessionId
        activeSessionId = null
        runCatching {
            context.startService(Intent(context, ScreenMirrorService::class.java).apply {
                action = ScreenMirrorService.ACTION_STOP
            })
        }
        if (sid != null) {
            val payload = ScreenMirrorSessionStopPayload(sessionId = sid, reason = reason)
            transportBridge?.sendControlMessage(
                MessageTypes.SCREEN_MIRROR_SESSION_STOP,
                ProtocolJson.json.encodeToJsonElement(payload)
            )
        }
        _uiState.value = ScreenMirrorUiState(
            statusMessage = reason,
            includeAudio = _uiState.value.includeAudio
        )
    }

    fun handleControlMessage(context: Context, type: String, payload: JsonElement?) {
        when (type) {
            MessageTypes.SCREEN_MIRROR_START_REQUEST -> {
                val req = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<ScreenMirrorStartRequestPayload>(it) }.getOrNull()
                }
                requestStartFromAndroid(
                    context = context,
                    maxLongEdge = (req?.maxLongEdge ?: 1280).coerceIn(640, 1920),
                    targetFps = (req?.targetFps ?: 30).coerceIn(15, 60),
                    bitrateBps = (req?.bitrateBps ?: 4_000_000).coerceIn(1_000_000, 10_000_000)
                )
            }

            MessageTypes.SCREEN_MIRROR_SESSION_STOP -> {
                dismissApprovalNotification(context)
                val stop = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<ScreenMirrorSessionStopPayload>(it) }.getOrNull()
                }
                val sid = stop?.sessionId
                if (sid == null || sid == activeSessionId) {
                    activeSessionId = null
                    runCatching {
                        context.startService(Intent(context, ScreenMirrorService::class.java).apply {
                            action = ScreenMirrorService.ACTION_STOP
                        })
                    }
                    _uiState.value = ScreenMirrorUiState(
                        statusMessage = stop?.reason ?: "Stopped by PC",
                        includeAudio = _uiState.value.includeAudio
                    )
                }
            }

            MessageTypes.SCREEN_MIRROR_KEYFRAME_REQUEST -> {
                val kf = payload?.let {
                    runCatching { ProtocolJson.json.decodeFromJsonElement<ScreenMirrorKeyframeRequestPayload>(it) }.getOrNull()
                }
                if (kf == null || kf.sessionId == activeSessionId) {
                    keyframeHandler?.invoke()
                }
            }
        }
    }

    fun onHostDisconnected(context: Context) {
        dismissApprovalNotification(context)
        if (activeSessionId != null || _uiState.value.isMirroring || _uiState.value.isRequestingConsent) {
            activeSessionId = null
            runCatching {
                context.stopService(Intent(context, ScreenMirrorService::class.java))
            }
            _uiState.value = ScreenMirrorUiState()
        }
    }

    fun dismissApprovalNotification(context: Context) {
        runCatching {
            val mgr = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            mgr.cancel(APPROVAL_NOTIFICATION_ID)
        }
    }

    private fun postApprovalNotification(context: Context, consentIntent: Intent, hostName: String): Boolean {
        return runCatching {
            val mgr = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return false
            if (mgr.getNotificationChannel(APPROVAL_CHANNEL_ID) == null) {
                val ch = NotificationChannel(
                    APPROVAL_CHANNEL_ID,
                    "Screen Mirror Requests",
                    NotificationManager.IMPORTANCE_HIGH
                ).apply {
                    description = "Prompts when Windows asks to mirror your phone screen."
                }
                mgr.createNotificationChannel(ch)
            }
            val pending = PendingIntent.getActivity(
                context,
                4116,
                consentIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val notif = NotificationCompat.Builder(context, APPROVAL_CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_nexus_notification)
                .setContentTitle("Screen mirror request")
                .setContentText("Tap to share your screen with $hostName")
                .setPriority(NotificationCompat.PRIORITY_HIGH)
                .setCategory(NotificationCompat.CATEGORY_CALL)
                .setAutoCancel(true)
                .setContentIntent(pending)
                .setFullScreenIntent(pending, true)
                .addAction(0, "Start mirroring", pending)
                .build()
            mgr.notify(APPROVAL_NOTIFICATION_ID, notif)
            true
        }.getOrDefault(false)
    }
}
