package com.nexus.android

import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.ProtocolErrorCodes
import com.nexus.android.security.DeviceIdentityProvider
import com.nexus.android.security.PinnedCertificateMismatchException
import com.nexus.android.storage.HostTrustStore
import com.nexus.android.storage.PairedHostRecord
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

    private class FakeIdentity : DeviceIdentityProvider {
        override val publicKeySpkiBase64: String = "fake-spki"
        override val deviceId: String = "android-test-1"
        override fun signDerBase64(transcript: ByteArray): String = "fake-sig"
    }

    private class FakeHostStore : HostTrustStore {
        val revoked = mutableListOf<String>()
        override fun upsertHost(record: PairedHostRecord) {}
        override fun markHostRevoked(hostDeviceId: String, revokedAtUtc: String) {
            revoked.add(hostDeviceId)
        }
    }

    private fun testHost(endpoints: List<String> = listOf("wss://192.168.1.50:5443/ws")) = PairedHostRecord(
        hostDeviceId = "host-1",
        hostName = "ASPIRE7",
        hostPublicKeySpkiBase64 = "host-spki",
        tlsCertSha256 = "00".repeat(32),
        endpoints = endpoints,
        pairedAtUtc = "2026-11-29T00:00:00Z"
    )

    @Test
    fun transportDropStoredPinMismatchNeverBecomesTerminalAndRequestsDiscoveryRefresh() {
        var discoveryRefreshCalls = 0
        val client = NexusWebSocketClient(
            identity = FakeIdentity(),
            hostStore = FakeHostStore(),
            reconnectPolicy = ReconnectPolicy(baseDelayMs = 60_000L, maxDelayMs = 60_000L, maxAttempts = 5) { 0.5 },
            onDiscoveryRefreshRequested = { discoveryRefreshCalls++ }
        )
        client.setForeground(true)
        client.connectToPairedHost(testHost(), discoveredEndpoints = emptyList(), enableAutoReconnect = true)

        // Repeat 4 stored-endpoint pin mismatches (> previous cap of 3) -> MUST NEVER become terminal!
        repeat(4) {
            client.handleTransportDrop(
                gen = client.currentGenerationForTest(),
                originatingSocket = null,
                isLocalIntentional = false,
                failureKind = FailureKind.TlsPinOrCertMismatch,
                message = "Different device at stale stored IP"
            )
            assertFalse("Stored pin mismatch must never be terminal", client.isTerminalSecurityFailure)
            assertEquals(ConnectionState.Reconnecting, client.sessionSnapshot.value.state)
        }
        assertEquals(4, discoveryRefreshCalls)
        assertEquals(4, client.consecutiveStoredPinMismatchesForTest())

        // Calling connectToPairedHost resets consecutiveStoredPinMismatches
        client.connectToPairedHost(testHost(), discoveredEndpoints = emptyList(), enableAutoReconnect = true)
        assertEquals(0, client.consecutiveStoredPinMismatchesForTest())
        client.disconnect(userInitiated = true)
    }

    @Test
    fun transportDropHandlesSpoofedDiscoveryAlternateEndpointGenericTlsAndTerminalAuthRevoked() {
        var discoveryRefreshCalls = 0
        val client = NexusWebSocketClient(
            identity = FakeIdentity(),
            hostStore = FakeHostStore(),
            reconnectPolicy = ReconnectPolicy(baseDelayMs = 1_000L, maxDelayMs = 30_000L, maxAttempts = 4) { 0.5 },
            onDiscoveryRefreshRequested = { discoveryRefreshCalls++ }
        )
        client.setForeground(true)

        // 1) Spoofed discovery endpoint + alternate valid stored endpoint -> tries alternate without poisoning trust
        client.connectToPairedHost(
            testHost(endpoints = listOf("wss://192.168.1.99:5443/ws")),
            discoveredEndpoints = listOf("wss://192.168.1.200:5443/ws"),
            enableAutoReconnect = true
        )
        client.handleTransportDrop(
            gen = client.currentGenerationForTest(),
            originatingSocket = null,
            isLocalIntentional = false,
            failureKind = FailureKind.TlsPinOrCertMismatch,
            message = "Spoofed discovery pin mismatch"
        )
        assertFalse(client.isTerminalSecurityFailure)

        // 2) Generic TLS handshake reset -> TransientNetwork -> Reconnecting
        client.handleTransportDrop(
            gen = client.currentGenerationForTest(),
            originatingSocket = null,
            isLocalIntentional = false,
            failureKind = FailureKind.TransientNetwork,
            message = "SSLHandshakeException reset"
        )
        assertFalse(client.isTerminalSecurityFailure)
        assertEquals(ConnectionState.Reconnecting, client.sessionSnapshot.value.state)

        // 3) DeviceRevoked -> terminal Revoked
        client.handleTransportDrop(
            gen = client.currentGenerationForTest(),
            originatingSocket = null,
            isLocalIntentional = false,
            failureKind = FailureKind.DeviceRevoked,
            message = "Revoked"
        )
        assertTrue(client.isTerminalSecurityFailure)
        assertEquals(ConnectionState.Revoked, client.sessionSnapshot.value.state)

        // 4) PermanentAuthOrProtocol -> terminal Failed
        client.connectToPairedHost(testHost(), enableAutoReconnect = true)
        client.handleTransportDrop(
            gen = client.currentGenerationForTest(),
            originatingSocket = null,
            isLocalIntentional = false,
            failureKind = FailureKind.PermanentAuthOrProtocol,
            message = "Invalid ECDSA signature"
        )
        assertTrue(client.isTerminalSecurityFailure)
        assertEquals(ConnectionState.Failed, client.sessionSnapshot.value.state)
        client.disconnect(userInitiated = true)
    }
}
