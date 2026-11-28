package com.nexus.android

import com.nexus.android.protocol.ProtocolErrorCodes
import com.nexus.android.transport.FailureClassifier
import com.nexus.android.transport.FailureKind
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

        // Attempt 0: 1000ms * [0.8, 1.2]
        assertEquals(800L, minJitterPolicy.nextDelayMs(0))
        assertEquals(1200L, maxJitterPolicy.nextDelayMs(0))

        // Attempt 5: min(32000, 30000) = 30000ms * [0.8, 1.2]
        assertEquals(24_000L, minJitterPolicy.nextDelayMs(5))
        assertEquals(36_000L, maxJitterPolicy.nextDelayMs(5))

        // Beyond maxAttempts -> null
        assertNull(minJitterPolicy.nextDelayMs(8))
        assertNull(minJitterPolicy.nextDelayMs(-1))
    }

    @Test
    fun failureClassifierStopsOnSecurityFailuresAndRetriesTransientNetworkErrors() {
        assertEquals(FailureKind.TlsPinOrCertMismatch, FailureClassifier.classifyThrowable(CertificateException("pin mismatch")))
        assertEquals(FailureKind.TlsPinOrCertMismatch, FailureClassifier.classifyThrowable(SSLHandshakeException("handshake failed")))
        assertEquals(FailureKind.TlsPinOrCertMismatch, FailureClassifier.classifyThrowable(RuntimeException(SSLPeerUnverifiedException("bad peer"))))

        assertEquals(FailureKind.TransientNetwork, FailureClassifier.classifyThrowable(ConnectException("refused")))
        assertEquals(FailureKind.TransientNetwork, FailureClassifier.classifyThrowable(SocketTimeoutException("timeout")))

        assertEquals(FailureKind.DeviceRevoked, FailureClassifier.classifyProtocolError(ProtocolErrorCodes.FORBIDDEN, "Device has been revoked."))
        assertEquals(FailureKind.PermanentAuthOrProtocol, FailureClassifier.classifyProtocolError(ProtocolErrorCodes.UNAUTHORIZED, "Invalid ECDSA signature"))
        assertEquals(FailureKind.PermanentAuthOrProtocol, FailureClassifier.classifyProtocolError(ProtocolErrorCodes.INCOMPATIBLE_VERSION, "v2"))

        assertTrue(FailureClassifier.isTerminalSecurityFailure(FailureKind.TlsPinOrCertMismatch))
        assertTrue(FailureClassifier.isTerminalSecurityFailure(FailureKind.DeviceRevoked))
        assertTrue(FailureClassifier.isTerminalSecurityFailure(FailureKind.PermanentAuthOrProtocol))
        assertFalse(FailureClassifier.isTerminalSecurityFailure(FailureKind.TransientNetwork))
    }
}
