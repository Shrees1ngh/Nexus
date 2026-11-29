package com.nexus.android.security

import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64

/**
 * Persistent ECDSA P-256 device identity backed by Android Keystore.
 * Attempts StrongBox hardware backing on API 28+ and falls back safely to standard Keystore.
 */
interface DeviceIdentityProvider {
    val publicKeySpkiBase64: String
    val deviceId: String
    fun signDerBase64(transcript: ByteArray): String
}

class AndroidDeviceIdentity(
    private val alias: String = DEFAULT_ALIAS
) : DeviceIdentityProvider {
    companion object {
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        const val DEFAULT_ALIAS = "nexus_device_identity_p256"
    }

    val publicKeySpkiBytes: ByteArray
    override val publicKeySpkiBase64: String
    override val deviceId: String

    init {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        if (!keyStore.containsAlias(alias)) {
            generateKeyPair(alias)
        }
        val cert = keyStore.getCertificate(alias)
            ?: error("AndroidKeyStore missing certificate for alias '$alias'.")
        publicKeySpkiBytes = cert.publicKey.encoded
        publicKeySpkiBase64 = Base64.getEncoder().encodeToString(publicKeySpkiBytes)
        deviceId = Transcripts.deriveDeviceId(publicKeySpkiBytes)
    }

    override fun signDerBase64(transcript: ByteArray): String {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        val privateKey = keyStore.getKey(alias, null) as? PrivateKey
            ?: error("AndroidKeyStore missing private key for alias '$alias'.")
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(privateKey)
        sig.update(transcript)
        return Base64.getEncoder().encodeToString(sig.sign())
    }

    private fun generateKeyPair(alias: String) {
        val kpg = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, ANDROID_KEYSTORE)
        val builder = KeyGenParameterSpec.Builder(
            alias,
            KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY
        )
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            .setDigests(KeyProperties.DIGEST_SHA256)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            try {
                builder.setIsStrongBoxBacked(true)
                kpg.initialize(builder.build())
                kpg.generateKeyPair()
                return
            } catch (_: Exception) {
                // StrongBox not available on all devices; fall back safely to TEE / Keystore.
                builder.setIsStrongBoxBacked(false)
            }
        }

        kpg.initialize(builder.build())
        kpg.generateKeyPair()
    }
}
