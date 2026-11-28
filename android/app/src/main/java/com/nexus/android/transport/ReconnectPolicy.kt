package com.nexus.android.transport

import com.nexus.android.protocol.ProtocolErrorCodes
import java.security.cert.CertificateException
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLPeerUnverifiedException
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToLong

enum class FailureKind {
    TransientNetwork,
    TlsPinOrCertMismatch,
    DeviceRevoked,
    PermanentAuthOrProtocol
}

object FailureClassifier {
    fun classifyThrowable(t: Throwable): FailureKind {
        var cur: Throwable? = t
        while (cur != null) {
            if (cur is CertificateException || cur is SSLHandshakeException || cur is SSLPeerUnverifiedException) {
                return FailureKind.TlsPinOrCertMismatch
            }
            cur = cur.cause
        }
        return FailureKind.TransientNetwork
    }

    fun classifyProtocolError(code: String, message: String): FailureKind {
        return when {
            code == ProtocolErrorCodes.DEVICE_REVOKED ||
                (code == ProtocolErrorCodes.FORBIDDEN && message.contains("revoked", ignoreCase = true)) ->
                FailureKind.DeviceRevoked
            code == ProtocolErrorCodes.UNAUTHORIZED ||
                code == ProtocolErrorCodes.FORBIDDEN ||
                code == ProtocolErrorCodes.INCOMPATIBLE_VERSION ||
                code == ProtocolErrorCodes.PAIRING_REJECTED ||
                code == ProtocolErrorCodes.PAIRING_EXPIRED ->
                FailureKind.PermanentAuthOrProtocol
            else -> FailureKind.TransientNetwork
        }
    }

    fun isTerminalSecurityFailure(kind: FailureKind): Boolean =
        kind != FailureKind.TransientNetwork
}

/**
 * Bounded exponential backoff with +/-20% deterministic-testable jitter,
 * strictly clamped to [250ms, maxDelayMs].
 */
class ReconnectPolicy(
    private val baseDelayMs: Long = 1_000L,
    private val maxDelayMs: Long = 30_000L,
    val maxAttempts: Int = 10,
    private val jitterProvider: () -> Double = { Math.random() } // returns [0.0, 1.0)
) {
    fun nextDelayMs(attemptZeroBased: Int): Long? {
        if (attemptZeroBased < 0 || attemptZeroBased >= maxAttempts) {
            return null
        }
        val exp = baseDelayMs * 2.0.pow(attemptZeroBased.coerceAtMost(10)).toLong()
        val capped = min(exp, maxDelayMs)
        val factor = 0.8 + (jitterProvider().coerceIn(0.0, 0.999999) * 0.4)
        return (capped * factor).roundToLong().coerceIn(250L, maxDelayMs)
    }
}
