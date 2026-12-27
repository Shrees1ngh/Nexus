package com.nexus.android.ui.state

import com.nexus.android.protocol.ConnectionState

enum class FeatureCapabilityId {
    DEVICE_DISCOVERY,
    SECURE_PAIRING,
    AUTO_RECONNECT,
    FILE_SHARING,
    FOLDER_SHARING,
    NATIVE_OS_SHARING,
    SMART_CLIPBOARD,
    NOTIFICATION_MIRRORING,
    PC_FILES,
    FOLDER_SYNC,
    REMOTE_CONTROL_PC,
    WIRELESS_KEYBOARD,
    TRACKPAD,
    PRESENTATION_MODE,
    SCREEN_SHARING,
    SECOND_SCREEN,
    WIRELESS_WEBCAM,
    MEDIA_PLAYBACK,
    PC_AUDIO_ON_PHONE,
    PHONE_AUDIO_ON_PC,
    PHONE_MIC_FOR_PC,
    FIND_PC,
    RING_PC,
    LOCK_PC,
    SLEEP_PC,
    HIBERNATE_PC,
    RESTART_PC,
    SHUTDOWN_PC,
    CROSS_DEVICE_CONTINUITY,
    SHARED_WORKSPACE,
    AUTOMATION
}

enum class CapabilityAvailability {
    READY_TO_USE,
    DEVICE_DISCONNECTED,
    PERMISSION_REQUIRED,
    DISABLED_BY_USER,
    UNSUPPORTED_BY_PEER,
    PLANNED_NOT_IMPLEMENTED
}

data class CapabilityDescriptor(
    val id: FeatureCapabilityId,
    val title: String,
    val category: String,
    val availability: CapabilityAvailability,
    val statusLabel: String,
    val detailText: String,
    val isImplemented: Boolean,
    val canOperate: Boolean
)

/**
 * Single capability-driven presentation model reflecting the actual selected PC,
 * authenticated session, user opt-in preferences, and Android permission state.
 */
object FeatureCapabilityRegistry {

