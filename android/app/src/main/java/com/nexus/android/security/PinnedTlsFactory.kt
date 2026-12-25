package com.nexus.android.security

import okhttp3.OkHttpClient
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.security.interfaces.ECPublicKey
import java.util.Date
import java.util.concurrent.TimeUnit
import javax.net.ssl.HostnameVerifier
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSession
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

class PinnedCertificateMismatchException(
    message: String,
    cause: Throwable? = null
) : CertificateException(message, cause)

/**
 * Enforces exact SHA-256 leaf certificate pinning and strict ECDSA P-256 server profile checks,
 * matching Nexus.Core.Security.PinnedCertificateValidator.
 * Never allows missing pins, expired certificates, or unconditional validation bypasses.
 */
object PinnedTlsFactory {
    const val SERVER_AUTH_EKU_OID = "1.3.6.1.5.5.7.3.1"

    fun parseSha256Hex(hex: String?): ByteArray? {
        if (hex.isNullOrBlank()) return null
        val clean = hex.trim()
        if (clean.length != 64) return null
        return try {
            ByteArray(32) { i ->
                clean.substring(i * 2, i * 2 + 2).toInt(16).toByte()
            }
        } catch (_: NumberFormatException) {
            null
        }
    }

    fun computeSha256Hex(cert: X509Certificate): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(cert.encoded)
        return digest.joinToString("") { "%02X".format(it) }
    }

    fun verifyLeafCertificate(
        cert: X509Certificate?,
        expectedSha256Hex: String?,
        now: Date = Date()
    ) {
        val expectedHash = parseSha256Hex(expectedSha256Hex)
            ?: throw PinnedCertificateMismatchException("Invalid or missing expected SHA-256 certificate pin.")

        if (cert == null) {
            throw PinnedCertificateMismatchException("Server did not present an X.509 certificate.")
        }

        try {
            cert.checkValidity(now)
        } catch (e: Exception) {
            throw PinnedCertificateMismatchException("Server certificate is expired or not yet valid.", e)
        }

        val ecPub = cert.publicKey as? ECPublicKey
            ?: throw PinnedCertificateMismatchException("Server certificate must use an ECDSA public key.")

        if (ecPub.params.order.bitLength() != 256) {
            throw PinnedCertificateMismatchException("Server certificate must use a 256-bit ECDSA (P-256) key.")
        }

        if (cert.basicConstraints != -1) {
            throw PinnedCertificateMismatchException("Server certificate must include non-CA BasicConstraints.")
        }

        val keyUsage = cert.keyUsage
        if (keyUsage == null || keyUsage.isEmpty() || !keyUsage[0]) {
            throw PinnedCertificateMismatchException("Server certificate must include DigitalSignature KeyUsage.")
        }

        val eku = cert.extendedKeyUsage
        if (eku == null || !eku.contains(SERVER_AUTH_EKU_OID)) {
            throw PinnedCertificateMismatchException("Server certificate must include Server Authentication EKU ($SERVER_AUTH_EKU_OID).")
        }

        val actualHash = MessageDigest.getInstance("SHA-256").digest(cert.encoded)
        if (!MessageDigest.isEqual(actualHash, expectedHash)) {
            throw PinnedCertificateMismatchException("Server certificate SHA-256 fingerprint does not match pinned value.")
        }
    }

    fun createPinnedOkHttpClient(expectedSha256Hex: String): OkHttpClient {
        val expectedHash = parseSha256Hex(expectedSha256Hex)
            ?: throw IllegalArgumentException("Invalid SHA-256 certificate fingerprint.")

        val trustManager = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                throw CertificateException("Client certificates are not validated by this TrustManager.")
            }

            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                if (chain.isNullOrEmpty()) {
                    throw PinnedCertificateMismatchException("Empty server certificate chain.")
                }
                verifyLeafCertificate(chain[0], expectedSha256Hex)
            }

            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        }

        val sslContext = SSLContext.getInstance("TLS")
        sslContext.init(null, arrayOf<TrustManager>(trustManager), SecureRandom())

        // Hostname verification under exact-pin trust still re-verifies the peer leaf pin on the session.
        val pinnedHostnameVerifier = HostnameVerifier { _, session: SSLSession ->
            val certs = runCatching { session.peerCertificates }.getOrNull() ?: return@HostnameVerifier false
            val leaf = certs.firstOrNull() as? X509Certificate ?: return@HostnameVerifier false
            val actualHash = MessageDigest.getInstance("SHA-256").digest(leaf.encoded)
            MessageDigest.isEqual(actualHash, expectedHash)
        }

        return OkHttpClient.Builder()
            .sslSocketFactory(sslContext.socketFactory, trustManager)
            .hostnameVerifier(pinnedHostnameVerifier)
            .connectTimeout(3, TimeUnit.SECONDS)
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .writeTimeout(10, TimeUnit.SECONDS)
            .pingInterval(45, TimeUnit.SECONDS)
            .build()
    }
}
