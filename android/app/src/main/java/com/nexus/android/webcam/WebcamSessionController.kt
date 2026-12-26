package com.nexus.android.webcam

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.view.Surface
import androidx.core.content.ContextCompat
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import kotlinx.serialization.json.put
import okhttp3.OkHttpClient
import java.util.UUID
import java.util.concurrent.atomic.AtomicLong

enum class WebcamStreamStatus(val label: String) {
    WAITING_FOR_PC("Waiting for trusted PC"),
    CONNECTING("Connecting"),
    STREAMING("Streaming"),
    RECONNECTING("Reconnecting"),
    STOPPED("Stopped"),
    ERROR("Error")
}

interface WebcamTransportBridge {
    fun activeHostName(): String?
    fun activeEndpointUrl(): String?
    fun activePinnedClient(): OkHttpClient?
    fun createDedicatedVideoClient(): OkHttpClient? = activePinnedClient()
    fun sendControlMessage(type: String, payload: JsonElement): Boolean
}

data class PendingWebcamApproval(
    val requestId: String,
    val pcName: String
)

data class WebcamUiState(
    val captureState: WebcamCaptureState = WebcamCaptureState.IDLE,
    val streamStatus: WebcamStreamStatus = WebcamStreamStatus.WAITING_FOR_PC,
    val connectedPcName: String? = null,
    val hasCameraPermission: Boolean = false,
    val availableCameras: List<CameraCapabilityInfo> = emptyList(),
    val selectedFacing: CameraFacing = CameraFacing.BACK,
    val activeFacing: CameraFacing = CameraFacing.BACK,
    val selectedPreset: WebcamPreset = WebcamPreset.DEFAULT,
    val activeConfig: WebcamVideoConfig? = null,
    val selectedEncoder: EncoderCapabilityInfo? = null,
    val telemetry: WebcamSessionTelemetry = WebcamSessionTelemetry(),
    val packetsSent: Long = 0,
    val errorMessage: String? = null,
    val statusNote: String = "Connect a trusted Windows PC to start wireless streaming.",
    val isPaused: Boolean = false,
    val allowLockedScreenStreaming: Boolean = false,
    val pipEnabled: Boolean = true,
    val pendingApproval: PendingWebcamApproval? = null,
    val zoom: Float = 1f,
    val minZoom: Float = 1f,
    val maxZoom: Float = 1f,
    val flashSupported: Boolean = false,
    val flashEnabled: Boolean = false
)

/**
 * Single authoritative process-wide coordinator for Wireless webcam on Android.
 * Guarantees at most one active Camera2 + H.264 encoder session at a time.
 */
class WebcamSessionController private constructor(private val appContext: Context) {
    private val stateMachine = WebcamStateMachine()
    private val _uiState = MutableStateFlow(WebcamUiState())
    val uiState: StateFlow<WebcamUiState> = _uiState.asStateFlow()

    private val captureEngine = WebcamCaptureEngine(
        context = appContext,
        onSessionReady = { gen -> handleSessionReady(gen) },
        onCameraError = { gen, msg -> handleFatalError(gen, msg) },
        onCameraDisconnected = { gen -> handleFatalError(gen, "Camera was disconnected or claimed by another app.") }
    )

    private var encoder: H264SurfaceEncoder? = null
    private var previewSurface: Surface? = null
    private var activeSessionId: String = ""
    private var activeStreamToken: String = ""
    private var pendingStartAfterAccept: Boolean = false
    private var transportBridge: WebcamTransportBridge? = null
    private var videoStreamer: WebcamVideoStreamer? = null
    private var userStopped: Boolean = false
    @Volatile
    private var lastVideoEndpoint: String? = null