    fun evaluate(
        id: FeatureCapabilityId,
        state: NexusUiState,
        hasNotificationListenerAccess: Boolean = state.notificationMirrorState.permissionGranted
    ): CapabilityDescriptor {
        val isConnected = state.connectionState == ConnectionState.PairedReady
        return when (id) {
            FeatureCapabilityId.DEVICE_DISCOVERY -> CapabilityDescriptor(
                id = id,
                title = "Device discovery",
                category = "Connectivity",
                availability = CapabilityAvailability.READY_TO_USE,
                statusLabel = "Active",
                detailText = "Finds Nexus Desktop on your local Wi-Fi network automatically.",
                isImplemented = true,
                canOperate = true
            )
            FeatureCapabilityId.SECURE_PAIRING -> CapabilityDescriptor(
                id = id,
                title = "Secure pairing",
                category = "Connectivity",
                availability = CapabilityAvailability.READY_TO_USE,
                statusLabel = "Ready",
                detailText = "Pair a Windows PC using QR code with pinned TLS and ECDSA P-256 identity.",
                isImplemented = true,
                canOperate = true
            )
            FeatureCapabilityId.AUTO_RECONNECT -> CapabilityDescriptor(
                id = id,
                title = "Automatic reconnection",
                category = "Connectivity",
                availability = if (state.autoConnectEnabled) {
                    CapabilityAvailability.READY_TO_USE
                } else {
                    CapabilityAvailability.DISABLED_BY_USER
                },
                statusLabel = if (state.autoConnectEnabled) "Enabled" else "Off",
                detailText = "Reconnects automatically to your preferred PC when on the same network.",
                isImplemented = true,
                canOperate = state.autoConnectEnabled
            )
            FeatureCapabilityId.FILE_SHARING,
            FeatureCapabilityId.FOLDER_SHARING,
            FeatureCapabilityId.NATIVE_OS_SHARING -> {
                val title = when (id) {
                    FeatureCapabilityId.FILE_SHARING -> "Send files"
                    FeatureCapabilityId.FOLDER_SHARING -> "Send folder"
                    else -> "Android Share Sheet"
                }
                if (isConnected) {
                    CapabilityDescriptor(
                        id = id,
                        title = title,
                        category = "Files",
                        availability = CapabilityAvailability.READY_TO_USE,
                        statusLabel = "Ready",
                        detailText = "Resumable encrypted transfers over local Wi-Fi.",
                        isImplemented = true,
                        canOperate = true
                    )
                } else {
                    CapabilityDescriptor(
                        id = id,
                        title = title,
                        category = "Files",
                        availability = CapabilityAvailability.DEVICE_DISCONNECTED,
                        statusLabel = "PC offline",
                        detailText = "Connect to your Windows PC to send or receive files.",
                        isImplemented = true,
                        canOperate = false
                    )
                }
            }
            FeatureCapabilityId.SMART_CLIPBOARD -> {
                val avail = when {
                    !isConnected -> CapabilityAvailability.DEVICE_DISCONNECTED
                    !state.peerSupportsClipboard -> CapabilityAvailability.UNSUPPORTED_BY_PEER
                    state.isClipboardPaused -> CapabilityAvailability.DISABLED_BY_USER
                    else -> CapabilityAvailability.READY_TO_USE
                }
                val label = when (avail) {
                    CapabilityAvailability.READY_TO_USE -> "Ready"
                    CapabilityAvailability.DEVICE_DISCONNECTED -> "PC offline"
                    CapabilityAvailability.UNSUPPORTED_BY_PEER -> "Unsupported by PC"
                    CapabilityAvailability.DISABLED_BY_USER -> "Paused"
                    else -> "Unavailable"
                }
                CapabilityDescriptor(
                    id = id,
                    title = "Smart Clipboard",
                    category = "Clipboard",
                    availability = avail,
                    statusLabel = label,
                    detailText = state.clipboardAvailabilityText ?: "Share text, links, and images with your PC.",
                    isImplemented = true,
                    canOperate = avail == CapabilityAvailability.READY_TO_USE
                )
            }
            FeatureCapabilityId.NOTIFICATION_MIRRORING -> {
                val avail = when {
                    !hasNotificationListenerAccess -> CapabilityAvailability.PERMISSION_REQUIRED
                    !state.notificationMirrorForActiveHost || state.notificationMirrorPaused -> CapabilityAvailability.DISABLED_BY_USER
                    !isConnected -> CapabilityAvailability.DEVICE_DISCONNECTED
                    else -> CapabilityAvailability.READY_TO_USE
                }
                val label = when {
                    avail == CapabilityAvailability.READY_TO_USE -> "Active"
                    avail == CapabilityAvailability.PERMISSION_REQUIRED -> "Access required"
                    state.notificationMirrorPaused -> "Paused"
                    avail == CapabilityAvailability.DISABLED_BY_USER -> "Off"
                    avail == CapabilityAvailability.DEVICE_DISCONNECTED -> "PC offline"
                    else -> "Unavailable"
                }
                CapabilityDescriptor(
                    id = id,
                    title = "Notification mirroring",
                    category = "Notifications",
                    availability = avail,
                    statusLabel = label,
                    detailText = "Mirror Android notifications to your Windows PC.",
                    isImplemented = true,
                    canOperate = avail == CapabilityAvailability.READY_TO_USE
                )
            }
            FeatureCapabilityId.PC_AUDIO_ON_PHONE,
            FeatureCapabilityId.PHONE_AUDIO_ON_PC,
            FeatureCapabilityId.PHONE_MIC_FOR_PC -> {
                val (title, targetMode, detail) = when (id) {
                    FeatureCapabilityId.PC_AUDIO_ON_PHONE -> Triple(
                        "PC audio on phone",
                        com.nexus.android.audio.AudioBridgeProtocol.MODE_PC_TO_PHONE,
                        "Listen to live Windows PC audio through your phone speaker or headphones."
                    )
                    FeatureCapabilityId.PHONE_AUDIO_ON_PC -> Triple(
                        "Phone audio on PC",
                        com.nexus.android.audio.AudioBridgeProtocol.MODE_PHONE_TO_PC,
                        "Stream phone app media audio directly to your Windows PC speakers."
                    )
                    else -> Triple(
                        "Phone microphone",
                        com.nexus.android.audio.AudioBridgeProtocol.MODE_MIC_TO_PC,
                        "Stream your phone microphone over encrypted /ws/audio to PC speakers."
                    )
                }
                val isThisModeActive = state.audioBridgeState.isActive && state.audioBridgeState.mode == targetMode
                val avail = if (isConnected) CapabilityAvailability.READY_TO_USE else CapabilityAvailability.DEVICE_DISCONNECTED
                val label = when {
                    !isConnected -> "PC offline"
                    isThisModeActive -> "Streaming"
                    state.audioBridgeState.isConnecting && state.audioBridgeState.mode == targetMode -> "Starting"
                    else -> "Ready"
                }
                CapabilityDescriptor(id, title, "Sound & media", avail, label, detail, isImplemented = true, canOperate = isConnected)
            }
            FeatureCapabilityId.REMOTE_CONTROL_PC,
            FeatureCapabilityId.WIRELESS_KEYBOARD,
            FeatureCapabilityId.TRACKPAD,
            FeatureCapabilityId.PRESENTATION_MODE,
            FeatureCapabilityId.MEDIA_PLAYBACK,
            FeatureCapabilityId.LOCK_PC,
            FeatureCapabilityId.FIND_PC,
            FeatureCapabilityId.RING_PC,
            FeatureCapabilityId.SLEEP_PC,
            FeatureCapabilityId.HIBERNATE_PC,
            FeatureCapabilityId.RESTART_PC,
            FeatureCapabilityId.SHUTDOWN_PC -> {
                val (title, category, detail) = when (id) {
                    FeatureCapabilityId.REMOTE_CONTROL_PC -> Triple("Control PC", "Remote interaction", "Control Windows cursor, keys, audio, and screen lock remotely.")
                    FeatureCapabilityId.WIRELESS_KEYBOARD -> Triple("Wireless keyboard", "Remote interaction", "Type text and send special keys directly to your Windows PC.")
                    FeatureCapabilityId.TRACKPAD -> Triple("Trackpad", "Remote interaction", "Use your phone screen as a low-latency wireless trackpad with scroll.")
                    FeatureCapabilityId.PRESENTATION_MODE -> Triple("Presentation mode", "Remote interaction", "Control slides (F5, Next, Prev, Black screen) over encrypted LAN.")
                    FeatureCapabilityId.MEDIA_PLAYBACK -> Triple("PC volume & media", "Sound & media", "Adjust master PC volume, mute, and play/pause/skip media on Windows.")
                    FeatureCapabilityId.FIND_PC -> Triple("Find PC", "System & power", "Ping your Windows PC over LAN and raise an attention banner on screen.")
                    FeatureCapabilityId.RING_PC -> Triple("Ring PC", "System & power", "Play an audible chime on your Windows PC speakers to locate it.")
                    FeatureCapabilityId.LOCK_PC -> Triple("Lock PC", "System & power", "Lock your Windows session securely with confirmation.")
                    FeatureCapabilityId.SLEEP_PC -> Triple("Sleep", "System & power", "Put your Windows PC to sleep with confirmation.")
                    FeatureCapabilityId.HIBERNATE_PC -> Triple("Hibernate", "System & power", "Hibernate your Windows PC cleanly when supported by Windows.")
                    FeatureCapabilityId.RESTART_PC -> Triple("Restart", "System & power", "Restart your Windows PC safely after confirmation.")
                    else -> Triple("Shut down", "System & power", "Shut down your Windows PC safely after confirmation.")
                }
                val isPowerCmd = id in setOf(
                    FeatureCapabilityId.SLEEP_PC,
                    FeatureCapabilityId.HIBERNATE_PC,
                    FeatureCapabilityId.RESTART_PC,
                    FeatureCapabilityId.SHUTDOWN_PC
                )
                val avail = when {
                    !isConnected -> CapabilityAvailability.DEVICE_DISCONNECTED
                    !state.pcRemoteState.isEnabledOnPc -> CapabilityAvailability.PERMISSION_REQUIRED
                    isPowerCmd && !state.pcRemoteState.allowPowerActions -> CapabilityAvailability.PERMISSION_REQUIRED
                    id == FeatureCapabilityId.HIBERNATE_PC && !state.pcRemoteState.canHibernate -> CapabilityAvailability.UNSUPPORTED_BY_PEER
                    else -> CapabilityAvailability.READY_TO_USE
                }
                val label = when {
                    !isConnected -> "PC offline"
                    !state.pcRemoteState.isEnabledOnPc -> "Enable on PC"
                    isPowerCmd && !state.pcRemoteState.allowPowerActions -> "Power off"
                    id == FeatureCapabilityId.HIBERNATE_PC && !state.pcRemoteState.canHibernate -> "Disabled on PC"
                    id == FeatureCapabilityId.RING_PC && state.pcRemoteState.isRingingPc -> "Ringing"
                    else -> "Ready"
                }
                CapabilityDescriptor(id, title, category, avail, label, detail, isImplemented = true, canOperate = isConnected)
            }
            FeatureCapabilityId.SCREEN_SHARING -> CapabilityDescriptor(
                id = id,
                title = "Mirror screen",
                category = "Display & camera",
                availability = if (isConnected) CapabilityAvailability.READY_TO_USE else CapabilityAvailability.DEVICE_DISCONNECTED,
                statusLabel = if (isConnected) "Ready" else "PC offline",
                detailText = "Stream your Android screen live to Windows over pinned H.264 WebSocket.",
                isImplemented = true,
                canOperate = isConnected
            )
            FeatureCapabilityId.SECOND_SCREEN -> CapabilityDescriptor(
                id = id,
                title = "Second screen",
                category = "Display & camera",
                availability = if (isConnected) CapabilityAvailability.READY_TO_USE else CapabilityAvailability.DEVICE_DISCONNECTED,
                statusLabel = if (isConnected) "Ready" else "PC offline",
                detailText = "Cast a Windows monitor to your phone with optional touch click.",
                isImplemented = true,
                canOperate = isConnected
            )
            FeatureCapabilityId.WIRELESS_WEBCAM -> CapabilityDescriptor(
                id = id,
                title = "Wireless webcam",
                category = "Display & camera",
                availability = if (isConnected) CapabilityAvailability.READY_TO_USE else CapabilityAvailability.DEVICE_DISCONNECTED,
                statusLabel = if (isConnected) "Ready" else "PC offline",
                detailText = "Stream your phone camera as a PC webcam over encrypted LAN.",
                isImplemented = true,
                canOperate = true
            )
            FeatureCapabilityId.CROSS_DEVICE_CONTINUITY -> CapabilityDescriptor(
                id = id,
                title = "Continuity",
                category = "Productivity",
                availability = CapabilityAvailability.READY_TO_USE,
                statusLabel = if (isConnected) "Ready" else "Local",
                detailText = "Quick handoff to your PC clipboard, live activity feed, and shortcut tiles.",
                isImplemented = true,
                canOperate = true
            )
            FeatureCapabilityId.SHARED_WORKSPACE -> CapabilityDescriptor(
                id = id,
                title = "Shared workspace",
                category = "Productivity",
                availability = CapabilityAvailability.READY_TO_USE,
                statusLabel = "Ready",
                detailText = "Pin notes and links locally for fast copy, open, or handoff to your PC.",
                isImplemented = true,
                canOperate = true
            )
            FeatureCapabilityId.AUTOMATION -> CapabilityDescriptor(
                id = id,
                title = "Automation",
                category = "Productivity",
                availability = CapabilityAvailability.READY_TO_USE,
                statusLabel = "Ready",
                detailText = "Create and run local trigger-based productivity rules.",
                isImplemented = true,
                canOperate = true
            )
            else -> plannedDescriptor(id)
        }
    }

