package com.nexus.android

import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.security.Transcripts
import kotlinx.serialization.Serializable
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64

class CryptoInteropTests {
    @Serializable
    private data class CryptoInteropVector(
        val deviceId: String,
        val publicKeySpkiBase64: String,
        val pairingSecretBase64: String,
        val pairingId: String,
        val hostDeviceId: String,
        val expectedHmacBase64: String,
        val sessionId: String,
        val nonceBase64: String,
        val tlsCertSha256: String,
        val expiresAtUtc: String,
        val timestampUtc: String,
        val authSignatureDerBase64: String
    )

    private fun fixturesDir(): File {
        val candidates = listOf(
            File("../protocol/fixtures"),
            File("../../protocol/fixtures"),
            File("protocol/fixtures")
        )
        return candidates.firstOrNull { it.exists() && it.isDirectory }
            ?: error("Could not locate protocol/fixtures")
    }

    @Test
    fun verifiesSharedCSharpGeneratedEcdsaDerAndHmacVector() {
        val raw = File(fixturesDir(), "crypto-interop-v1.json").readText()
        val v = ProtocolJson.json.decodeFromString<CryptoInteropVector>(raw)

        val spkiBytes = Base64.getDecoder().decode(v.publicKeySpkiBase64)
        assertEquals(v.deviceId, Transcripts.deriveDeviceId(spkiBytes))

        val secretBytes = Base64.getDecoder().decode(v.pairingSecretBase64)
        val hmac = Transcripts.computePairingProofHmac(
            secretBytes = secretBytes,
            pairingId = v.pairingId,
            joinerDeviceId = v.deviceId,
            hostDeviceId = v.hostDeviceId,
            joinerPublicKeySpkiBase64 = v.publicKeySpkiBase64
        )
        assertEquals(v.expectedHmacBase64, Base64.getEncoder().encodeToString(hmac))

        val transcript = Transcripts.buildAuthResponseTranscript(
            sessionId = v.sessionId,
            nonceBase64 = v.nonceBase64,
            serverDeviceId = v.hostDeviceId,
            clientDeviceId = v.deviceId,
            tlsCertSha256 = v.tlsCertSha256,
            expiresAtUtc = v.expiresAtUtc,
            timestampUtc = v.timestampUtc
        )
        assertTrue(Transcripts.verifyDerSignature(v.publicKeySpkiBase64, transcript, v.authSignatureDerBase64))

        val tampered = Transcripts.buildAuthResponseTranscript(
            sessionId = "different-session",
            nonceBase64 = v.nonceBase64,
            serverDeviceId = v.hostDeviceId,
            clientDeviceId = v.deviceId,
            tlsCertSha256 = v.tlsCertSha256,
            expiresAtUtc = v.expiresAtUtc,
            timestampUtc = v.timestampUtc
        )
        assertFalse(Transcripts.verifyDerSignature(v.publicKeySpkiBase64, tampered, v.authSignatureDerBase64))
    }

    @Test
    fun jvmGeneratedEcdsaP256SignAndVerifyRoundTrip() {
        val kpg = KeyPairGenerator.getInstance("EC")
        kpg.initialize(ECGenParameterSpec("secp256r1"))
        val kp = kpg.generateKeyPair()
        val spkiB64 = Base64.getEncoder().encodeToString(kp.public.encoded)
        val devId = Transcripts.deriveDeviceId(kp.public.encoded)

        val transcript = Transcripts.buildPairingCommitTranscript(
            pairingId = "pair-1",
            nonceBase64 = "AQIDBA==",
            hostDeviceId = "nexus-host",
            joinerDeviceId = devId,
            tlsCertSha256 = "B".repeat(64)
        )
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(kp.private)
        sig.update(transcript)
        val sigB64 = Base64.getEncoder().encodeToString(sig.sign())

        assertTrue(Transcripts.verifyDerSignature(spkiB64, transcript, sigB64))
    }

    @Test
    fun authTranscriptNormalizesAndroidAndDotNetTimestampsIdentically() {
        val fromDotNet = Transcripts.buildAuthResponseTranscript(
            sessionId = "sess-ts",
            nonceBase64 = "AAECAwQ=",
            serverDeviceId = "nexus-host",
            clientDeviceId = "nexus-client",
            tlsCertSha256 = "a".repeat(64),
            expiresAtUtc = "2026-11-27T15:00:30.4567890+00:00",
            timestampUtc = "2026-11-27T15:00:00.1230000+00:00"
        )
        val fromAndroid = Transcripts.buildAuthResponseTranscript(
            sessionId = "sess-ts",
            nonceBase64 = "AAECAwQ=",
            serverDeviceId = "nexus-host",
            clientDeviceId = "nexus-client",
            tlsCertSha256 = "A".repeat(64),
            expiresAtUtc = "2026-11-27T15:00:30.456Z",
            timestampUtc = "2026-11-27T15:00:00.123Z"
        )
        assertTrue(fromDotNet.contentEquals(fromAndroid))
    }
}
