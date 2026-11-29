package com.nexus.android

import com.nexus.android.protocol.ProtocolErrorCodes
import com.nexus.android.security.PinnedCertificateMismatchException
import com.nexus.android.transport.FailureClassifier
import com.nexus.android.transport.FailureKind
import com.nexus.android.transport.NexusWebSocketClient
import com.nexus.android.transport.ReconnectPolicy
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.ConnectException
import java.net.SocketTimeoutException
import java.security.cert.CertificateException
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLPeerUnverifiedException

class ReconnectPolicyTests {
    @Test
    fun exponentialBackoffRespectsCapJitterAndMaxAttempts() {
        val minJitterPolicy = ReconnectPolicy(baseDelayMs = 1_000L, maxDelayMs = 30_000L, maxAttempts = 8) { 0.0 }
        val maxJitterPolicy = ReconnectPolicy(baseDelayMs = 1_000L, maxDelayMs = 30_000L, maxAttempts = 8) { 0.999999 }

        assertEquals(800L, minJitterPolicy.nextDelayMs(0))
        assertEquals(1200L, maxJitterPolicy.nextDelayMs(0))

        // Capped at maxDelayMs (30_000L) even after jitter!
        assertEquals(24_000L, minJitterPolicy.nextDelayMs(5))
        assertEquals(30_000L, maxJitterPolicy.nextDelayMs(5))

        assertNull(minJitterPolicy.nextDelayMs(8))
        assertNull(minJitterPolicy.nextDelayMs(-1))
    }

    @Test
    fun failureClassifierStopsOnExplicitPinMismatchAndTreatsGenericHandshakeErrorsAsTransient() {
        assertEquals(
            FailureKind.TlsPinOrCertMismatch,
            FailureClassifier.classifyThrowable(PinnedCertificateMismatchException("pin mismatch"))
        )
        assertEquals(
            FailureKind.TlsPinOrCertMismatch,
            FailureClassifier.classifyThrowable(
                SSLHandshakeException("wrapper").apply {
                    initCause(PinnedCertificateMismatchException("pin mismatch"))
                }
            )
        )
        assertEquals(
            FailureKind.TlsPinOrCertMismatch,
            FailureClassifier.classifyThrowable(RuntimeException(SSLPeerUnverifiedException("bad peer")))
        )
        assertEquals(
            FailureKind.TransientNetwork,
            FailureClassifier.classifyThrowable(SSLHandshakeException("handshake reset"))
        )
        assertEquals(
            FailureKind.TransientNetwork,
            FailureClassifier.classifyThrowable(CertificateException("generic"))
        )

        assertEquals(FailureKind.TransientNetwork, FailureClassifier.classifyThrowable(ConnectException("refused")))
        assertEquals(FailureKind.TransientNetwork, FailureClassifier.classifyThrowable(SocketTimeoutException("timeout")))

        assertEquals(FailureKind.DeviceRevoked, FailureClassifier.classifyProtocolError(ProtocolErrorCodes.DEVICE_REVOKED, "Revoked"))
        assertEquals(FailureKind.DeviceRevoked, FailureClassifier.classifyProtocolError(ProtocolErrorCodes.FORBIDDEN, "Device has been revoked."))
        assertEquals(FailureKind.PermanentAuthOrProtocol, FailureClassifier.classifyProtocolError(ProtocolErrorCodes.UNAUTHORIZED, "Invalid ECDSA signature"))
        assertEquals(FailureKind.PermanentAuthOrProtocol, FailureClassifier.classifyProtocolError(ProtocolErrorCodes.INCOMPATIBLE_VERSION, "v2"))

        assertTrue(FailureClassifier.isTerminalSecurityFailure(FailureKind.TlsPinOrCertMismatch))
        assertTrue(FailureClassifier.isTerminalSecurityFailure(FailureKind.DeviceRevoked))
        assertTrue(FailureClassifier.isTerminalSecurityFailure(FailureKind.PermanentAuthOrProtocol))
        assertFalse(FailureClassifier.isTerminalSecurityFailure(FailureKind.TransientNetwork))
    }

    @Test
    fun buildBoundedCandidatesAlwaysReservesSpaceForStoredEndpoint() {
        val spoofedDiscovered = listOf(
            "wss://192.168.1.201:5443/ws",
            "wss://192.168.1.202:5443/ws",
            "wss://192.168.1.203:5443/ws",
            "wss://192.168.1.204:5443/ws",
            "wss://8.8.8.8:5443/ws",
            "ws://192.168.1.205:5443/ws"
        )
        val stored = listOf("wss://192.168.1.42:5443/ws")

        val candidates = NexusWebSocketClient.buildBoundedCandidates(spoofedDiscovered, stored)
        assertEquals(4, candidates.size)
        assertTrue(candidates.any { !it.isFromDiscovery && it.url == "wss://192.168.1.42:5443/ws" })
        assertTrue(candidates.none { it.url.contains("8.8.8.8") || it.url.startsWith("ws://") })
    }
}
