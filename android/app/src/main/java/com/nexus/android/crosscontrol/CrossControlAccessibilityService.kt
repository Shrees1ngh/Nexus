package com.nexus.android.crosscontrol

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.app.KeyguardManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.res.Configuration
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.util.Log
import android.view.Choreographer
import android.view.Gravity
import android.view.View
import android.view.WindowManager
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import android.widget.TextView
import androidx.core.content.ContextCompat
import com.nexus.android.NexusApplication
import com.nexus.android.screen.ScreenMirrorController
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.put

/** Seamless mouse-sharing AccessibilityService. Never reads accessibility nodes or text. */
class CrossControlAccessibilityService : AccessibilityService() {
    companion object {
        private const val TAG = "NexusCrossControl"
        @Volatile private var instance: CrossControlAccessibilityService? = null
        private val _diagnostics = MutableStateFlow(CrossControlDiagnosticsSnapshot())
        val diagnostics: StateFlow<CrossControlDiagnosticsSnapshot> = _diagnostics.asStateFlow()

        @Volatile private var lastLogMs = 0L
        @Volatile private var lastAckMs = 0L

        fun available() = instance != null
        fun isArmed() = instance?.gate?.isActive == true
        fun isArmedFor(peer: CrossControlPeer): Boolean {
            val svc = instance ?: return false
            return svc.gate.check(peer) && svc.isUsable()
        }

        fun broadcastStatus() {
            val svc = instance ?: return
            if (Looper.myLooper() == Looper.getMainLooper()) svc.emitStatus()
            else svc.main.post { svc.emitStatus() }
        }

        fun handleSessionRequest(peer: CrossControlPeer, payload: JsonElement?) {
            val svc = instance
            if (svc == null) {
                Log.w(TAG, "SessionRequest rejected: service_unavailable")
                return
            }
            if (Looper.myLooper() == Looper.getMainLooper()) {
                svc.onSessionRequest(peer, payload)
            } else {
                svc.main.post { svc.onSessionRequest(peer, payload) }
            }
        }

        fun stop(reason: String = "external_stop") {
            val svc = instance ?: return
            val notify = reason == "user_manual_stop" || reason == "authorization_revoked"
            if (Looper.myLooper() == Looper.getMainLooper()) svc.stopLocal(reason, notifyRemote = notify)
            else svc.main.post { svc.stopLocal(reason, notifyRemote = notify) }
        }

        fun deliver(peer: CrossControlPeer, payload: JsonElement?) {
            val svc = instance
            if (svc == null) {
                recordRejection("service_unavailable")
                return
            }
            svc.receive(peer, payload)
        }

        fun deliverKey(peer: CrossControlPeer, payload: JsonElement?) {
            val svc = instance ?: return
            val obj = payload as? JsonObject ?: return
            if (svc.mirrorId != null || "mirrorId" in obj) {
                svc.main.post {
                    if (svc.mirrorId != null && svc.permitsInput(peer, obj) && svc.isUsable())
                        svc.handleAccessibilityKey(peer, obj)
                }
                return
            }
            if (CrossControlInputMethodService.isActive()) {
                CrossControlInputMethodService.deliverKey(peer, payload)
                return
            }
            if (!isArmedFor(peer)) return
            svc.main.post { if (svc.mirrorId == null) svc.handleAccessibilityKey(peer, payload) }
        }

        fun recordTransportRejection(reason: String) {
            recordRejection(reason)
            instance?.emitAck(force = false)
        }

        fun updateAuthorizedState(authorized: Boolean) {
            _diagnostics.update { it.copy(authorized = authorized) }
            broadcastStatus()
        }

        private fun recordRejection(reason: String) {
            _diagnostics.update {
                it.copy(
                    receivedCount = it.receivedCount + 1,
                    rejectedCount = it.rejectedCount + 1,
                    lastRejectionReason = reason
                )
            }
            logRateLimited("Rejected input: $reason")
        }

        private fun logRateLimited(msg: String) {
            val now = SystemClock.elapsedRealtime()
            if (now - lastLogMs >= 1000) {
                lastLogMs = now
                Log.i(TAG, msg)
            }
        }
    }

    private val main = Handler(Looper.getMainLooper())
    private val gestureCallbacks = Handler(Looper.getMainLooper())
    private val windows by lazy { getSystemService(WindowManager::class.java) }
    private val gate = CrossControlGate()
    @Volatile private var mirrorId: String? = null

