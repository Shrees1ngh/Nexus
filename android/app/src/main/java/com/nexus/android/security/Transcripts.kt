package com.nexus.android.security

import java.security.KeyFactory
import java.security.MessageDigest
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.X509EncodedKeySpec
import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Base64
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Canonical transcript builders, deviceId derivation, and ECDSA P-256 / HMAC-SHA256 helpers
 * matching Nexus.Core.Security.DeviceIdentity.
 */
object Transcripts {
    fun deriveDeviceId(spkiBytes: ByteArray): String {
        require(spkiBytes.isNotEmpty()) { "SPKI bytes cannot be empty." }
        val hash = MessageDigest.getInstance("SHA-256").digest(spkiBytes)
        val hexPrefix = hash.take(16).joinToString("") { "%02x".format(it) }
        return "nexus-$hexPrefix"
    }

    fun buildTranscript(vararg fields: String): ByteArray {
        for (f in fields) {
            require(f.isNotBlank() && !f.contains('\u0000')) {
                "Transcript fields must be non-empty and cannot contain null bytes."
            }
        }
        return fields.joinToString("\u0000").toByteArray(Charsets.UTF_8)
    }

    fun computePairingProofHmac(
        secretBytes: ByteArray,
        pairingId: String,
        joinerDeviceId: String,
        hostDeviceId: String,
        joinerPublicKeySpkiBase64: String
    ): ByteArray {
        val transcript = buildTranscript(
            "nexus-pair-v1",
            pairingId,
            joinerDeviceId,
            hostDeviceId,
            joinerPublicKeySpkiBase64
        )
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(secretBytes, "HmacSHA256"))
        return mac.doFinal(transcript)
    }

    fun buildPairingCommitTranscript(
        pairingId: String,
        nonceBase64: String,
        hostDeviceId: String,
        joinerDeviceId: String,
        tlsCertSha256: String
    ): ByteArray = buildTranscript(
        "nexus-pair-commit-v1",
        pairingId,
        nonceBase64,
        hostDeviceId,
        joinerDeviceId,
        tlsCertSha256.trim().uppercase()
    )

    fun buildPairingAckTranscript(
        pairingId: String,
        hostDeviceId: String,
        joinerDeviceId: String,
        tlsCertSha256: String
    ): ByteArray = buildTranscript(
        "nexus-pair-ack-v1",
        pairingId,
        hostDeviceId,
        joinerDeviceId,
        tlsCertSha256.trim().uppercase()
    )

    private val CANONICAL_UTC_FORMATTER: DateTimeFormatter =
        DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'").withZone(ZoneOffset.UTC)

    fun normalizeUtcTimestamp(timestampIso: String): String {
        val instant = Instant.parse(timestampIso.trim())
        return CANONICAL_UTC_FORMATTER.format(instant)
    }

    fun buildAuthResponseTranscript(
        sessionId: String,
        nonceBase64: String,
        serverDeviceId: String,
        clientDeviceId: String,
        tlsCertSha256: String,
        expiresAtUtc: String,
        timestampUtc: String
    ): ByteArray = buildTranscript(
        "nexus-auth-v1",
        sessionId,
        nonceBase64,
        serverDeviceId,
        clientDeviceId,
        tlsCertSha256.trim().uppercase(),
        normalizeUtcTimestamp(expiresAtUtc),
        normalizeUtcTimestamp(timestampUtc)
    )

    fun verifyDerSignature(
        spkiBase64: String,
        transcript: ByteArray,
        signatureBase64: String
    ): Boolean = runCatching {
        val spkiBytes = Base64.getDecoder().decode(spkiBase64.trim())
        val keySpec = X509EncodedKeySpec(spkiBytes)
        val pubKey = KeyFactory.getInstance("EC").generatePublic(keySpec) as? ECPublicKey ?: return false
        if (pubKey.params.order.bitLength() != 256) return false
        val sigBytes = Base64.getDecoder().decode(signatureBase64.trim())
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initVerify(pubKey)
        sig.update(transcript)
        sig.verify(sigBytes)
    }.getOrDefault(false)
}