    private val prefs = appContext.getSharedPreferences("nexus_webcam_prefs", Context.MODE_PRIVATE)
    private val recoveryScheduler = java.util.concurrent.Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "NexusWebcamRecovery").apply { isDaemon = true }
    }
    private val pipelineExecutor = java.util.concurrent.Executors.newSingleThreadExecutor { r ->
        Thread(r, "NexusWebcamPipeline").apply { isDaemon = true }
    }
    @Volatile
    private var recoveryFuture: java.util.concurrent.ScheduledFuture<*>? = null
    @Volatile
    private var recoveryDeadlineMs: Long = 0L
    @Volatile
    private var recoveryAttempt: Int = 0
    private var screenOffReceiver: android.content.BroadcastReceiver? = null

    init {
        val allowLocked = prefs.getBoolean("allow_locked_screen_streaming", false)
        val pipOn = prefs.getBoolean("pip_enabled", true)
        _uiState.update { it.copy(allowLockedScreenStreaming = allowLocked, pipEnabled = pipOn) }
        registerScreenOffReceiver()
    }

    private fun registerScreenOffReceiver() {
        if (screenOffReceiver != null) return
        val receiver = object : android.content.BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                if (intent?.action == Intent.ACTION_SCREEN_OFF && !_uiState.value.allowLockedScreenStreaming) {
                    if (isSessionActive()) {
                        stopFromSystem("Screen turned off (locked-screen streaming is disabled).")
                    }
                }
            }
        }
        runCatching {
            appContext.registerReceiver(receiver, android.content.IntentFilter(Intent.ACTION_SCREEN_OFF))
            screenOffReceiver = receiver
        }
    }

    fun isSessionActive(): Boolean =
        activeSessionId.isNotEmpty() || stateMachine.currentState != WebcamCaptureState.IDLE

    fun setAllowLockedScreenStreaming(enabled: Boolean) {
        prefs.edit().putBoolean("allow_locked_screen_streaming", enabled).apply()
        _uiState.update { it.copy(allowLockedScreenStreaming = enabled) }
        if (!enabled && isSessionActive()) {
            val km = appContext.getSystemService(Context.KEYGUARD_SERVICE) as? android.app.KeyguardManager
            if (km?.isKeyguardLocked == true) {
                stopFromSystem("Locked-screen streaming was turned off while locked.")
            }
        }
    }

    fun setPipEnabled(enabled: Boolean) {
        prefs.edit().putBoolean("pip_enabled", enabled).apply()
        _uiState.update { it.copy(pipEnabled = enabled) }
    }

    fun stopFromSystem(reason: String) {
        if (stateMachine.currentState == WebcamCaptureState.ERROR) return
        if (!isSessionActive() && !pendingStartAfterAccept) return
        stopCaptureInternal(notifyPc = true, statusNote = reason)
    }

    fun reportForegroundServiceFailure(reason: String) {
        handleFatalError(stateMachine.currentGeneration, reason)
    }

    fun togglePauseFromLocal() {
        if (activeSessionId.isEmpty()) return
        if (isPaused) {
            resumeSession()
        } else {
            pauseSession("Webcam paused (frozen frame active on PC).")
        }
    }

    private fun pauseSession(note: String) {
        if (activeSessionId.isEmpty() || isPaused) return
        pendingReconfigureRequested = false
        isPaused = true
        flashEnabled = false
        _uiState.update { it.copy(flashEnabled = false) }
        val stopGen = stateMachine.beginStop()
        teardownPipelineOnly()
        stateMachine.markIdle(stopGen)
        _uiState.update {
            it.copy(
                isPaused = true,
                captureState = WebcamCaptureState.IDLE,
                statusNote = note
            )
        }
        refreshControlCapabilities()
        broadcastRemoteState()
    }

    private fun resumeSession(): Boolean {
        if (activeSessionId.isEmpty() || !isPaused) return false
        val snap = _uiState.value
        val camera = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
            ?: snap.availableCameras.firstOrNull()
        val enc = snap.selectedEncoder
        val config = if (camera != null && enc != null) {
            selectConfigForCurrentOrientation(snap.selectedPreset, camera, enc)
        } else null
        if (camera == null || config == null) return false

        isPaused = false
        val nextGen = stateMachine.beginStart() ?: stateMachine.beginReconfigure() ?: stateMachine.currentGeneration
        dispatcher.reset()
        resetBitrateWindow()
        _uiState.update {
            it.copy(
                isPaused = false,
                captureState = WebcamCaptureState.STARTING,
                activeConfig = config,
                errorMessage = null,
                statusNote = "Resuming webcam…"
            )
        }
        startPipeline(nextGen, camera, config)
        broadcastRemoteState()
        return true
    }

    fun approvePendingStartRequest() {
        val req = _uiState.value.pendingApproval
        WebcamForegroundService.dismissApprovalNotification(appContext)
        _uiState.update { it.copy(pendingApproval = null) }
        if (req != null || !isSessionActive()) {
            startCapture()
        }
    }

    fun declineStartRequest(requestId: String) {
        val reqId = requestId.ifEmpty { _uiState.value.pendingApproval?.requestId.orEmpty() }
        WebcamForegroundService.dismissApprovalNotification(appContext)
        _uiState.update { it.copy(pendingApproval = null, statusNote = "Webcam start request declined.") }
        val payload = buildJsonObject {
            put("requestId", reqId)
            put("reason", "Declined on Android.")
        }
        transportBridge?.sendControlMessage(WebcamBinaryProtocol.MSG_START_REJECT, payload)
    }

    private fun cancelPendingRecovery() {
        recoveryFuture?.cancel(false)
        recoveryFuture = null
        recoveryDeadlineMs = 0L
        recoveryAttempt = 0
    }

    private fun scheduleVideoRecovery(reason: String?) {
        if (userStopped || activeSessionId.isEmpty() || activeStreamToken.isEmpty()) return
        val now = android.os.SystemClock.elapsedRealtime()
        if (recoveryDeadlineMs == 0L) {
            recoveryDeadlineMs = now + 30_000L // Bounded 30s recovery lease
        }
        if (now >= recoveryDeadlineMs) {
            stopCaptureInternal(notifyPc = true, statusNote = "Webcam stopped: recovery window expired.")
            return
        }
        val baseDelayMs = (500L shl recoveryAttempt.coerceAtMost(3)).coerceAtMost(4_000L)
        val jitterMs = (0L..250L).random()
        recoveryAttempt++
        _uiState.update {
            it.copy(
                streamStatus = WebcamStreamStatus.RECONNECTING,
                statusNote = reason ?: "Recovering video connection…"
            )
        }
        recoveryFuture?.cancel(false)
        recoveryFuture = recoveryScheduler.schedule({
            if (userStopped || activeSessionId.isEmpty() || activeStreamToken.isEmpty()) return@schedule
            if (videoStreamer?.isConnected() == true) {
                cancelPendingRecovery()
                return@schedule
            }
            // Video has its own socket: it can reconnect while the control channel is still down.
            val endpoint = transportBridge?.activeEndpointUrl() ?: lastVideoEndpoint
            val hasClient = transportBridge?.createDedicatedVideoClient() != null
            if (endpoint != null && hasClient && android.os.SystemClock.elapsedRealtime() < recoveryDeadlineMs) {
                videoStreamer?.connect(endpoint, activeSessionId, activeStreamToken)
            } else if (android.os.SystemClock.elapsedRealtime() >= recoveryDeadlineMs) {
                stopCaptureInternal(notifyPc = true, statusNote = "Webcam stopped: recovery window expired.")
            } else {
                scheduleVideoRecovery("Waiting for network connection…")
            }
        }, baseDelayMs + jitterMs, java.util.concurrent.TimeUnit.MILLISECONDS)
    }

    private val encodedRateMeter = RollingRateMeter()
    private val transmittedRateMeter = RollingRateMeter()
    @Volatile
    private var deviceOrientationCwDeg: Int = 0
    private var orientationListener: android.view.OrientationEventListener? = null

    private fun startOrientationListener() {
        if (orientationListener != null) return
        val listener = object : android.view.OrientationEventListener(appContext) {
            override fun onOrientationChanged(orientation: Int) {
                val rounded = WebcamOrientation.roundDeviceOrientation(orientation) ?: return
                deviceOrientationCwDeg = rounded
            }
        }
        if (listener.canDetectOrientation()) {
            listener.enable()
            orientationListener = listener
        }
    }

    private fun stopOrientationListener() {
        orientationListener?.disable()
        orientationListener = null
    }

    val dispatcher = BoundedEncodedFrameDispatcher(
        capacity = 30,
        onSyncFrameRequested = { encoder?.requestSyncFrame() }
    )

    @Volatile
    private var targetPresetBitrateBps: Int = WebcamPreset.DEFAULT.bitrateBps
    @Volatile
    private var currentAdaptiveBitrateBps: Int = WebcamPreset.DEFAULT.bitrateBps
    @Volatile
    private var lastBitrateAdjustNs: Long = 0L
    @Volatile
    private var lastCongestionNs: Long = 0L
    @Volatile
    private var consecutiveHighQueueSamples: Int = 0

    private fun handleVideoQueuePressure(queuedBytes: Long) {
        val enc = encoder ?: return
        val maxBps = targetPresetBitrateBps
        val minBps = (maxBps / 3).coerceAtLeast(1_000_000)
        val nowNs = System.nanoTime()

        // Step down well before the streamer's 256 KB drop limit, otherwise frames drop first.
        if (queuedBytes > 128L * 1024L) {
            consecutiveHighQueueSamples++
            lastCongestionNs = nowNs
            if (consecutiveHighQueueSamples >= 3 &&
                nowNs - lastBitrateAdjustNs >= 2_000_000_000L &&
                currentAdaptiveBitrateBps > minBps
            ) {
                consecutiveHighQueueSamples = 0
                val steppedDown = ((currentAdaptiveBitrateBps * 3L) / 4L).toInt().coerceAtLeast(minBps)
                if (steppedDown < currentAdaptiveBitrateBps) {
                    currentAdaptiveBitrateBps = steppedDown
                    lastBitrateAdjustNs = nowNs
                    enc.updateBitrate(steppedDown)
                }
            }
        } else {
            consecutiveHighQueueSamples = 0
            if (queuedBytes < 64L * 1024L && currentAdaptiveBitrateBps < maxBps) {
                if (nowNs - lastCongestionNs >= 5_000_000_000L && nowNs - lastBitrateAdjustNs >= 2_500_000_000L) {
                    val steppedUp = ((currentAdaptiveBitrateBps * 115L) / 100L).toInt().coerceAtMost(maxBps)
                    if (steppedUp > currentAdaptiveBitrateBps) {
                        currentAdaptiveBitrateBps = steppedUp
                        lastBitrateAdjustNs = nowNs
                        enc.updateBitrate(steppedUp)
                    }
                }
            }
        }
    }

    fun attachTransportBridge(bridge: WebcamTransportBridge) {
        transportBridge = bridge
        val hostName = bridge.activeHostName()
        _uiState.update { cur ->
            val nextStatus = when {
                cur.captureState == WebcamCaptureState.CAPTURING && videoStreamer?.isConnected() == true -> WebcamStreamStatus.STREAMING
                hostName == null && cur.captureState == WebcamCaptureState.IDLE -> WebcamStreamStatus.WAITING_FOR_PC
                cur.captureState == WebcamCaptureState.IDLE && cur.streamStatus == WebcamStreamStatus.WAITING_FOR_PC -> WebcamStreamStatus.STOPPED
                else -> cur.streamStatus
            }
            cur.copy(
                connectedPcName = hostName,
                streamStatus = nextStatus,
                statusNote = if (hostName == null && cur.captureState == WebcamCaptureState.IDLE) {
                    "Connect a trusted Windows PC to start wireless streaming."
                } else {
                    cur.statusNote
                }
            )
        }
    }

    fun onHostConnectionChanged(hostName: String?) {
        _uiState.update { cur ->
            if (hostName == null) {
                if (cur.captureState != WebcamCaptureState.IDLE) {
                    cur.copy(connectedPcName = null, streamStatus = WebcamStreamStatus.RECONNECTING, statusNote = "Lost connection to Windows PC.")
                } else {
                    cur.copy(connectedPcName = null, streamStatus = WebcamStreamStatus.WAITING_FOR_PC, statusNote = "Waiting for trusted PC connection.")
                }
            } else {
                cur.copy(
                    connectedPcName = hostName,
                    streamStatus = if (cur.streamStatus == WebcamStreamStatus.WAITING_FOR_PC) WebcamStreamStatus.STOPPED else cur.streamStatus,
                    statusNote = if (cur.captureState == WebcamCaptureState.IDLE) "Ready to stream to $hostName." else cur.statusNote
                )
            }
        }
        // A control-channel blip must not tear down a video socket that is still healthy.
        if (hostName == null && activeSessionId.isNotEmpty() && !userStopped && videoStreamer?.isConnected() != true) {
            // Transient control disconnect -> enter bounded 15s recovery lease instead of instant kill.
            scheduleVideoRecovery("Connection lost — attempting recovery…")
        }
    }

    fun handleControlMessage(type: String, payload: JsonElement?) {
        when (type) {
            WebcamBinaryProtocol.MSG_SESSION_ACCEPT -> {
                if (userStopped || !pendingStartAfterAccept) return
                val obj = payload?.jsonObject ?: return
                val sid = obj["sessionId"]?.jsonPrimitive?.content ?: return
                val tok = obj["sessionToken"]?.jsonPrimitive?.content ?: return
                val endpoint = transportBridge?.activeEndpointUrl()
                if (endpoint == null || transportBridge?.createDedicatedVideoClient() == null) {
                    handleFatalError(stateMachine.currentGeneration, "Trusted PC connection unavailable for video stream.")
                    return
                }
                pendingStartAfterAccept = false
                activeSessionId = sid
                activeStreamToken = tok

                val streamer = WebcamVideoStreamer(
                    clientProvider = { transportBridge?.createDedicatedVideoClient() },
                    ownsClient = true,
                    onQueueSample = ::handleVideoQueuePressure,
                    onKeyframeNeeded = { encoder?.requestSyncFrame() },
                    onStateChanged = { connected, error ->
                        if (connected) {
                            cancelPendingRecovery()
                            _uiState.update {
                                it.copy(
                                    streamStatus = WebcamStreamStatus.STREAMING,
                                    errorMessage = null,
                                    statusNote = "Streaming live to ${it.connectedPcName ?: "Windows PC"}"
                                )
                            }
                            encoder?.requestSyncFrame()
                        } else if (!userStopped && activeSessionId.isNotEmpty()) {
                            scheduleVideoRecovery(error)
                        }
                    }
                )
                videoStreamer = streamer
                dispatcher.consumer = streamer
                lastVideoEndpoint = endpoint
                streamer.connect(endpoint, sid, tok)

                val snap = _uiState.value
                val camera = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
                    ?: snap.availableCameras.firstOrNull()
                val enc = snap.selectedEncoder
                val config = if (camera != null && enc != null) {
                    selectConfigForCurrentOrientation(snap.selectedPreset, camera, enc)
                } else null
                if (camera == null || config == null) {
                    stopCaptureInternal(notifyPc = true, statusNote = "No compatible camera configuration available.")
                    return
                }
                val gen = stateMachine.beginStart() ?: stateMachine.currentGeneration
                dispatcher.reset()
                resetBitrateWindow()
                _uiState.update {
                    it.copy(
                        captureState = WebcamCaptureState.STARTING,
                        streamStatus = WebcamStreamStatus.CONNECTING,
                        activeConfig = config,
                        errorMessage = null,
                        telemetry = WebcamSessionTelemetry(),
                        packetsSent = 0,
                        statusNote = "Connecting video stream to ${it.connectedPcName ?: "Windows PC"}…"
                    )
                }
                // Start encoder/camera off OkHttp's WebSocket reader thread so heartbeats & STOP stay responsive.
                pipelineExecutor.execute {
                    if (userStopped || activeSessionId != sid) return@execute
                    startPipeline(gen, camera, config)
                }
            }
            WebcamBinaryProtocol.MSG_SESSION_REJECT,
            WebcamBinaryProtocol.MSG_SESSION_ERROR -> {
                val reason = payload?.jsonObject?.get("message")?.jsonPrimitive?.content
                    ?: payload?.jsonObject?.get("reason")?.jsonPrimitive?.content
                    ?: "PC rejected the webcam session."
                pendingStartAfterAccept = false
                _uiState.update {
                    it.copy(
                        captureState = WebcamCaptureState.ERROR,
                        streamStatus = WebcamStreamStatus.ERROR,
                        errorMessage = reason,
                        statusNote = reason
                    )
                }
            }
            WebcamBinaryProtocol.MSG_KEYFRAME_REQUEST -> {
                encoder?.requestSyncFrame()
            }
            WebcamBinaryProtocol.MSG_SESSION_STOP -> {
                stopCaptureInternal(notifyPc = false, statusNote = "Webcam stopped from Windows PC.")
            }
            WebcamBinaryProtocol.MSG_START_REQUEST -> {
                val obj = payload?.jsonObject
                val reqId = obj?.get("requestId")?.jsonPrimitive?.content.orEmpty()
                val reqPreset = when (obj?.get("preset")?.jsonPrimitive?.content?.lowercase()) {
                    "data_saver", "480p" -> WebcamPreset.DATA_SAVER
                    "high_quality", "1080p" -> WebcamPreset.HIGH_QUALITY
                    "balanced", "720p" -> WebcamPreset.BALANCED
                    else -> null
                }
                val reqFacing = when (obj?.get("facing")?.jsonPrimitive?.content?.lowercase()) {
                    "front" -> CameraFacing.FRONT
                    "back" -> CameraFacing.BACK
                    else -> null
                }
                val pcName = transportBridge?.activeHostName() ?: "Windows PC"
                val km = appContext.getSystemService(Context.KEYGUARD_SERVICE) as? android.app.KeyguardManager
                val isLocked = km?.isKeyguardLocked == true
                if (reqPreset != null || reqFacing != null) {
                    _uiState.update { cur ->
                        cur.copy(
                            selectedPreset = reqPreset ?: cur.selectedPreset,
                            selectedFacing = reqFacing ?: cur.selectedFacing
                        )
                    }
                }
                refreshCapabilities()
                val hasPerm = _uiState.value.hasCameraPermission

                // Always show the same compact bottom-sheet consent prompt (WebcamRequestActivity).
                // When unlocked, don't also post the duplicate top heads-up notification.
                val launchedDirectly = runCatching {
                    val launchIntent = Intent(appContext, WebcamRequestActivity::class.java).apply {
                        flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
                        putExtra(WebcamRequestActivity.EXTRA_REQUEST_ID, reqId)
                        putExtra(WebcamRequestActivity.EXTRA_PC_NAME, pcName)
                    }
                    appContext.startActivity(launchIntent)
                    true
                }.getOrDefault(false)

                // Always require explicit user approval before starting camera capture from the PC.
                // This also avoids Android 14+ background camera foreground-service start crashes.
                _uiState.update {
                    it.copy(
                        pendingApproval = PendingWebcamApproval(reqId, pcName),
                        statusNote = when {
                            isLocked -> "Unlock phone to allow $pcName to start webcam."
                            !hasPerm -> "Camera permission required for $pcName."
                            else -> "Tap Accept to share your camera with $pcName."
                        }
                    )
                }
                if (isLocked || !launchedDirectly) {
                    WebcamForegroundService.showStartApprovalNotification(appContext, pcName, reqId)
                } else {
                    WebcamForegroundService.dismissApprovalNotification(appContext)
                }
            }
            WebcamBinaryProtocol.MSG_REMOTE_COMMAND -> {
                handleRemoteCommand(payload)
            }
        }
    }

    @Volatile
    private var isPaused: Boolean = false
    @Volatile
    private var flashEnabled: Boolean = false
    @Volatile
    private var currentZoom: Float = 1f

    fun setZoomFromLocal(requested: Float) {
        val applied = captureEngine.applyZoom(requested)
        currentZoom = applied
        val (minZ, maxZ) = captureEngine.getSupportedZoomRange()
        _uiState.update { it.copy(zoom = applied, minZoom = minZ, maxZoom = maxZ) }
        refreshControlCapabilities()
        broadcastRemoteState()
    }

    fun toggleFlashFromLocal() {
        val snap = _uiState.value
        val cam = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
        if (cam?.hasFlash != true || snap.isPaused) return
        val applied = captureEngine.applyFlash(!flashEnabled)
        flashEnabled = applied
        _uiState.update { it.copy(flashEnabled = applied, flashSupported = true) }
        refreshControlCapabilities()
        broadcastRemoteState()
    }

    fun triggerFocusFromLocal() {
        val snap = _uiState.value
        val cam = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
        if (cam?.hasAutofocus == true && !snap.isPaused) {
            captureEngine.triggerAutofocus()
        }
    }

    private fun refreshControlCapabilities() {
        val snap = _uiState.value
        val cam = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
        val (minZ, maxZ) = captureEngine.getSupportedZoomRange()
        _uiState.update {
            it.copy(
                zoom = currentZoom.coerceIn(minZ, maxZ),
                minZoom = minZ,
                maxZoom = maxZ,
                flashSupported = cam?.hasFlash == true,
                flashEnabled = if (cam?.hasFlash == true) flashEnabled else false
            )
        }
    }

    private fun handleRemoteCommand(payload: JsonElement?) {
        val obj = payload?.jsonObject ?: return
        val sessionId = obj["sessionId"]?.jsonPrimitive?.content
        val commandId = obj["commandId"]?.jsonPrimitive?.content.orEmpty()
        val gen = obj["streamGeneration"]?.jsonPrimitive?.longOrNull ?: 0L
        val command = obj["command"]?.jsonPrimitive?.content.orEmpty()
        val value = obj["value"]?.jsonPrimitive?.content

        if (activeSessionId.isEmpty() || sessionId != activeSessionId) {
            sendCommandAck(sessionId.orEmpty(), commandId, gen, command, ok = false, appliedValue = null, error = "No matching active webcam session.")
            return
        }

        val snap = _uiState.value
        val cam = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
        when (command) {
            WebcamBinaryProtocol.CMD_SWITCH_CAMERA -> {
                if (snap.availableCameras.size < 2) {
                    sendCommandAck(activeSessionId, commandId, gen, command, false, null, "Only one camera is available.")
                } else {
                    switchCamera()
                    val next = _uiState.value.selectedFacing.name.lowercase()
                    sendCommandAck(activeSessionId, commandId, gen, command, true, next, null)
                }
            }
            WebcamBinaryProtocol.CMD_SET_QUALITY -> {
                val preset = when (value?.lowercase()) {
                    "data_saver", "480p" -> WebcamPreset.DATA_SAVER
                    "balanced", "720p" -> WebcamPreset.BALANCED
                    "high_quality", "1080p" -> WebcamPreset.HIGH_QUALITY
                    else -> null
                }
                if (preset == null) {
                    sendCommandAck(activeSessionId, commandId, gen, command, false, null, "Unsupported quality preset.")
                } else {
                    selectPreset(preset)
                    sendCommandAck(activeSessionId, commandId, gen, command, true, preset.name.lowercase(), null)
                }
            }
            WebcamBinaryProtocol.CMD_SET_ZOOM -> {
                val requested = value?.toFloatOrNull()
                if (requested == null) {
                    sendCommandAck(activeSessionId, commandId, gen, command, false, null, "Invalid zoom value.")
                } else {
                    val applied = captureEngine.applyZoom(requested)
                    currentZoom = applied
                    val (minZ, maxZ) = captureEngine.getSupportedZoomRange()
                    _uiState.update { it.copy(zoom = applied, minZoom = minZ, maxZoom = maxZ) }
                    sendCommandAck(activeSessionId, commandId, gen, command, true, String.format(java.util.Locale.US, "%.2f", applied), null)
                }
            }
            WebcamBinaryProtocol.CMD_SET_FLASHLIGHT -> {
                val enable = value.equals("on", ignoreCase = true) || value.equals("true", ignoreCase = true)
                if (cam?.hasFlash != true) {
                    sendCommandAck(activeSessionId, commandId, gen, command, false, "off", "Flashlight is not supported on this camera.")
                } else {
                    val applied = captureEngine.applyFlash(enable)
                    flashEnabled = applied
                    _uiState.update { it.copy(flashEnabled = applied, flashSupported = true) }
                    sendCommandAck(activeSessionId, commandId, gen, command, true, if (applied) "on" else "off", null)
                }
            }
            WebcamBinaryProtocol.CMD_TRIGGER_FOCUS -> {
                if (cam?.hasAutofocus != true) {
                    sendCommandAck(activeSessionId, commandId, gen, command, false, null, "Autofocus is not supported on this camera.")
                } else {
                    val ok = captureEngine.triggerAutofocus()
                    sendCommandAck(activeSessionId, commandId, gen, command, ok, if (ok) "triggered" else null, if (ok) null else "Focus trigger failed.")
                }
            }
            WebcamBinaryProtocol.CMD_PAUSE -> {
                pauseSession("Paused from Windows PC.")
                sendCommandAck(activeSessionId, commandId, stateMachine.currentGeneration, command, true, "paused", null)
            }
            WebcamBinaryProtocol.CMD_RESUME -> {
                val ok = if (isPaused) resumeSession() else true
                sendCommandAck(activeSessionId, commandId, stateMachine.currentGeneration, command, ok, if (ok) "active" else null, if (ok) null else "Camera unavailable to resume.")
            }
            WebcamBinaryProtocol.CMD_STOP -> {
                sendCommandAck(activeSessionId, commandId, gen, command, true, "stopped", null)
                stopCaptureInternal(notifyPc = false, statusNote = "Webcam stopped from Windows PC.")
            }
            else -> {
                sendCommandAck(activeSessionId, commandId, gen, command, false, null, "Unsupported command '$command'.")
            }
        }
        refreshControlCapabilities()
        broadcastRemoteState()
    }

    private fun sendCommandAck(
        sessionId: String,
        commandId: String,
        generation: Long,
        command: String,
        ok: Boolean,
        appliedValue: String?,
        error: String?
    ) {
        val ack = buildJsonObject {
            put("sessionId", sessionId)
            put("commandId", commandId)
            put("streamGeneration", generation)
            put("command", command)
            put("ok", ok)
            if (appliedValue != null) put("appliedValue", appliedValue)
            if (error != null) put("error", error)
        }
        transportBridge?.sendControlMessage(WebcamBinaryProtocol.MSG_REMOTE_COMMAND_ACK, ack)
    }

    private fun broadcastRemoteState() {
        val sid = activeSessionId
        if (sid.isEmpty()) return
        val snap = _uiState.value
        val cam = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
        val (minZ, maxZ) = captureEngine.getSupportedZoomRange()
        val stateJson = buildJsonObject {
            put("sessionId", sid)
            put("streamGeneration", stateMachine.currentGeneration)
            put("state", if (isPaused) "paused" else snap.streamStatus.name.lowercase())
            put("facing", if (snap.selectedFacing == CameraFacing.FRONT) "front" else "back")
            put("preset", snap.selectedPreset.name.lowercase())
            put("width", snap.activeConfig?.width ?: 0)
            put("height", snap.activeConfig?.height ?: 0)
            put("fps", snap.activeConfig?.fps ?: 0)
            put("encoderName", snap.activeConfig?.codecName ?: "")
            put("zoom", currentZoom.toDouble())
            put("minZoom", minZ.toDouble())
            put("maxZoom", maxZ.toDouble())
            put("flashSupported", cam?.hasFlash == true)
            put("flashEnabled", flashEnabled)
            put("focusSupported", cam?.hasAutofocus == true)
            put("focusMode", if (cam?.hasAutofocus == true) "continuous" else "fixed")
            put("paused", isPaused)
        }
        transportBridge?.sendControlMessage(WebcamBinaryProtocol.MSG_REMOTE_STATE, stateJson)
    }

    fun refreshCapabilities() {
        val hasPerm = ContextCompat.checkSelfPermission(
            appContext,
            Manifest.permission.CAMERA
        ) == PackageManager.PERMISSION_GRANTED
        val cameras = WebcamCapabilityDiscovery.discoverCameras(appContext)
        val enc = WebcamCapabilityDiscovery.selectBestAvcEncoder()

        _uiState.update { cur ->
            val validFacing = if (cameras.any { it.facing == cur.selectedFacing }) {
                cur.selectedFacing
            } else {
                cameras.firstOrNull()?.facing ?: CameraFacing.BACK
            }
            val cam = cameras.firstOrNull { it.facing == validFacing }
            val previewConfig = if (cam != null && enc != null) {
                WebcamConfigSelector.selectBestConfig(cur.selectedPreset, cam, enc)
            } else {
                null
            }
            cur.copy(
                hasCameraPermission = hasPerm,
                availableCameras = cameras,
                selectedFacing = validFacing,
                selectedEncoder = enc,
                activeConfig = if (cur.captureState == WebcamCaptureState.CAPTURING) cur.activeConfig else previewConfig
            )
        }
    }

    fun attachPreviewSurface(surface: Surface?) {
        previewSurface = surface
        val cur = stateMachine.currentState
        if (!isPaused && (cur == WebcamCaptureState.STARTING || cur == WebcamCaptureState.CAPTURING || cur == WebcamCaptureState.RECONFIGURING)) {
            captureEngine.attachPreviewSurfaceToActiveSession(surface)
        }
    }

    fun startCapture() {
        refreshCapabilities()
        val snap = _uiState.value
        if (!snap.hasCameraPermission) {
            _uiState.update {
                it.copy(
                    captureState = WebcamCaptureState.ERROR,
                    streamStatus = WebcamStreamStatus.ERROR,
                    errorMessage = "Camera permission is required before starting the webcam."
                )
            }
            return
        }

        val camera = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing }
            ?: snap.availableCameras.firstOrNull()
        val enc = snap.selectedEncoder
        if (camera == null || enc == null) {
            _uiState.update {
                it.copy(
                    captureState = WebcamCaptureState.ERROR,
                    streamStatus = WebcamStreamStatus.ERROR,
                    errorMessage = "No compatible Camera2 + H.264 surface encoder found on this device."
                )
            }
            return
        }

        val config = selectConfigForCurrentOrientation(snap.selectedPreset, camera, enc)
        if (config == null) {
            _uiState.update {
                it.copy(
                    captureState = WebcamCaptureState.ERROR,
                    streamStatus = WebcamStreamStatus.ERROR,
                    errorMessage = "Selected preset is unsupported by this camera/encoder."
                )
            }
            return
        }

        val bridge = transportBridge
        val hostName = bridge?.activeHostName()
        if (bridge == null || hostName == null || bridge.activeEndpointUrl() == null || bridge.activePinnedClient() == null) {
            _uiState.update {
                it.copy(
                    streamStatus = WebcamStreamStatus.WAITING_FOR_PC,
                    errorMessage = "Connect a trusted Windows PC first.",
                    statusNote = "Waiting for trusted PC connection."
                )
            }
            return
        }

        userStopped = false
        pendingStartAfterAccept = true
        val reqPayload = buildJsonObject {
            put("width", config.width)
            put("height", config.height)
            put("fps", config.fps)
            put("deviceName", Build.MODEL ?: "Android")
        }
        val sent = bridge.sendControlMessage(WebcamBinaryProtocol.MSG_SESSION_REQUEST, reqPayload)
        if (!sent) {
            pendingStartAfterAccept = false
            _uiState.update {
                it.copy(
                    streamStatus = WebcamStreamStatus.ERROR,
                    errorMessage = "Could not send webcam session request to $hostName.",
                    statusNote = "Failed to contact Windows PC."
                )
            }
            return
        }

        _uiState.update {
            it.copy(
                streamStatus = WebcamStreamStatus.CONNECTING,
                connectedPcName = hostName,
                activeConfig = config,
                errorMessage = null,
                statusNote = "Requesting webcam session on $hostName…"
            )
        }
    }

    private fun selectConfigForCurrentOrientation(
        preset: WebcamPreset,
        camera: CameraCapabilityInfo,
        encoder: EncoderCapabilityInfo
    ): WebcamVideoConfig? {
        val rot = WebcamOrientation.computeClockwiseVideoRotation(
            sensorOrientationDeg = camera.sensorOrientationDeg,
            deviceOrientationCwDeg = deviceOrientationCwDeg,
            isFrontCamera = camera.facing == CameraFacing.FRONT
        )
        return WebcamConfigSelector.selectLiveConfig(
            preset = preset,
            camera = camera,
            encoder = encoder,
            isPortrait = (rot == 90 || rot == 270)
        )
    }

    @Volatile
    private var pendingReconfigureRequested: Boolean = false
    private var encoderThread: android.os.HandlerThread? = null
    private var encoderHandler: android.os.Handler? = null

    private fun getOrCreateEncoderHandler(): android.os.Handler {
        val existing = encoderHandler
        if (existing != null && encoderThread?.isAlive == true) return existing
        val thread = android.os.HandlerThread("nexus-h264-encoder").apply { start() }
        encoderThread = thread
        return android.os.Handler(thread.looper).also { encoderHandler = it }
    }

    private fun startPipeline(gen: Long, camera: CameraCapabilityInfo, config: WebcamVideoConfig, reuseOpenCamera: Boolean = false) {
        try {
            startOrientationListener()
            targetPresetBitrateBps = config.bitrateBps
            currentAdaptiveBitrateBps = config.bitrateBps
            lastBitrateAdjustNs = System.nanoTime()
            lastCongestionNs = 0L
            val encHandler = getOrCreateEncoderHandler()
            val isFront = camera.facing == CameraFacing.FRONT
            val surfaceEncoder = H264SurfaceEncoder(
                sessionId = activeSessionId,
                streamGeneration = gen,
                config = config,
                rotationProvider = {
                    WebcamOrientation.computeClockwiseVideoRotation(
                        sensorOrientationDeg = camera.sensorOrientationDeg,
                        deviceOrientationCwDeg = deviceOrientationCwDeg,
                        isFrontCamera = isFront
                    )
                },
                callbackHandler = encHandler,
                onAccessUnit = { unit -> handleEncodedUnit(gen, unit) },
                onError = { msg -> handleFatalError(gen, msg) }
            )
            val encoderSurface = surfaceEncoder.start()
            encoder = surfaceEncoder

            val facingLabel = if (camera.facing == CameraFacing.FRONT) "Front camera" else "Rear camera"
            WebcamForegroundService.start(appContext, "$facingLabel • ${config.resolutionLabel}")

            if (!reuseOpenCamera || !captureEngine.reconfigureOutputs(gen, camera, config, encoderSurface, previewSurface)) {
                captureEngine.openAndStart(gen, camera, config, encoderSurface, previewSurface)
            }
        } catch (e: Exception) {
            handleFatalError(gen, "Failed to start encoder: ${e.message ?: e::class.java.simpleName}")
        }
    }

    fun switchCamera() {
        val snap = _uiState.value
        if (snap.availableCameras.size < 2) return
        val nextFacing = if (snap.selectedFacing == CameraFacing.BACK) CameraFacing.FRONT else CameraFacing.BACK
        flashEnabled = false
        currentZoom = 1f
        _uiState.update {
            it.copy(
                selectedFacing = nextFacing,
                activeFacing = if (stateMachine.currentState == WebcamCaptureState.CAPTURING) it.activeFacing else nextFacing,
                flashEnabled = false,
                flashSupported = snap.availableCameras.firstOrNull { c -> c.facing == nextFacing }?.hasFlash == true,
                zoom = 1f
            )
        }

        if (stateMachine.currentState == WebcamCaptureState.CAPTURING) {
            reconfigureActiveSession(sameCameraDevice = false)
        } else if (stateMachine.currentState == WebcamCaptureState.STARTING || stateMachine.currentState == WebcamCaptureState.RECONFIGURING) {
            pendingReconfigureRequested = true
        } else {
            refreshCapabilities()
        }
    }

    fun selectPreset(preset: WebcamPreset) {
        if (_uiState.value.selectedPreset == preset) return
        _uiState.update { it.copy(selectedPreset = preset) }

        if (stateMachine.currentState == WebcamCaptureState.CAPTURING) {
            reconfigureActiveSession(sameCameraDevice = true)
        } else if (stateMachine.currentState == WebcamCaptureState.STARTING || stateMachine.currentState == WebcamCaptureState.RECONFIGURING) {
            pendingReconfigureRequested = true
        } else {
            refreshCapabilities()
        }
    }

    private fun reconfigureActiveSession(sameCameraDevice: Boolean = true) {
        val gen = stateMachine.beginReconfigure()
        if (gen == null) {
            if (stateMachine.currentState == WebcamCaptureState.STARTING || stateMachine.currentState == WebcamCaptureState.RECONFIGURING) {
                pendingReconfigureRequested = true
            }
            return
        }
        pendingReconfigureRequested = false

        val snap = _uiState.value
        val camera = snap.availableCameras.firstOrNull { it.facing == snap.selectedFacing } ?: return
        val enc = snap.selectedEncoder ?: return
        val config = selectConfigForCurrentOrientation(snap.selectedPreset, camera, enc) ?: return

        if (sameCameraDevice && snap.activeFacing == snap.selectedFacing) {
            encoder?.stopAndRelease()
            encoder = null
        } else {
            teardownPipelineOnly()
        }

        resetBitrateWindow()
        _uiState.update {
            it.copy(
                captureState = WebcamCaptureState.RECONFIGURING,
                activeConfig = config,
                errorMessage = null,
                statusNote = "Switching to ${camera.facing.name.lowercase()} camera (${config.resolutionLabel})…"
            )
        }
        // Broadcast new (streamGeneration -> facing) BEFORE the new camera emits its first frame,
        // so Windows can apply the exact mirror transform on the very first frame of this generation.
        broadcastRemoteState()
        startPipeline(gen, camera, config, reuseOpenCamera = sameCameraDevice && snap.activeFacing == snap.selectedFacing)
    }

    fun stopCapture() {
        stopCaptureInternal(notifyPc = true, statusNote = "Webcam stopped.")
    }

    private fun stopCaptureInternal(notifyPc: Boolean, statusNote: String) {
        userStopped = true
        pendingStartAfterAccept = false
        pendingReconfigureRequested = false
        isPaused = false
        flashEnabled = false
        _uiState.update { it.copy(flashEnabled = false) }
        cancelPendingRecovery()
        val sid = activeSessionId
        activeSessionId = ""
        activeStreamToken = ""

        if (notifyPc && sid.isNotEmpty()) {
            val stopPayload = buildJsonObject {
                put("sessionId", sid)
                put("reason", "Stopped by user on Android.")
            }
            transportBridge?.sendControlMessage(WebcamBinaryProtocol.MSG_SESSION_STOP, stopPayload)
        }

        val gen = stateMachine.beginStop()
        dispatcher.consumer = null
        videoStreamer?.disconnect()
        videoStreamer = null
        teardownPipelineOnly()
        WebcamForegroundService.stop(appContext)
        stateMachine.markIdle(gen)
        val hasPc = transportBridge?.activeHostName() != null
        _uiState.update {
            it.copy(
                captureState = WebcamCaptureState.IDLE,
                streamStatus = if (hasPc) WebcamStreamStatus.STOPPED else WebcamStreamStatus.WAITING_FOR_PC,
                packetsSent = 0,
                statusNote = statusNote
            )
        }
    }

    private fun teardownPipelineOnly() {
        stopOrientationListener()
        captureEngine.closeSessionAndDevice()
        encoder?.stopAndRelease()
        encoder = null
    }

    private fun handleSessionReady(gen: Long) {
        if (!stateMachine.markCapturing(gen)) return
        val cfg = _uiState.value.activeConfig
        val streaming = videoStreamer?.isConnected() == true
        _uiState.update {
            it.copy(
                captureState = WebcamCaptureState.CAPTURING,
                activeFacing = it.selectedFacing,
                streamStatus = if (streaming) WebcamStreamStatus.STREAMING else WebcamStreamStatus.CONNECTING,
                errorMessage = null,
                statusNote = when {
                    streaming && cfg != null -> "Streaming live to ${it.connectedPcName ?: "Windows PC"} (${cfg.resolutionLabel})"
                    cfg != null -> "Connecting video stream (${cfg.resolutionLabel})…"
                    else -> "Connecting video stream…"
                }
            )
        }
        refreshControlCapabilities()
        broadcastRemoteState()
        if (pendingReconfigureRequested) {
            pendingReconfigureRequested = false
            val curSnap = _uiState.value
            val curCfg = curSnap.activeConfig
            val targetCamera = curSnap.availableCameras.firstOrNull { it.facing == curSnap.selectedFacing }
            val enc = curSnap.selectedEncoder
            val desiredCfg = if (targetCamera != null && enc != null) {
                selectConfigForCurrentOrientation(curSnap.selectedPreset, targetCamera, enc)
            } else null
            if (curSnap.selectedFacing != curSnap.activeFacing ||
                (desiredCfg != null && curCfg != null && (desiredCfg.width != curCfg.width || desiredCfg.height != curCfg.height))
            ) {
                reconfigureActiveSession(sameCameraDevice = curSnap.selectedFacing == curSnap.activeFacing)
            }
        }
    }

    private fun handleEncodedUnit(gen: Long, unit: EncodedVideoAccessUnit) {
        if (!stateMachine.isCurrentGeneration(gen)) return
        val accepted = dispatcher.offer(unit)

        if (!unit.isCodecConfig) {
            val nowNs = System.nanoTime()
            val (encFps, encKbps) = encodedRateMeter.record(unit.payload.size.toLong(), nowNs)
            if (accepted && videoStreamer?.isConnected() == true) {
                transmittedRateMeter.record(unit.payload.size.toLong(), nowNs)
            }
            val sentCount = videoStreamer?.totalPacketsSent() ?: 0L
            val isConnected = videoStreamer?.isConnected() == true
            val nextTelemetry = dispatcher.snapshotTelemetry(encFps, encKbps)
            if (nextTelemetry.framesEncoded == 1L || nextTelemetry.framesEncoded % 5L == 0L) {
                _uiState.update {
                    it.copy(
                        telemetry = nextTelemetry,
                        packetsSent = sentCount,
                        streamStatus = if (isConnected) WebcamStreamStatus.STREAMING else it.streamStatus
                    )
                }
            }
        }
    }

    private fun handleFatalError(gen: Long, message: String) {
        if (!stateMachine.isCurrentGeneration(gen)) return
        stateMachine.markError(gen)
        dispatcher.consumer = null
        videoStreamer?.disconnect()
        videoStreamer = null
        teardownPipelineOnly()
        _uiState.update {
            it.copy(
                captureState = WebcamCaptureState.ERROR,
                streamStatus = WebcamStreamStatus.ERROR,
                errorMessage = message,
                statusNote = "Capture stopped due to an error."
            )
        }
        WebcamForegroundService.stop(appContext)
    }

    private fun resetBitrateWindow() {
        encodedRateMeter.reset()
        transmittedRateMeter.reset()
    }

    companion object {
        @Volatile
        private var instance: WebcamSessionController? = null

        fun getInstance(context: Context): WebcamSessionController {
            return instance ?: synchronized(this) {
                instance ?: WebcamSessionController(context.applicationContext).also { instance = it }
            }
        }
    }
}
