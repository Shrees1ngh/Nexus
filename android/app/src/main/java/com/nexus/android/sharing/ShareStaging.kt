package com.nexus.android.sharing

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Process
import android.provider.OpenableColumns
import androidx.core.content.IntentCompat
import com.nexus.android.protocol.FileNameSanitizer
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.File
import java.util.UUID

data class StagedFile(val source: String, val name: String, val size: Long)

object ShareStaging {
    const val MAX_FILES = 32
    const val MAX_BYTES = 512L * 1024 * 1024
    const val DIRECT_STREAM_THRESHOLD_BYTES = 64L * 1024 * 1024
    private const val RESERVE = 32L * 1024 * 1024
    private const val PREFIX = "nexus-stage:"
    private val token = Regex("nexus-stage:[0-9a-f]{32}")
    private val copying = Mutex()
    private fun root(context: Context) = File(context.filesDir, "external-share")

    fun readIntent(intent: Intent): List<Uri> {
        val uris = linkedSetOf<Uri>()
        fun add(uri: Uri) {
            require(uri.scheme == "content" && !uri.authority.isNullOrBlank() && '@' !in uri.authority!! &&
                uri.toString().length <= 8192) { "Select files from a content provider." }
            uris.add(uri)
            require(uris.size <= MAX_FILES) { "Share up to $MAX_FILES files at a time." }
        }
        when (intent.action) {
            Intent.ACTION_SEND -> IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)?.let(::add)
            Intent.ACTION_SEND_MULTIPLE -> IntentCompat.getParcelableArrayListExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)?.let {
                require(it.size <= MAX_FILES)
                it.forEach(::add)
            }
            else -> error("Unsupported share action.")
        }
        intent.clipData?.let { clip ->
            require(clip.itemCount <= MAX_FILES)
            repeat(clip.itemCount) { clip.getItemAt(it).uri?.let(::add) }
        }
        require(uris.isNotEmpty()) { "No readable file was shared." }
        return uris.toList()
    }

    fun isStaged(source: String) = token.matches(source)
    private fun directory(context: Context, source: String): File {
        require(isStaged(source))
        return File(root(context), source.removePrefix(PREFIX))
    }
    fun resolve(context: Context, source: String): File? =
        directory(context, source).listFiles()?.singleOrNull()?.takeIf { it.isFile }

    fun release(context: Context, source: String) {
        if (isStaged(source)) directory(context, source).deleteRecursively()
    }

    // Queues are process-local. After process death none of the old copies are live.
    fun cleanAfterRestart(context: Context) {
        root(context).listFiles()?.filter { isStaged(PREFIX + it.name) }?.forEach { it.deleteRecursively() }
    }

    suspend fun prepare(context: Context, uris: List<Uri>, output: MutableList<StagedFile>) = copying.withLock {
        require(uris.size in 1..MAX_FILES)
        val root = root(context)
        root.mkdirs()
        val existing = root.walkTopDown().filter { it.isFile }.sumOf { it.length() }
        var remaining = minOf(MAX_BYTES, 2 * MAX_BYTES - existing, root.usableSpace - RESERVE)
        for (uri in uris) {
            currentCoroutineContext().ensureActive()
            require(context.checkUriPermission(uri, Process.myPid(), Process.myUid(), Intent.FLAG_GRANT_READ_URI_PERMISSION)
                == android.content.pm.PackageManager.PERMISSION_GRANTED) { "The sending app did not grant read access." }
            require(context.packageManager.resolveContentProvider(uri.authority!!, 0)?.applicationInfo?.uid != Process.myUid())
            val resolver = context.contentResolver
            var name = "shared_file"
            var declared: Long? = null
            resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { cursor ->
                if (cursor.moveToFirst()) {
                    cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME).takeIf { it >= 0 }?.let {
                        name = FileNameSanitizer.sanitize(cursor.getString(it))
                    }
                    cursor.getColumnIndex(OpenableColumns.SIZE).takeIf { it >= 0 && !cursor.isNull(it) }?.let {
                        declared = cursor.getLong(it).takeIf { size -> size >= 0 }
                    }
                }
            }
            val isPersistable = runCatching {
                resolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                true
            }.getOrDefault(false)
            if (isPersistable || (declared != null && declared > DIRECT_STREAM_THRESHOLD_BYTES)) {
                val directSize = declared ?: runCatching {
                    resolver.openAssetFileDescriptor(uri, "r")?.use { it.length } ?: -1L
                }.getOrDefault(-1L)
                if (directSize >= 0L) {
                    output.add(StagedFile(uri.toString(), name, directSize))
                    continue
                }
            }
            require((declared ?: 0) <= remaining) { "Not enough staging space, or the share exceeds 512 MiB." }
            val source = PREFIX + UUID.randomUUID().toString().replace("-", "")
            val folder = directory(context, source)
            check(folder.mkdir())
            try {
                while (name.toByteArray().size > 240) name = name.dropLast(1)
                val file = File(folder, name)
                val bytes = ByteArray(64 * 1024)
                resolver.openInputStream(uri)?.use { input ->
                    file.outputStream().use { sink ->
                        while (true) {
                            currentCoroutineContext().ensureActive()
                            val n = input.read(bytes)
                            if (n < 0) break
                            require(n <= remaining && root.usableSpace - RESERVE >= n) { "Insufficient private storage for this share." }
                            sink.write(bytes, 0, n)
                            remaining -= n
                        }
                    }
                } ?: error("Unable to open the selected file.")
                require(declared == null || file.length() == declared) { "A selected file changed while being read." }
                output.add(StagedFile(source, name, file.length()))
            } catch (failure: Throwable) {
                release(context, source)
                throw failure
            }
        }
    }
}
