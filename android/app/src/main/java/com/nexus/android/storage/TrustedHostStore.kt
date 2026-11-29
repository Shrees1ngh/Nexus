package com.nexus.android.storage

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import java.io.File
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

@Serializable
data class PairedHostRecord(
    val hostDeviceId: String,
    val hostName: String,
    val hostPublicKeySpkiBase64: String,
    val tlsCertSha256: String,
    val endpoints: List<String>,
    val pairedAtUtc: String,
    val revokedAtUtc: String? = null
)

/**
 * Stores paired Windows host records encrypted at rest using Android Keystore AES-256-GCM
 * with unique 12-byte IVs and atomic file replacement. Fails closed on corruption or decryption
 * error without silently overwriting existing encrypted data.
 */
interface HostTrustStore {
    fun upsertHost(record: PairedHostRecord)
    fun markHostRevoked(hostDeviceId: String, revokedAtUtc: String)
}

class TrustedHostStore(
    context: Context,
    private val keyAlias: String = DEFAULT_KEY_ALIAS,
    private val fileName: String = "paired_hosts.enc"
) : HostTrustStore {
    companion object {
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        private const val DEFAULT_KEY_ALIAS = "nexus_storage_aes256_gcm"
        private const val GCM_IV_LENGTH = 12
        private const val GCM_TAG_BITS = 128
    }

    private val storeFile = File(context.filesDir, fileName)

    @Synchronized
    fun listHosts(): List<PairedHostRecord> {
        if (!storeFile.exists()) return emptyList()
        val blob = storeFile.readBytes()
        if (blob.size <= GCM_IV_LENGTH) {
            throw IllegalStateException("Encrypted trusted host store is corrupted.")
        }
        val iv = blob.copyOfRange(0, GCM_IV_LENGTH)
        val ciphertext = blob.copyOfRange(GCM_IV_LENGTH, blob.size)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, getOrCreateAesKey(), GCMParameterSpec(GCM_TAG_BITS, iv))
        val plaintext = cipher.doFinal(ciphertext)
        return ProtocolJson.json.decodeFromString(plaintext.toString(Charsets.UTF_8))
    }

    @Synchronized
    override fun upsertHost(record: PairedHostRecord) {
        val current = listHosts()
            .filterNot { it.hostDeviceId == record.hostDeviceId } + record
        writeAtomic(current)
    }

    @Synchronized
    override fun markHostRevoked(hostDeviceId: String, revokedAtUtc: String) {
        val current = listHosts()
        val existing = current.firstOrNull { it.hostDeviceId == hostDeviceId } ?: return
        val updated = current.filterNot { it.hostDeviceId == hostDeviceId } + existing.copy(revokedAtUtc = revokedAtUtc)
        writeAtomic(updated)
    }

    @Synchronized
    fun removeHost(hostDeviceId: String) {
        val current = listHosts()
            .filterNot { it.hostDeviceId == hostDeviceId }
        writeAtomic(current)
    }

    private fun writeAtomic(records: List<PairedHostRecord>) {
        val jsonBytes = ProtocolJson.json.encodeToString(records).toByteArray(Charsets.UTF_8)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, getOrCreateAesKey())
        val iv = cipher.iv
        require(iv.size == GCM_IV_LENGTH) { "Unexpected GCM IV length." }
        val ciphertext = cipher.doFinal(jsonBytes)

        val tempFile = File(storeFile.parentFile, "${storeFile.name}.${System.nanoTime()}.tmp")
        try {
            tempFile.writeBytes(iv + ciphertext)
            try {
                Files.move(
                    tempFile.toPath(),
                    storeFile.toPath(),
                    StandardCopyOption.REPLACE_EXISTING,
                    StandardCopyOption.ATOMIC_MOVE
                )
            } catch (_: Exception) {
                Files.move(
                    tempFile.toPath(),
                    storeFile.toPath(),
                    StandardCopyOption.REPLACE_EXISTING
                )
            }
        } catch (ex: Exception) {
            tempFile.delete()
            throw ex
        }
    }

    private fun getOrCreateAesKey(): SecretKey {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        val existing = keyStore.getKey(keyAlias, null) as? SecretKey
        if (existing != null) return existing

        val keyGen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        keyGen.init(
            KeyGenParameterSpec.Builder(
                keyAlias,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        return keyGen.generateKey()
    }
}
