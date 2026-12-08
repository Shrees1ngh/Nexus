package com.nexus.android.clipboard

import android.content.ContentValues
import android.content.Context
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import java.io.File

/**
 * Bounded private cache for received clipboard images (`cacheDir/nexus-clipboard`).
 * Never exposes received clipboard images to MediaStore/Gallery unless the user
 * explicitly triggers Save to Gallery.
 */
class ClipboardMediaCache(private val context: Context) {
    companion object {
        const val MAX_IMAGE_BYTES = 25L * 1024L * 1024L
        const val MAX_CACHE_BYTES = 64L * 1024L * 1024L
        const val INACTIVE_TTL_MS = 30L * 60L * 1000L
    }

    private val lock = Any()
    private val cacheDir = File(context.applicationContext.cacheDir, "nexus-clipboard")
    private val inProgressFiles = HashSet<String>()
    private var activeFileName: String? = null
    private var activeMimeType: String? = null

    fun createIncomingFile(transferId: String, fileName: String, mimeType: String?): File {
        synchronized(lock) {
            cacheDir.mkdirs()
            val ext = fileName.substringAfterLast('.', "").lowercase().takeIf {
                it in setOf("png", "jpg", "jpeg", "webp", "gif", "bmp")
            } ?: when (mimeType?.lowercase()) {
                "image/jpeg" -> "jpg"
                "image/webp" -> "webp"
                else -> "png"
            }
            val safeName = "clip_${transferId.take(32)}.$ext"
            val file = File(cacheDir, safeName)
            inProgressFiles.add(safeName)
            pruneLocked(System.currentTimeMillis())
            return file
        }
    }

    fun releaseInProgress(file: File) {
        synchronized(lock) {
            inProgressFiles.remove(file.name)
        }
    }

    fun markActive(file: File, mimeType: String?) {
        synchronized(lock) {
            inProgressFiles.remove(file.name)
            activeFileName = file.name
            activeMimeType = mimeType ?: "image/png"
            pruneLocked(System.currentTimeMillis())
        }
    }

    fun getActiveImage(): Pair<File, String>? = synchronized(lock) {
        val name = activeFileName ?: return@synchronized null
        val file = File(cacheDir, name)
        if (!file.exists() || !file.isFile) {
            activeFileName = null
            activeMimeType = null
            return@synchronized null
        }
        file to (activeMimeType ?: "image/png")
    }

    fun prune(nowMs: Long = System.currentTimeMillis()) {
        synchronized(lock) {
            pruneLocked(nowMs)
        }
    }

    fun totalBytes(): Long = synchronized(lock) {
        if (!cacheDir.exists()) return@synchronized 0L
        cacheDir.listFiles()?.filter { it.isFile }?.sumOf { it.length() } ?: 0L
    }

    fun saveActiveToGallery(): Pair<Boolean, String> {
        val (file, mime) = getActiveImage() ?: return false to "No active clipboard image to save."
        synchronized(lock) { inProgressFiles.add(file.name) }
        try {
            val resolver = context.applicationContext.contentResolver
            val displayName = "Nexus_${System.currentTimeMillis()}.${file.extension.ifBlank { "png" }}"
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                val values = ContentValues().apply {
                    put(MediaStore.Images.Media.DISPLAY_NAME, displayName)
                    put(MediaStore.Images.Media.MIME_TYPE, mime)
                    put(MediaStore.Images.Media.RELATIVE_PATH, "${Environment.DIRECTORY_PICTURES}/Nexus")
                    put(MediaStore.Images.Media.IS_PENDING, 1)
                }
                val uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values)
                    ?: return false to "Could not create Gallery entry."
                return try {
                    resolver.openOutputStream(uri)?.use { out ->
                        file.inputStream().use { inp -> inp.copyTo(out) }
                    } ?: return false to "Could not write Gallery image."
                    values.clear()
                    values.put(MediaStore.Images.Media.IS_PENDING, 0)
                    resolver.update(uri, values, null, null)
                    true to "Saved to Pictures/Nexus."
                } catch (ex: Exception) {
                    runCatching { resolver.delete(uri, null, null) }
                    false to "Failed to save image to Gallery."
                }
            } else {
                @Suppress("DEPRECATION")
                val picDir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES), "Nexus")
                picDir.mkdirs()
                val dest = File(picDir, displayName)
                file.inputStream().use { inp -> dest.outputStream().use { out -> inp.copyTo(out) } }
                return true to "Saved to Pictures/Nexus."
            }
        } finally {
            synchronized(lock) { inProgressFiles.remove(file.name) }
        }
    }

    private fun pruneLocked(nowMs: Long) {
        if (!cacheDir.exists()) return
        val files = cacheDir.listFiles()?.filter { it.isFile }?.toMutableList() ?: return
        // 1. Expire inactive files older than 30 minutes
        val it = files.iterator()
        while (it.hasNext()) {
            val f = it.next()
            if (f.name == activeFileName || f.name in inProgressFiles) continue
            if (nowMs - f.lastModified() >= INACTIVE_TTL_MS) {
                runCatching { f.delete() }
                it.remove()
            }
        }
        // 2. Enforce 64 MiB max cache cap by deleting oldest inactive files first
        var total = files.sumOf { it.length() }
        if (total > MAX_CACHE_BYTES) {
            val candidates = files
                .filter { it.name != activeFileName && it.name !in inProgressFiles }
                .sortedBy { it.lastModified() }
            for (f in candidates) {
                if (total <= MAX_CACHE_BYTES) break
                val len = f.length()
                if (runCatching { f.delete() }.getOrDefault(false)) {
                    total -= len
                }
            }
        }
    }
}
