package com.nexus.android.clipboard

import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.os.PersistableBundle
import java.util.UUID

class AndroidClipboardProvider(
    context: Context,
    private val onClipboardChanged: () -> Unit
) : NativeClipboardProvider {
    private val appContext = context.applicationContext
    private val clipboard = appContext.getSystemService(ClipboardManager::class.java)
    private val main = Handler(Looper.getMainLooper())
    @Volatile private var wantsMonitoring = false
    private var registered = false

    private val listener = ClipboardManager.OnPrimaryClipChangedListener {
        if (wantsMonitoring) onClipboardChanged()
    }

    override val available: Boolean get() = clipboard != null

    override fun setMonitoring(enabled: Boolean) {
        wantsMonitoring = enabled
        if (Looper.myLooper() == Looper.getMainLooper()) updateListener()
        else main.post(::updateListener)
    }

    private fun updateListener() {
        val manager = clipboard ?: return
        val enabled = wantsMonitoring
        if (registered == enabled) return
        if (enabled) manager.addPrimaryClipChangedListener(listener)
        else manager.removePrimaryClipChangedListener(listener)
        registered = enabled
    }

    override fun read(): LocalClipboard {
        val manager = clipboard ?: return LocalClipboard()
        return runCatching {
            val clip = manager.primaryClip ?: return@runCatching LocalClipboard()
            val metadata = clip.description.extras
            val fromNexus = metadata?.containsKey(NEXUS_WRITE_MARKER) == true
            if (metadata?.getBoolean(SENSITIVE_KEY) == true)
                return@runCatching LocalClipboard(sensitive = true, fromNexus = fromNexus)
            if (clip.itemCount <= 0) return@runCatching LocalClipboard(fromNexus = fromNexus)
            val desc = clip.description
            val hasTextLikeMime = desc.hasMimeType(ClipDescription.MIMETYPE_TEXT_PLAIN) ||
                desc.hasMimeType(ClipDescription.MIMETYPE_TEXT_HTML) ||
                desc.hasMimeType(ClipDescription.MIMETYPE_TEXT_INTENT) ||
                desc.hasMimeType(ClipDescription.MIMETYPE_TEXT_URILIST)
            val item = clip.getItemAt(0)
            val rawText = item.text?.toString()
                ?: if (hasTextLikeMime) item.coerceToText(appContext)?.toString() else null
            LocalClipboard(rawText, fromNexus = fromNexus)
        }.getOrDefault(LocalClipboard())
    }

    override fun write(text: String, canVerify: Boolean): ClipboardWriteResult {
        val manager = clipboard ?: return ClipboardWriteResult.UNAVAILABLE
        val token = UUID.randomUUID().toString()
        val clip = ClipData.newPlainText("Nexus", text)
        clip.description.extras = PersistableBundle().apply { putString(NEXUS_WRITE_MARKER, token) }
        // ClipboardManager uses a synchronous Binder call. There is no queued write to outlive a timeout.
        return runCatching {
            manager.setPrimaryClip(clip)
            if (canVerify && manager.primaryClipDescription?.extras?.getString(NEXUS_WRITE_MARKER) == token)
                ClipboardWriteResult.APPLIED
            else ClipboardWriteResult.UNVERIFIED
        }.getOrDefault(ClipboardWriteResult.UNAVAILABLE)
    }

    private companion object {
        const val NEXUS_WRITE_MARKER = "com.nexus.android.clipboard.write"
        const val SENSITIVE_KEY = "android.content.extra.IS_SENSITIVE"
    }
}