    private fun permitsInput(peer: CrossControlPeer, obj: JsonObject): Boolean {
        val id = mirrorId ?: return "mirrorId" !in obj
        val nonce = (obj["nonce"] as? JsonPrimitive)?.content ?: return false
        return (obj["mirrorId"] as? JsonPrimitive)?.content == id && gate.check(peer, nonce) &&
            currentPeer() == peer && isPeerAuthorized(peer.id) && ScreenMirrorController.canControl(id, peer)
    }
    @Volatile private var cursor: CursorView? = null
    private var stopView: TextView? = null
    private var receiverRegistered = false
    private var gestureInFlight = false
    private var pendingScrollDx = 0f
    private var pendingScrollDy = 0f
    private var armedPeer: CrossControlPeer? = null
    private var activeEdge: String = "right"
    private var armedAtElapsedMs: Long = 0L

    private val screenReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            when (intent?.action) {
                Intent.ACTION_SCREEN_OFF -> {
                    stopLocal("device_locked_or_screen_off", notifyRemote = true)
                    emitStatus()
                }
                Intent.ACTION_SCREEN_ON, Intent.ACTION_USER_PRESENT -> {
                    emitStatus()
                }
            }
        }
    }

    private val watchdog = object : Runnable {
        override fun run() {
            if (!gate.isActive) return
            val peer = currentPeer()
            val authorized = peer != null && isPeerAuthorized(peer.id)
            val reason = when {
                !isUsable() -> "device_locked_or_screen_off"
                peer == null -> "disconnected"
                !authorized -> "authorization_revoked"
                mirrorId?.let { !ScreenMirrorController.canControl(it, peer) } == true -> "mirror_ended"
                else -> gate.checkReason(peer)
            }
            if (reason != null) {
                stopLocal(reason, notifyRemote = true)
                emitStatus()
            } else {
                main.postDelayed(this, 250)
            }
        }
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        val filter = IntentFilter().apply {
            addAction(Intent.ACTION_SCREEN_OFF)
            addAction(Intent.ACTION_SCREEN_ON)
            addAction(Intent.ACTION_USER_PRESENT)
        }
        ContextCompat.registerReceiver(this, screenReceiver, filter, ContextCompat.RECEIVER_NOT_EXPORTED)
        receiverRegistered = true
        instance = this
        _diagnostics.update { it.copy(serviceAvailable = true) }
        Log.i(TAG, "AccessibilityService connected")
        emitStatus()
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        gestureInFlight = false
        cursor?.invalidate()
        emitStatus()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit
    override fun onInterrupt() = stopLocal("service_interrupted", notifyRemote = true)
    override fun onUnbind(intent: Intent?): Boolean {
        stopLocal("service_unbound", notifyRemote = true)
        currentPeer()?.let { peer ->
            containerOrNull()?.sendCrossControlMessage(
                peer,
                CrossControlProtocol.STATUS,
                buildJsonObject {
                    put("serviceAvailable", false)
                    put("authorized", isPeerAuthorized(peer.id))
                    put("unlocked", isUsable())
                    put("ready", false)
                }
            )
        }
        if (instance === this) {
            instance = null
            _diagnostics.update { it.copy(serviceAvailable = false, armed = false, cursorOverlayActive = false) }
        }
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        if (instance === this) {
            instance = null
            _diagnostics.update { it.copy(serviceAvailable = false, armed = false, cursorOverlayActive = false) }
        }
        stopLocal("service_destroyed", notifyRemote = true)
        if (receiverRegistered) {
            runCatching { unregisterReceiver(screenReceiver) }
            receiverRegistered = false
        }
        super.onDestroy()
    }

    private fun containerOrNull() = runCatching { (application as NexusApplication).container }.getOrNull()
    private fun currentPeer(): CrossControlPeer? = containerOrNull()?.activeCrossControlPeer()
    private fun isPeerAuthorized(hostId: String): Boolean = containerOrNull()?.isCrossControlAuthorized(hostId) == true

    private fun isUsable(): Boolean = getSystemService(PowerManager::class.java).isInteractive &&
        !getSystemService(KeyguardManager::class.java).isKeyguardLocked

    private fun currentScreenMetrics(): Triple<Int, Int, Int> {
        val dm = resources.displayMetrics
        val rot = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            runCatching { display?.rotation ?: 0 }.getOrDefault(0)
        } else 0
        return Triple(dm.widthPixels, dm.heightPixels, rot)
    }

    private fun emitStatus(targetPeer: CrossControlPeer? = currentPeer()) {
        val peer = targetPeer ?: return
        val authorized = isPeerAuthorized(peer.id)
        val unlocked = isUsable()
        val ready = authorized && unlocked
        val (w, h, rot) = currentScreenMetrics()
        _diagnostics.update { it.copy(serviceAvailable = true, authorized = authorized) }
        containerOrNull()?.sendCrossControlMessage(
            peer,
            CrossControlProtocol.STATUS,
            buildJsonObject {
                put("serviceAvailable", true)
                put("authorized", authorized)
                put("unlocked", unlocked)
                put("ready", ready)
                put("screenWidth", w)
                put("screenHeight", h)
                put("rotation", rot)
            }
        )
    }

    private fun onSessionRequest(peer: CrossControlPeer, payload: JsonElement?) {
        val obj = payload as? JsonObject
        val nonce = (obj?.get("nonce") as? JsonPrimitive)?.content ?: ""
        val edge = (obj?.get("edge") as? JsonPrimitive)?.content?.takeIf { CrossControlProtocol.isValidEdge(it) } ?: "right"
        val entryY = ((obj?.get("entryY") as? JsonPrimitive)?.doubleOrNull ?: 0.5).coerceIn(0.02, 0.98)

        val authorized = isPeerAuthorized(peer.id)
        _diagnostics.update { it.copy(authorized = authorized) }

        if (nonce.isBlank()) {
            sendSessionAck(peer, nonce, false, "missing_nonce")
            return
        }
        if (currentPeer() != peer) {
            sendSessionAck(peer, nonce, false, "peer_mismatch")
            return
        }
        if (!authorized) {
            sendSessionAck(peer, nonce, false, "not_authorized_on_phone")
            emitStatus(peer)
            return
        }
        if (!isUsable()) {
            sendSessionAck(peer, nonce, false, "phone_locked_or_screen_off")
            emitStatus(peer)
            return
        }

        val requestedMirror = (obj?.get("mirrorId") as? JsonPrimitive)?.content
        if (requestedMirror != null && !ScreenMirrorController.canControl(requestedMirror, peer)) {
            sendSessionAck(peer, nonce, false, "mirror_not_allowed")
            return
        }
        if (mirrorId != null && requestedMirror == null) {
            sendSessionAck(peer, nonce, false, "mirror_busy")
            return
        }
        val ok = armLocal(peer, nonce, edge, entryY.toFloat(), requestedMirror)
        sendSessionAck(peer, nonce, ok, if (ok) null else "overlay_failed")
    }

    private fun sendSessionAck(peer: CrossControlPeer, nonce: String, accepted: Boolean, reason: String?) {
        val (w, h, rot) = currentScreenMetrics()
        val payload = buildJsonObject {
            put("nonce", nonce)
            put("accepted", accepted)
            if (accepted) mirrorId?.let { put("mirrorId", it) }
            if (reason != null) put("reason", reason)
            put("screenWidth", w)
            put("screenHeight", h)
            put("rotation", rot)
            put("serviceAvailable", true)
            put("authorized", isPeerAuthorized(peer.id))
        }
        containerOrNull()?.sendCrossControlMessage(peer, CrossControlProtocol.SESSION_ACK, payload)
    }

    private fun armLocal(peer: CrossControlPeer, nonce: String, edge: String, entryY: Float, requestedMirror: String?): Boolean {
        stopLocal("rearm_reset", notifyRemote = false, emitAckAfter = false)
        mirrorId = requestedMirror
        return try {
            val pointer = CursorView(this).apply {
                setInitialFraction(if (edge == "left") 0.94f else 0.06f, entryY)
            }
            cursor = pointer
            val cursorParams = WindowManager.LayoutParams(
                WindowManager.LayoutParams.MATCH_PARENT,
                WindowManager.LayoutParams.MATCH_PARENT,
                WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
                WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                    WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE or
                    WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
                PixelFormat.TRANSLUCENT
            ).apply {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                    layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                }
            }
            windows.addView(pointer, cursorParams)
            if (requestedMirror == null) pointer.startLoop() else pointer.alpha = 0f

            val d = resources.displayMetrics.density
            val stopButton = TextView(this).apply {
                text = "Cross Control · STOP"
                setTextColor(Color.rgb(20, 22, 23))
                typeface = Typeface.create(Typeface.DEFAULT, Typeface.BOLD)
                textSize = 12f
                background = GradientDrawable().apply {
                    shape = GradientDrawable.RECTANGLE
                    cornerRadius = 999f * d
                    setColor(Color.rgb(213, 218, 149))
                    setStroke((1.5f * d).toInt(), Color.rgb(20, 22, 23))
                }
                val padH = (12 * d).toInt()
                val padV = (7 * d).toInt()
                setPadding(padH, padV, padH, padV)
                elevation = 6f * d
                setOnClickListener { stopLocal("user_stop_pill", notifyRemote = true) }
            }
            stopView = stopButton
            windows.addView(
                stopButton,
                WindowManager.LayoutParams(
                    WindowManager.LayoutParams.WRAP_CONTENT,
                    WindowManager.LayoutParams.WRAP_CONTENT,
                    WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
                    WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE,
                    PixelFormat.TRANSLUCENT
                ).apply {
                    gravity = Gravity.TOP or Gravity.END
                    x = (12 * d).toInt()
                    y = (12 * d).toInt()
                }
            )
            activeEdge = edge
            armedAtElapsedMs = SystemClock.elapsedRealtime()
            gate.arm(peer, nonce, armedAtElapsedMs)
            armedPeer = peer
            _diagnostics.update {
                it.copy(
                    serviceAvailable = true,
                    authorized = true,
                    armed = true,
                    cursorOverlayActive = true,
                    lastRejectionReason = "none"
                )
            }
            main.post(watchdog)
            Log.i(TAG, "Armed seamless session peer=${peer.id} edge=$edge")
            emitAck(force = true, targetPeer = peer)
            true
        } catch (ex: Exception) {
            _diagnostics.update { it.copy(lastRejectionReason = "overlay_add_failed:${ex.javaClass.simpleName}") }
            Log.e(TAG, "Failed to add Cross Control overlay", ex)
            stopLocal("overlay_add_failed", notifyRemote = false)
            false
        }
    }

    private fun stopLocal(reason: String = "stopped", notifyRemote: Boolean = false, emitAckAfter: Boolean = true) {
        val wasActive = gate.isActive || cursor != null || stopView != null
        val prevPeer = armedPeer ?: currentPeer()
        if (reason == "user_stop_pill" || reason == "user_manual_stop" || reason == "authorization_revoked")
            mirrorId?.let { ScreenMirrorController.revokeControl(it) }
        mirrorId = null
        gate.stop()
        armedPeer = null
        gestureInFlight = false
        pendingScrollDx = 0f
        pendingScrollDy = 0f
        main.removeCallbacksAndMessages(null)
        cursor?.let {
            it.stopLoop()
            runCatching { windows.removeViewImmediate(it) }
        }
        stopView?.let { runCatching { windows.removeViewImmediate(it) } }
        cursor = null
        stopView = null
        _diagnostics.update {
            it.copy(
                armed = false,
                cursorOverlayActive = false,
                lastRejectionReason = if (wasActive && reason != "rearm_reset") reason else it.lastRejectionReason
            )
        }
        if (wasActive && reason != "rearm_reset") {
            Log.i(TAG, "Stopped Cross Control ($reason)")
            if (notifyRemote && prevPeer != null) {
                containerOrNull()?.sendCrossControlMessage(
                    prevPeer,
                    CrossControlProtocol.SESSION_STOP,
                    buildJsonObject { put("reason", reason) }
                )
            }
            if (emitAckAfter && prevPeer != null) emitAck(force = true, targetPeer = prevPeer)
        }
    }

    private fun receive(peer: CrossControlPeer, payload: JsonElement?) {
        val obj = payload as? JsonObject ?: run { recordTransportRejection("invalid_payload_object"); return }
        if (("mirrorId" in obj) != (mirrorId != null)) return
        val action = (obj["action"] as? JsonPrimitive)?.takeIf { it.isString }?.content
            ?: run { recordTransportRejection("missing_action"); return }
        if (!CrossControlProtocol.isValidAction(action)) {
            recordTransportRejection("unsupported_action:$action")
            return
        }
        val nonce = (obj["nonce"] as? JsonPrimitive)?.takeIf { it.isString }?.content
        var dx = (obj["dx"] as? JsonPrimitive)?.doubleOrNull ?: 0.0
        var dy = (obj["dy"] as? JsonPrimitive)?.doubleOrNull ?: 0.0
        if (!CrossControlProtocol.isValidDelta(dx, dy)) {
            recordTransportRejection("invalid_delta")
            return
        }

        val received = SystemClock.elapsedRealtime()
        val admit = gate.admitWithReason(peer, action, received, nonce)
        val ticket = admit.ticket
        if (ticket == null) {
            recordTransportRejection(admit.rejectionReason ?: "gate_rejected")
            return
        }

        _diagnostics.update {
            it.copy(
                receivedCount = it.receivedCount + 1,
                acceptedCount = it.acceptedCount + 1
            )
        }

        // Fast path for move: update CursorView target immediately without main.post queue lag
        if (action == "move") {
            if (mirrorId != null) return
            val v = cursor ?: return
            val d = resources.displayMetrics.density
            val minX = if (activeEdge == "left") 4f * d else 0f
            val maxXInset = if (activeEdge == "right") 12f * d else 0f
            val result = v.applyRelativeMove(dx.toFloat(), dy.toFloat(), minX, maxXInset) ?: return
            val (nextX, nextYFrac, w) = result
            if (received - armedAtElapsedMs > 450) {
                val crossedReturn = (activeEdge == "left" && nextX >= (w - 2)) ||
                    (activeEdge == "right" && nextX <= 1f)
                if (crossedReturn) {
                    val activeNonce = gate.currentNonce() ?: ""
                    main.post {
                        if (!gate.isTicketCurrent(ticket)) return@post
                        stopLocal("edge_return", notifyRemote = false)
                        containerOrNull()?.sendCrossControlMessage(
                            peer,
                            CrossControlProtocol.EDGE_RETURN,
                            buildJsonObject {
                                put("nonce", activeNonce)
                                put("yFraction", nextYFrac.toDouble())
                            }
                        )
                    }
                }
            }
            emitAck(force = false, targetPeer = peer)
            return
        }

        main.post {
            if (action == "stop") {
                if (gate.isTicketCurrent(ticket)) stopLocal("remote_stop", notifyRemote = false)
                return@post
            }
            val now = SystemClock.elapsedRealtime()
            if (!gate.isTicketCurrent(ticket) || !permitsInput(peer, obj)) {
                recordTransportRejection("stale_ticket")
                return@post
            }
            if (now - received > 250) {
                recordTransportRejection("ui_dispatch_stale")
                return@post
            }
            if (!isUsable()) {
                stopLocal("device_locked_or_screen_off", notifyRemote = true)
                emitStatus(peer)
                return@post
            }
            val curPeer = currentPeer()
            if (curPeer == null || !isPeerAuthorized(curPeer.id)) {
                stopLocal("authorization_revoked", notifyRemote = true)
                emitStatus(peer)
                return@post
            }
            val v = cursor ?: run {
                recordTransportRejection("cursor_overlay_missing")
                return@post
            }
            val w = v.width
            val h = v.height
            if (w <= 1 || h <= 1) {
                recordTransportRejection("cursor_overlay_not_laid_out")
                return@post
            }

            if (mirrorId != null) {
                val frame = ScreenMirrorController.uiState.value
                fun point(x: String, y: String) = CrossControlProtocol.displayPoint(
                    (obj[x] as? JsonPrimitive)?.doubleOrNull ?: Double.NaN,
                    (obj[y] as? JsonPrimitive)?.doubleOrNull ?: Double.NaN, frame.width, frame.height, w, h)
                val end = point("x", "y") ?: return@post
                v.setInitialFraction(end.first, end.second)
                if (action == "drag") {
                    val start = point("startX", "startY") ?: return@post
                    dx = (end.first - start.first).toDouble() * (w - 1)
                    dy = (end.second - start.second).toDouble() * (h - 1)
                }
            }
            if (action == "right_click") {
                val ok = performGlobalAction(GLOBAL_ACTION_BACK)
                _diagnostics.update { it.copy(lastGestureResult = if (ok) "back_ok" else "back_failed") }
                emitAck(force = true, targetPeer = peer)
                return@post
            }
            if (action == "middle_click" || action == "home") {
                val ok = performGlobalAction(GLOBAL_ACTION_HOME)
                _diagnostics.update { it.copy(lastGestureResult = if (ok) "home_ok" else "home_failed") }
                emitAck(force = true, targetPeer = peer)
                return@post
            }
            if (action == "recents") {
                val ok = performGlobalAction(GLOBAL_ACTION_RECENTS)
                _diagnostics.update { it.copy(lastGestureResult = if (ok) "recents_ok" else "recents_failed") }
                emitAck(force = true, targetPeer = peer)
                return@post
            }
            if (action == "notifications") {
                val ok = performGlobalAction(GLOBAL_ACTION_NOTIFICATIONS)
                _diagnostics.update { it.copy(lastGestureResult = if (ok) "notifications_ok" else "notifications_failed") }
                emitAck(force = true, targetPeer = peer)
                return@post
            }

            if (gestureInFlight) {
                if (action == "scroll") {
                    pendingScrollDx = (pendingScrollDx + dx.toFloat()).coerceIn(-1400f, 1400f)
                    pendingScrollDy = (pendingScrollDy + dy.toFloat()).coerceIn(-1400f, 1400f)
                }
                return@post
            }

            val loc = IntArray(2)
            v.getLocationOnScreen(loc)
            val (fx, fy) = v.currentTargetFraction()
            val sx = loc[0] + fx * (w - 1)
            val sy = loc[1] + fy * (h - 1)

            // Bottom gesture pill tap -> Home, double-tap -> Recents
            if (mirrorId == null && (action == "click" || action == "double_click") && fy >= 0.965f && fx in 0.25f..0.75f) {
                val globalAct = if (action == "double_click") GLOBAL_ACTION_RECENTS else GLOBAL_ACTION_HOME
                val ok = performGlobalAction(globalAct)
                _diagnostics.update { it.copy(lastGestureResult = if (ok) "pill_${action}_ok" else "pill_${action}_failed") }
                emitAck(force = true, targetPeer = peer)
                return@post
            }

            val gesture = when (action) {
                "click" -> {
                    val path = Path().apply { moveTo(sx, sy) }
                    GestureDescription.Builder()
                        .addStroke(GestureDescription.StrokeDescription(path, 0, 45))
                        .build()
                }
                "double_click" -> {
                    val p1 = Path().apply { moveTo(sx, sy) }
                    val p2 = Path().apply { moveTo(sx, sy) }
                    GestureDescription.Builder()
                        .addStroke(GestureDescription.StrokeDescription(p1, 0, 40))
                        .addStroke(GestureDescription.StrokeDescription(p2, 100, 40))
                        .build()
                }
                "long_press" -> {
                    val path = Path().apply { moveTo(sx, sy) }
                    GestureDescription.Builder()
                        .addStroke(GestureDescription.StrokeDescription(path, 0, 550))
                        .build()
                }
                "scroll" -> {
                    val isHorizontal = kotlin.math.abs(dx) > kotlin.math.abs(dy)
                    val path = if (isHorizontal) {
                        val targetX = (sx + dx.toFloat()).coerceIn(loc[0].toFloat(), (loc[0] + w - 1).toFloat())
                        Path().apply { moveTo(sx, sy); lineTo(targetX, sy) }
                    } else {
                        val targetY = (sy + dy.toFloat()).coerceIn(loc[1].toFloat(), (loc[1] + h - 1).toFloat())
                        Path().apply { moveTo(sx, sy); lineTo(sx, targetY) }
                    }
                    GestureDescription.Builder()
                        .addStroke(GestureDescription.StrokeDescription(path, 0, 90))
                        .build()
                }
                "drag" -> {
                    val startX = (sx - dx.toFloat()).coerceIn(loc[0].toFloat(), (loc[0] + w - 1).toFloat())
                    val startY = (sy - dy.toFloat()).coerceIn(loc[1].toFloat(), (loc[1] + h - 1).toFloat())
                    // Emulate Android gesture navigation pill (bottom bar) & notification shade pull
                    if (mirrorId == null && startY >= loc[1] + h * 0.88f && dy < -35.0) {
                        val globalAct = if (dy < -180.0) GLOBAL_ACTION_HOME else GLOBAL_ACTION_RECENTS
                        val label = if (dy < -180.0) "home_gesture" else "recents_gesture"
                        val ok = performGlobalAction(globalAct)
                        _diagnostics.update { it.copy(lastGestureResult = if (ok) "${label}_ok" else "${label}_failed") }
                        emitAck(force = true, targetPeer = peer)
                        return@post
                    }
                    if (mirrorId == null && startY <= loc[1] + h * 0.08f && dy > 45.0) {
                        val ok = performGlobalAction(GLOBAL_ACTION_NOTIFICATIONS)
                        _diagnostics.update { it.copy(lastGestureResult = if (ok) "notifications_gesture_ok" else "notifications_gesture_failed") }
                        emitAck(force = true, targetPeer = peer)
                        return@post
                    }
                    val path = Path().apply {
                        moveTo(startX, startY)
                        lineTo(sx, sy)
                    }
                    GestureDescription.Builder()
                        .addStroke(GestureDescription.StrokeDescription(path, 0, 240))
                        .build()
                }
                else -> null
            } ?: return@post

            gestureInFlight = true
            if (!dispatchGesture(
                    gesture,
                    object : GestureResultCallback() {
                        override fun onCompleted(gestureDescription: GestureDescription?) {
                            if (!gate.isTicketCurrent(ticket)) return
                            gestureInFlight = false
                            _diagnostics.update { it.copy(lastGestureResult = "${action}_completed") }
                            emitAck(force = true, targetPeer = peer)
                            val qx = pendingScrollDx
                            val qy = pendingScrollDy
                            if (kotlin.math.abs(qx) > 1f || kotlin.math.abs(qy) > 1f) {
                                pendingScrollDx = 0f
                                pendingScrollDy = 0f
                                dispatchQueuedScroll(peer, qx, qy)
                            }
                        }

                        override fun onCancelled(gestureDescription: GestureDescription?) {
                            if (!gate.isTicketCurrent(ticket)) return
                            gestureInFlight = false
                            _diagnostics.update { it.copy(lastGestureResult = "${action}_cancelled") }
                            emitAck(force = true, targetPeer = peer)
                        }
                    },
                    gestureCallbacks
                )
            ) {
                gestureInFlight = false
                _diagnostics.update { it.copy(lastGestureResult = "${action}_dispatch_failed") }
                emitAck(force = true, targetPeer = peer)
            }
        }
    }

    private fun dispatchQueuedScroll(peer: CrossControlPeer, dx: Float, dy: Float) {
        if (!isArmedFor(peer) || mirrorId?.let { !ScreenMirrorController.canControl(it, peer) } == true) return
        val v = cursor ?: return
        val w = v.width
        val h = v.height
        if (w <= 1 || h <= 1 || gestureInFlight) return
        val loc = IntArray(2)
        v.getLocationOnScreen(loc)
        val (fx, fy) = v.currentTargetFraction()
        val sx = loc[0] + fx * (w - 1)
        val sy = loc[1] + fy * (h - 1)
        val isHorizontal = kotlin.math.abs(dx) > kotlin.math.abs(dy)
        val path = if (isHorizontal) {
            val targetX = (sx + dx).coerceIn(loc[0].toFloat(), (loc[0] + w - 1).toFloat())
            Path().apply { moveTo(sx, sy); lineTo(targetX, sy) }
        } else {
            val targetY = (sy + dy).coerceIn(loc[1].toFloat(), (loc[1] + h - 1).toFloat())
            Path().apply { moveTo(sx, sy); lineTo(sx, targetY) }
        }
        val gesture = GestureDescription.Builder()
            .addStroke(GestureDescription.StrokeDescription(path, 0, 90))
            .build()
        gestureInFlight = true
        if (!dispatchGesture(
                gesture,
                object : GestureResultCallback() {
                    override fun onCompleted(gestureDescription: GestureDescription?) { gestureInFlight = false }
                    override fun onCancelled(gestureDescription: GestureDescription?) { gestureInFlight = false }
                },
                gestureCallbacks
            )
        ) {
            gestureInFlight = false
        }
    }

    private fun handleAccessibilityKey(peer: CrossControlPeer, payload: JsonElement?) {
        if (!isArmedFor(peer)) return
        val obj = payload as? JsonObject ?: return
        val kind = (obj["kind"] as? JsonPrimitive)?.takeIf { it.isString }?.content ?: return
        val ctrl = (obj["ctrl"] as? JsonPrimitive)?.booleanOrNull == true
        val key = (obj["key"] as? JsonPrimitive)?.takeIf { it.isString }?.content
        val textArg = (obj["text"] as? JsonPrimitive)?.takeIf { it.isString }?.content

        if (kind == "key" && key == "escape") {
            performGlobalAction(GLOBAL_ACTION_BACK)
            return
        }

        val focused = findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return
        try {
            if (!focused.isEditable || (mirrorId != null && focused.isPassword)) return
            val current = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && focused.isShowingHintText) {
                ""
            } else {
                focused.text?.toString() ?: ""
            }

            if (kind == "key") {
                when (key) {
                    "enter" -> {
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                            focused.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.id)
                        }
                        return
                    }
                    "c" -> if (ctrl) { focused.performAction(AccessibilityNodeInfo.ACTION_COPY); return }
                    "v" -> if (ctrl) { focused.performAction(AccessibilityNodeInfo.ACTION_PASTE); return }
                    "x" -> if (ctrl) { focused.performAction(AccessibilityNodeInfo.ACTION_CUT); return }
                    "a" -> if (ctrl) {
                        val args = Bundle().apply {
                            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, 0)
                            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, current.length)
                        }
                        focused.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, args)
                        return
                    }
                }
            }

            val selStart = focused.textSelectionStart.takeIf { it in 0..current.length } ?: current.length
            val selEnd = focused.textSelectionEnd.takeIf { it in selStart..current.length } ?: selStart

            val updated: String? = when (kind) {
                "text" -> {
                    val t = textArg ?: return
                    if (t.isEmpty() || t.length > 64) return
                    current.substring(0, selStart) + t + current.substring(selEnd)
                }
                "key" -> when (key) {
                    "space" -> current.substring(0, selStart) + " " + current.substring(selEnd)
                    "backspace" -> {
                        if (selStart < selEnd) {
                            current.substring(0, selStart) + current.substring(selEnd)
                        } else if (selStart > 0) {
                            current.substring(0, selStart - 1) + current.substring(selStart)
                        } else current
                    }
                    "delete" -> {
                        if (selStart < selEnd) {
                            current.substring(0, selStart) + current.substring(selEnd)
                        } else if (selStart < current.length) {
                            current.substring(0, selStart) + current.substring(selStart + 1)
                        } else current
                    }
                    else -> null
                }
                else -> null
            }

            if (updated != null) {
                val args = Bundle().apply {
                    putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, updated)
                }
                focused.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
            }
        } finally {
            @Suppress("DEPRECATION")
            focused.recycle()
        }
    }

    private fun emitAck(force: Boolean, targetPeer: CrossControlPeer? = armedPeer ?: currentPeer()) {
        val peer = targetPeer ?: return
        val now = SystemClock.elapsedRealtime()
        if (!force && now - lastAckMs < 2000) return
        lastAckMs = now
        val snap = _diagnostics.value
        val payload = buildJsonObject {
            put("armed", snap.armed)
            put("serviceAvailable", snap.serviceAvailable)
            put("authorized", isPeerAuthorized(peer.id))
            put("receivedCount", snap.receivedCount)
            put("acceptedCount", snap.acceptedCount)
            put("rejectedCount", snap.rejectedCount)
            put("lastRejection", snap.lastRejectionReason)
            put("cursorOverlay", snap.cursorOverlayActive)
            put("lastGestureResult", snap.lastGestureResult)
        }
        containerOrNull()?.sendCrossControlMessage(peer, CrossControlProtocol.ACK, payload)
    }

    /**
     * Sleek dark pointer with crisp white outline & subtle shadow (Smart Connect / macOS style),
     * driven by Choreographer VSync for silky 60-120 Hz rendering.
     */
    private class CursorView(context: Context) : View(context), Choreographer.FrameCallback {
        private val targetLock = Any()
        private var targetXFrac = 0.5f
        private var targetYFrac = 0.5f
        private var renderXFrac = 0.5f
        private var renderYFrac = 0.5f
        private var running = false

        private val shadowPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.FILL
            color = Color.argb(95, 0, 0, 0)
        }
        private val fillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.FILL
            color = Color.rgb(16, 18, 20)
        }
        private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.STROKE
            color = Color.WHITE
            strokeJoin = Paint.Join.ROUND
            strokeCap = Paint.Cap.ROUND
            strokeWidth = 1.65f * resources.displayMetrics.density
        }
        private val pointerPath = Path()
        private val shadowPath = Path()

        fun setInitialFraction(xFrac: Float, yFrac: Float) {
            synchronized(targetLock) {
                targetXFrac = xFrac.coerceIn(0f, 1f)
                targetYFrac = yFrac.coerceIn(0f, 1f)
                renderXFrac = targetXFrac
                renderYFrac = targetYFrac
            }
        }

        fun currentTargetFraction(): Pair<Float, Float> = synchronized(targetLock) {
            targetXFrac to targetYFrac
        }

        fun applyRelativeMove(dx: Float, dy: Float, minX: Float = 0f, maxXInset: Float = 0f): Triple<Float, Float, Int>? {
            val w = width
            val h = height
            if (w <= 1 || h <= 1) return null
            val maxX = (w - 1 - maxXInset).coerceAtLeast(minX + 1f)
            synchronized(targetLock) {
                val nextX = (targetXFrac * (w - 1) + dx).coerceIn(minX, maxX)
                val nextY = (targetYFrac * (h - 1) + dy).coerceIn(0f, (h - 1).toFloat())
                targetXFrac = nextX / (w - 1)
                targetYFrac = nextY / (h - 1)
                return Triple(nextX, targetYFrac, w)
            }
        }

        fun startLoop() {
            if (running) return
            running = true
            Choreographer.getInstance().postFrameCallback(this)
        }

        fun stopLoop() {
            running = false
            Choreographer.getInstance().removeFrameCallback(this)
        }

        override fun doFrame(frameTimeNanos: Long) {
            if (!running) return
            val w = width
            val h = height
            var changed = false
            if (w > 1 && h > 1) {
                synchronized(targetLock) {
                    val dxPx = (targetXFrac - renderXFrac) * (w - 1)
                    val dyPx = (targetYFrac - renderYFrac) * (h - 1)
                    if (kotlin.math.abs(dxPx) > 0.25f || kotlin.math.abs(dyPx) > 0.25f) {
                        if (kotlin.math.abs(dxPx) < 0.75f && kotlin.math.abs(dyPx) < 0.75f) {
                            renderXFrac = targetXFrac
                            renderYFrac = targetYFrac
                        } else {
                            renderXFrac += (targetXFrac - renderXFrac) * 0.65f
                            renderYFrac += (targetYFrac - renderYFrac) * 0.65f
                        }
                        changed = true
                    }
                }
            }
            if (changed) invalidate()
            Choreographer.getInstance().postFrameCallback(this)
        }

        override fun onDraw(canvas: Canvas) {
            val w = width
            val h = height
            if (w <= 1 || h <= 1) return
            val x: Float
            val y: Float
            synchronized(targetLock) {
                x = renderXFrac * (w - 1)
                y = renderYFrac * (h - 1)
            }
            val d = resources.displayMetrics.density
            // Compact sleek dark pointer matching the requested silhouette
            pointerPath.reset()
            pointerPath.moveTo(x, y)
            pointerPath.lineTo(x + 1.5f * d, y + 17.5f * d)
            pointerPath.lineTo(x + 6.8f * d, y + 13.0f * d)
            pointerPath.lineTo(x + 14.5f * d, y + 12.2f * d)
            pointerPath.close()

            shadowPath.set(pointerPath)
            shadowPath.offset(0.6f * d, 1.4f * d)
            canvas.drawPath(shadowPath, shadowPaint)
            canvas.drawPath(pointerPath, fillPaint)
            canvas.drawPath(pointerPath, strokePaint)
        }
    }
}