    private fun plannedDescriptor(id: FeatureCapabilityId): CapabilityDescriptor {
        val (title, category, detail) = when (id) {
            FeatureCapabilityId.PC_FILES -> Triple("PC files", "Files", "Browse Windows folders from your phone in a future update.")
            FeatureCapabilityId.FOLDER_SYNC -> Triple("Folder sync", "Files", "Automatic folder synchronization is planned for a future update.")
            FeatureCapabilityId.REMOTE_CONTROL_PC -> Triple("Control PC", "Remote interaction", "Remote cursor and keyboard control is planned for a future update.")
            FeatureCapabilityId.WIRELESS_KEYBOARD -> Triple("Wireless keyboard", "Remote interaction", "Type on your Windows PC from your phone in a future update.")
            FeatureCapabilityId.TRACKPAD -> Triple("Trackpad", "Remote interaction", "Multi-touch trackpad control is planned for a future update.")
            FeatureCapabilityId.PRESENTATION_MODE -> Triple("Presentation mode", "Remote interaction", "Slide navigation controls are planned for a future update.")
            FeatureCapabilityId.SCREEN_SHARING -> Triple("Screen sharing", "Display & camera", "Low-latency PC screen viewing is planned for a future update.")
            FeatureCapabilityId.SECOND_SCREEN -> Triple("Second screen", "Display & camera", "Use your phone or tablet as an extended display in a future update.")
            FeatureCapabilityId.WIRELESS_WEBCAM -> Triple("Wireless webcam", "Display & camera", "Stream your phone camera as a PC webcam in a future update.")
            FeatureCapabilityId.MEDIA_PLAYBACK -> Triple("Media playback", "Sound & media", "Control PC media playback and volume in a future update.")
            FeatureCapabilityId.PC_AUDIO_ON_PHONE -> Triple("PC audio on phone", "Sound & media", "Listen to PC audio on your phone in a future update.")
            FeatureCapabilityId.PHONE_AUDIO_ON_PC -> Triple("Phone audio on PC", "Sound & media", "Route phone audio to PC speakers in a future update.")
            FeatureCapabilityId.PHONE_MIC_FOR_PC -> Triple("Phone microphone", "Sound & media", "Use your phone microphone on your PC in a future update.")
            FeatureCapabilityId.FIND_PC -> Triple("Find PC", "System & power", "Locate your PC on the network in a future update.")
            FeatureCapabilityId.RING_PC -> Triple("Ring PC", "System & power", "Play a chime on your PC to find it in a future update.")
            FeatureCapabilityId.LOCK_PC -> Triple("Lock PC", "System & power", "Lock your Windows session remotely in a future update.")
            FeatureCapabilityId.SLEEP_PC -> Triple("Sleep", "System & power", "Put your PC to sleep remotely in a future update.")
            FeatureCapabilityId.HIBERNATE_PC -> Triple("Hibernate", "System & power", "Hibernate your PC remotely in a future update.")
            FeatureCapabilityId.RESTART_PC -> Triple("Restart", "System & power", "Restart your PC with confirmation in a future update.")
            FeatureCapabilityId.SHUTDOWN_PC -> Triple("Shut down", "System & power", "Shut down your PC with confirmation in a future update.")
            FeatureCapabilityId.CROSS_DEVICE_CONTINUITY -> Triple("Cross-device continuity", "Productivity", "Continue tasks across phone and PC in a future update.")
            FeatureCapabilityId.SHARED_WORKSPACE -> Triple("Shared workspace", "Productivity", "Shared cross-device workspace is planned for a future update.")
            FeatureCapabilityId.AUTOMATION -> Triple("Automation", "Productivity", "Context-aware triggers between devices are planned for a future update.")
            else -> Triple(id.name, "Tools", "Planned for a future update.")
        }
        return CapabilityDescriptor(
            id = id,
            title = title,
            category = category,
            availability = CapabilityAvailability.PLANNED_NOT_IMPLEMENTED,
            statusLabel = "Planned",
            detailText = detail,
            isImplemented = false,
            canOperate = false
        )
    }
}
