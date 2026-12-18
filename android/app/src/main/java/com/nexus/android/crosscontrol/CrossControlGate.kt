package com.nexus.android.crosscontrol

/** Active Cross Control session lease bound to peer generation and session nonce. */
class CrossControlGate {
    data class AdmitResult(val ticket: Long?, val rejectionReason: String? = null)

    private var peer: CrossControlPeer? = null
    private var sessionNonce: String? = null
    private var generation = 0L
    private var lastMove = -1000L
    private var lastGesture = -1000L
    private var lastScroll = -1000L

    val isActive: Boolean @Synchronized get() = peer != null

    @Synchronized fun arm(p: CrossControlPeer, nonce: String, now: Long) {
        generation++
        peer = p
        sessionNonce = nonce
        lastMove = now - 1000
        lastGesture = now - 1000
        lastScroll = now - 1000
    }

    @Synchronized fun stop() {
        generation++
        peer = null
        sessionNonce = null
    }

    @Synchronized fun checkReason(p: CrossControlPeer?, nonce: String? = null): String? {
        if (peer == null) return "unarmed"
        if (p != peer) return "wrong_peer"
        if (nonce != null && nonce != sessionNonce) return "nonce_mismatch"
        return null
    }

    @Synchronized fun check(p: CrossControlPeer?, nonce: String? = null): Boolean =
        checkReason(p, nonce) == null

    @Synchronized fun admitWithReason(
        p: CrossControlPeer,
        action: String,
        now: Long,
        nonce: String? = null
    ): AdmitResult {
        val reason = checkReason(p, nonce)
        if (reason != null) return AdmitResult(null, reason)
        when (action) {
            "move" -> {
                if (now - lastMove < 8) return AdmitResult(null, "rate_limited_move")
                lastMove = now
            }
            "scroll" -> {
                if (now - lastScroll < 50) return AdmitResult(null, "rate_limited_scroll")
                lastScroll = now
            }
            "click", "double_click", "long_press", "right_click", "middle_click", "drag" -> {
                if (now - lastGesture < 90) return AdmitResult(null, "rate_limited_gesture")
                lastGesture = now
            }
            "stop" -> Unit
            else -> return AdmitResult(null, "unsupported_action")
        }
        return AdmitResult(generation, null)
    }

    @Synchronized fun admit(p: CrossControlPeer, action: String, now: Long, nonce: String? = null): Long? =
        admitWithReason(p, action, now, nonce).ticket

    @Synchronized fun isTicketCurrent(ticket: Long): Boolean = peer != null && generation == ticket
    @Synchronized fun currentNonce(): String? = sessionNonce
}
