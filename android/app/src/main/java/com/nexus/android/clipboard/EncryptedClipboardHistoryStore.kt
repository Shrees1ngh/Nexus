package com.nexus.android.clipboard

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.io.File
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

@Serializable
data class ClipboardHistoryEntry(
    val id: String,
    val text: String,
    val direction: String,
    val peerDeviceId: String,
    val createdAtMs: Long,
    val htmlText: String? = null,
    val detectedKind: String? = null,
    val detectedValue: String? = null
)

/**
 * Optional, Android Keystore AES-256-GCM encrypted local clipboard history store.
 * Disabled by default; bounded to 50 entries, 7-day retention, and 512 KiB plaintext budget.
 */
class EncryptedClipboardHistoryStore(
    context: Context,
    private val nowMs: () -> Long = { System.currentTimeMillis() }
) {
    companion object {
        const val MAX_ENTRIES = 50
        const val MAX_TOTAL_BYTES = 512 * 1024
        const val RETENTION_MS = 7L * 24L * 60L * 60L * 1000L
        private const val KEYSTORE = "AndroidKeyStore"
        private const val KEY_ALIAS = "nexus_clipboard_history_aes_key"
        private const val GCM_IV_LEN = 12
        private const val GCM_TAG_BITS = 128

        private val urlRegex = Regex("""https?://[^\s<>"]+""", RegexOption.IGNORE_CASE)
        private val emailRegex = Regex("""[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}""")
        private val phoneRegex = Regex("""(?:\+?\d[\d\s\-()]{6,18}\d)""")

        fun detectContextAction(text: String): Pair<String?, String?> {
            if (text.isBlank() || text.length > 2048) return null to null
            urlRegex.find(text)?.value?.let { candidate ->
                if (candidate.startsWith("http://", ignoreCase = true) ||
                    candidate.startsWith("https://", ignoreCase = true)
                ) {
                    return "url" to candidate
                }
            }
            emailRegex.find(text)?.value?.let { return "email" to it }
            phoneRegex.find(text)?.value?.let { candidate ->
                val digits = candidate.count { it.isDigit() }
                if (digits in 7..15) return "phone" to candidate.trim()
            }
            return null to null
        }
    }

    private val file = File(context.applicationContext.filesDir, "clipboard-history.enc")
    private val json = Json { ignoreUnknownKeys = true }
    private val lock = Any()
    private var enabled = false
    private val entries = mutableListOf<ClipboardHistoryEntry>()

    fun isEnabled(): Boolean = synchronized(lock) { enabled }

    fun setEnabled(enable: Boolean) {
        synchronized(lock) {
            enabled = enable
            if (!enable) {
                entries.clear()
                runCatching { if (file.exists()) file.delete() }
            } else {
                loadLocked()
                pruneLocked()
            }
        }
    }

    fun getEntries(): List<ClipboardHistoryEntry> = synchronized(lock) {
        if (!enabled) return emptyList()
        if (pruneLocked()) saveLocked()
        entries.toList()
    }

    fun addIfEnabled(
        text: String,
        direction: String,
        peerDeviceId: String,
        isSensitive: Boolean = false,
        htmlText: String? = null
    ) {
        if (isSensitive || text.isEmpty()) return
        synchronized(lock) {
            if (!enabled) return
            entries.removeAll { it.text == text }
            val (kind, value) = detectContextAction(text)
            entries.add(
                0,
                ClipboardHistoryEntry(
                    id = UUID.randomUUID().toString().replace("-", ""),
                    text = text,
                    direction = direction,
                    peerDeviceId = peerDeviceId,
                    createdAtMs = nowMs(),
                    htmlText = htmlText,
                    detectedKind = kind,
                    detectedValue = value
                )
            )
            pruneLocked()
            saveLocked()
        }
    }

    fun delete(id: String): Boolean = synchronized(lock) {
        if (!enabled) return false
        val removed = entries.removeAll { it.id == id }
        if (removed) saveLocked()
        removed
    }

    fun clear() = synchronized(lock) {
        entries.clear()
        runCatching { if (file.exists()) file.delete() }
    }

    private fun pruneLocked(): Boolean {
        val cutoff = nowMs() - RETENTION_MS
        val before = entries.size
        entries.removeAll { it.createdAtMs < cutoff }
        while (entries.size > MAX_ENTRIES) entries.removeAt(entries.lastIndex)
        var total = entries.sumOf {
            it.text.toByteArray(Charsets.UTF_8).size + (it.htmlText?.toByteArray(Charsets.UTF_8)?.size ?: 0)
        }
        while (total > MAX_TOTAL_BYTES && entries.isNotEmpty()) {
            val removed = entries.removeAt(entries.lastIndex)
            total -= removed.text.toByteArray(Charsets.UTF_8).size +
                (removed.htmlText?.toByteArray(Charsets.UTF_8)?.size ?: 0)
        }
        return entries.size != before
    }

    private fun loadLocked() {
        if (!file.exists()) {
            entries.clear()
            return
        }
        runCatching {
            val blob = file.readBytes()
            if (blob.size <= GCM_IV_LEN) return@runCatching
            val iv = blob.copyOfRange(0, GCM_IV_LEN)
            val cipherText = blob.copyOfRange(GCM_IV_LEN, blob.size)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, getOrCreateKey(), GCMParameterSpec(GCM_TAG_BITS, iv))
            val plain = cipher.doFinal(cipherText).toString(Charsets.UTF_8)
            entries.clear()
            entries.addAll(json.decodeFromString<List<ClipboardHistoryEntry>>(plain))
        }.onFailure { entries.clear() }
    }

    private fun saveLocked() {
        runCatching {
            val plain = json.encodeToString(entries).toByteArray(Charsets.UTF_8)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, getOrCreateKey())
            val encrypted = cipher.iv + cipher.doFinal(plain)
            val tmp = File(file.parentFile, "clipboard-history.${UUID.randomUUID()}.tmp")
            tmp.writeBytes(encrypted)
            tmp.renameTo(file)
        }
    }

    private fun getOrCreateKey(): SecretKey {
        val ks = KeyStore.getInstance(KEYSTORE).apply { load(null) }
        (ks.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE)
        gen.init(
            KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        return gen.generateKey()
    }
}
