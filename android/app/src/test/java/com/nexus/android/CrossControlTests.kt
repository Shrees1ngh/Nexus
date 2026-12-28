package com.nexus.android

import com.nexus.android.crosscontrol.CrossControlGate
import com.nexus.android.crosscontrol.CrossControlPeer
import com.nexus.android.crosscontrol.CrossControlProtocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class CrossControlTests {
    private val peer = CrossControlPeer("host", 1)
    private val nonce = "nonce-1"

    @Test
    fun mapsMirroredGesturesIgnoringLetterbox() {
        fun point(x: Double, y: Double) = CrossControlProtocol.displayPoint(x, y, 600, 1200, 2400, 1200)
        assertEquals(0.5f to 0.5f, point(0.5, 0.5))
        assertEquals(0.25f to 0f, point(0.25, 0.375))
        assertNull(point(0.5, 0.2))
        assertNull(point(Double.NaN, 0.5))
        assertNull(CrossControlProtocol.displayPoint(0.5, 0.2, 0, 0, 1080, 2400))
        assertEquals(0.1f to 0.7f, CrossControlProtocol.displayPoint(0.1, 0.7, 540, 1200, 1080, 2400))
    }

    @Test
    fun rejectsUnsupportedActionsAndBounds() {
        assertTrue(CrossControlProtocol.isValidAction("move"))
        assertTrue(CrossControlProtocol.isValidAction("click"))
        assertTrue(CrossControlProtocol.isValidAction("double_click"))
        assertTrue(CrossControlProtocol.isValidAction("long_press"))
        assertTrue(CrossControlProtocol.isValidAction("right_click"))
        assertTrue(CrossControlProtocol.isValidAction("middle_click"))
        assertTrue(CrossControlProtocol.isValidAction("scroll"))
        assertTrue(CrossControlProtocol.isValidAction("drag"))
        assertTrue(CrossControlProtocol.isValidAction("home"))
        assertTrue(CrossControlProtocol.isValidAction("recents"))
        assertTrue(CrossControlProtocol.isValidAction("notifications"))
        assertTrue(CrossControlProtocol.isValidAction("stop"))
        assertFalse(CrossControlProtocol.isValidAction("shell"))

        assertTrue(CrossControlProtocol.isValidEdge("left"))
        assertTrue(CrossControlProtocol.isValidEdge("right"))
        assertFalse(CrossControlProtocol.isValidEdge("top"))

        assertTrue(CrossControlProtocol.isValidDelta(-120.5, 45.0))
        assertFalse(CrossControlProtocol.isValidDelta(Double.NaN, 0.0))
        assertFalse(CrossControlProtocol.isValidDelta(5000.0, 0.0))
    }

    @Test
    fun defaultsOffAndRejectsWrongPeerAndNonce() {
        val gate = CrossControlGate()
        assertFalse(gate.isActive)
        assertNull(gate.admit(peer, "click", 0, nonce))
        gate.arm(peer, nonce, 1000)
        assertTrue(gate.isActive)
        assertNull(gate.admit(peer.copy(id = "other"), "click", 1010, nonce))
        assertNull(gate.admit(peer.copy(generation = 2), "click", 1010, nonce))
        assertEquals("nonce_mismatch", gate.admitWithReason(peer, "click", 1010, "wrong-nonce").rejectionReason)
        assertNotNull(gate.admit(peer, "click", 1010, nonce))
    }

    @Test
    fun rateLimitsAndInvalidatesQueuedInputOnStop() {
        val gate = CrossControlGate()
        gate.arm(peer, nonce, 1000)
        val ticket = gate.admit(peer, "move", 1010, nonce)!!
        assertNull(gate.admit(peer, "move", 1012, nonce))
        assertNotNull(gate.admit(peer, "move", 1020, nonce))
        assertNotNull(gate.admit(peer, "click", 1020, nonce))
        assertNull(gate.admit(peer, "click", 1030, nonce))
        assertNotNull(gate.admit(peer, "stop", 1030, nonce))
        gate.stop()
        assertFalse(gate.isActive)
        assertFalse(gate.isTicketCurrent(ticket))
        gate.arm(peer, "nonce-2", 1100)
        assertFalse(gate.isTicketCurrent(ticket))
    }

    @Test
    fun acceptsDotNetOffsetAndUtcTimestampsAndRejectsStale() {
        val nowMillis = 1_797_514_620_000L
        assertTrue(CrossControlProtocol.isFreshTimestamp("2026-12-17T13:37:00.1234567+00:00", nowMillis))
        assertTrue(CrossControlProtocol.isFreshTimestamp("2026-12-17T13:37:00Z", nowMillis))
        assertTrue(CrossControlProtocol.isFreshTimestamp("2026-12-17T13:36:30.000+00:00", nowMillis))
        assertFalse(CrossControlProtocol.isFreshTimestamp("2026-12-17T13:35:00.000+00:00", nowMillis))
        assertFalse(CrossControlProtocol.isFreshTimestamp("not-a-timestamp", nowMillis))
    }

    @Test
    fun remainsActiveDuringAuthorizedUsageWithoutArbitraryExpiry() {
        val gate = CrossControlGate()
        gate.arm(peer, nonce, 1000)
        // Still valid after 5 minutes when authorized and not stopped
        assertNotNull(gate.admit(peer, "move", 301_000L, nonce))
        assertTrue(gate.check(peer, nonce))
    }
}
