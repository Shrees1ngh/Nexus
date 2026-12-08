package com.nexus.android.clipboard

data class LocalClipboard(
    val text: String? = null,
    val sensitive: Boolean = false,
    val fromNexus: Boolean = false,
    val htmlText: String? = null
)

data class ClipboardCapabilityState(val canRead: Boolean, val canWrite: Boolean)

// A future provider can supply additional capabilities through this interface.
interface NativeClipboardProvider {
    val available: Boolean
    fun setMonitoring(enabled: Boolean)
    fun read(): LocalClipboard
    fun write(text: String, canVerify: Boolean, htmlText: String? = null): ClipboardWriteResult
    fun writeImageFile(file: java.io.File): ClipboardWriteResult = ClipboardWriteResult.UNAVAILABLE
}

class ClipboardCoordinator(
    private val provider: NativeClipboardProvider,
    private val manager: ClipboardSyncManager,
    private val activePeer: () -> ClipboardPeer?,
    private val syncEnabled: (String) -> Boolean,
    private val autoSend: (String) -> Boolean,
    private val autoReceive: (String) -> Boolean,
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    @Volatile private var foreground = false
    @Volatile private var focused = false

    val capabilityState: ClipboardCapabilityState
        get() = ClipboardCapabilityState(provider.available && foreground && focused, provider.available)

    fun setForeground(visible: Boolean) {
        foreground = visible
        refresh()
    }

    fun setWindowFocus(hasFocus: Boolean) {
        focused = hasFocus
        refresh()
    }

    fun refresh(change: () -> Unit = {}) {
        manager.updateAvailability(change)
        provider.setMonitoring(monitoredPeer() != null)
    }

    fun onLocalClipboardChanged() {
        val peer = monitoredPeer() ?: return
        manager.onLocalClipboardChanged(peer, provider.read(), autoSend(peer.id))
    }

    // The share sheet, process-text action, and tile can reuse the manager's explicit send path.
    fun sendCurrentClipboard(): Pair<Boolean, String> {
        val peer = activePeer()
        if (peer == null) {
            val msg = "Connect to a Windows PC before syncing clipboard."
            manager.reportStatus(msg)
            onDiagnosticLog("[Clipboard] Manual send blocked: no active peer (fg=$foreground, focus=$focused).")
            return false to msg
        }
        if (!syncEnabled(peer.id) || peer.protocol == ClipboardProtocol.NONE) {
            val msg = "Clipboard sync is disabled or unsupported by peer."
            manager.reportStatus(msg)
            onDiagnosticLog("[Clipboard] Manual send blocked for peer=${peer.id}: syncEnabled=${syncEnabled(peer.id)}, protocol=${peer.protocol}.")
            return false to msg
        }
        if (!capabilityState.canRead) {
            val msg = "Open and focus Nexus to read the Android clipboard."
            manager.reportStatus(msg)
            onDiagnosticLog("[Clipboard] Manual send blocked: canRead=false (avail=${provider.available}, fg=$foreground, focus=$focused).")
            return false to msg
        }
        val clip = provider.read()
        onDiagnosticLog("[Clipboard] Manual send read: peer=${peer.id}, fg=$foreground, focus=$focused, chars=${clip.text?.length ?: 0}, sensitive=${clip.sensitive}, fromNexus=${clip.fromNexus}.")
        val result = manager.publishLocalClipboard(clip, expectedPeer = peer)
        if (!result.first) manager.reportStatus(result.second)
        return result
    }

    fun sendExplicitText(text: String, htmlText: String? = null): Pair<Boolean, String> {
        val peer = activePeer()
        if (peer == null) {
            val msg = "Connect to a Windows PC before syncing clipboard."
            manager.reportStatus(msg)
            return false to msg
        }
        if (!syncEnabled(peer.id) || peer.protocol == ClipboardProtocol.NONE) {
            val msg = "Clipboard sync is disabled or unsupported by peer."
            manager.reportStatus(msg)
            return false to msg
        }
        onDiagnosticLog("[Clipboard] Explicit text send: peer=${peer.id}, chars=${text.length}, hasHtml=${htmlText != null}.")
        val result = manager.publishLocalClipboard(LocalClipboard(text = text, htmlText = htmlText), expectedPeer = peer)
        if (!result.first) manager.reportStatus(result.second)
        return result
    }

    fun write(text: String, htmlText: String? = null): ClipboardWriteResult {
        val state = capabilityState
        if (!state.canWrite) return ClipboardWriteResult.UNAVAILABLE
        return provider.write(text, state.canRead, htmlText)
    }

    fun readCurrentForHistoryIfSafe(): LocalClipboard? =
        if (capabilityState.canRead) provider.read() else null

    fun writeImageFile(file: java.io.File): ClipboardWriteResult {
        val state = capabilityState
        if (!state.canWrite) return ClipboardWriteResult.UNAVAILABLE
        return provider.writeImageFile(file)
    }

    private fun monitoredPeer(): ClipboardPeer? {
        if (!capabilityState.canRead) return null
        val peer = activePeer() ?: return null
        return peer.takeIf { it.protocol != ClipboardProtocol.NONE && syncEnabled(it.id) &&
            (autoSend(it.id) || autoReceive(it.id)) }
    }
}
