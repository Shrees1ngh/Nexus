package com.nexus.android.crosscontrol

import java.time.Instant
import java.time.OffsetDateTime

object CrossControlProtocol {
    const val CAPABILITY = "cross.control.v1"
    const val SESSION_REQUEST = "cross.control.session.request"
    const val SESSION_ACK = "cross.control.session.ack"
    const val SESSION_STOP = "cross.control.session.stop"
    const val INPUT = "cross.control.input"
    const val KEY = "cross.control.key"
    const val EDGE_RETURN = "cross.control.edge.return"
    const val STATUS = "cross.control.status"
    const val ACK = "cross.control.ack"
    const val MAX_ENVELOPE_BYTES = 2048
    const val MAX_TIMESTAMP_SKEW_MS = 60_000L

    private val VALID_ACTIONS = setOf(
        "move", "click", "double_click", "long_press",
        "right_click", "middle_click", "scroll", "drag",
        "home", "recents", "notifications", "stop"
    )

    fun isValidAction(action: String): Boolean = action in VALID_ACTIONS
    fun isValidEdge(edge: String): Boolean = edge == "left" || edge == "right"

    fun isValidDelta(dx: Double, dy: Double): Boolean =
        dx.isFinite() && dy.isFinite() && dx in -4096.0..4096.0 && dy in -4096.0..4096.0

    fun isValidNormalized(x: Double, y: Double): Boolean =
        x.isFinite() && y.isFinite() && x in 0.0..1.0 && y in 0.0..1.0

    fun valid(action: String, x: Double, y: Double): Boolean =
        isValidAction(action) && isValidNormalized(x, y)

    // MediaProjection fits a rotated display inside the encoder surface.
    // Ignore touches on the padding instead of clamping them to an edge.
    fun displayPoint(x: Double, y: Double, frameW: Int, frameH: Int, screenW: Int, screenH: Int): Pair<Float, Float>? {
        if (!isValidNormalized(x, y) || minOf(frameW, frameH, screenW, screenH) <= 1) return null
        val scale = minOf(frameW.toDouble() / screenW, frameH.toDouble() / screenH)
        val fx = 0.5 + (x - 0.5) * frameW / (screenW * scale)
        val fy = 0.5 + (y - 0.5) * frameH / (screenH * scale)
        return if (isValidNormalized(fx, fy)) fx.toFloat() to fy.toFloat() else null
    }

    fun parseTimestampMillis(timestampUtc: String): Long? = runCatching {
        OffsetDateTime.parse(timestampUtc).toInstant().toEpochMilli()
    }.getOrElse {
        runCatching { Instant.parse(timestampUtc).toEpochMilli() }.getOrNull()
    }

    fun isFreshTimestamp(
        timestampUtc: String,
        nowMillis: Long = System.currentTimeMillis(),
        maxSkewMillis: Long = MAX_TIMESTAMP_SKEW_MS
    ): Boolean {
        val ts = parseTimestampMillis(timestampUtc) ?: return false
        return kotlin.math.abs(nowMillis - ts) <= maxSkewMillis
    }
}

data class CrossControlPeer(val id: String, val generation: Long)

data class CrossControlDiagnosticsSnapshot(
    val serviceAvailable: Boolean = false,
    val authorized: Boolean = false,
    val armed: Boolean = false,
    val cursorOverlayActive: Boolean = false,
    val receivedCount: Long = 0,
    val acceptedCount: Long = 0,
    val rejectedCount: Long = 0,
    val lastRejectionReason: String = "none",
    val lastGestureResult: String = "none"
)
