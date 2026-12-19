package com.nexus.android.controls

import android.app.NotificationManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.database.ContentObserver
import android.hardware.camera2.CameraAccessException
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.provider.Settings
import com.nexus.android.protocol.DeviceAudioRoutes
import com.nexus.android.protocol.DeviceControlAckStatuses
import com.nexus.android.protocol.DeviceControlActions
import com.nexus.android.protocol.DeviceControlTargets
import com.nexus.android.protocol.DeviceRingModes
import kotlin.math.roundToInt

data class OsDeviceControlsSnapshot(
    val mediaVolume: Int,
    val mediaVolumeMax: Int,
    val mediaMuted: Boolean,
    val brightnessPercent: Int?,
    val brightnessAuto: Boolean?,
    val brightnessWritable: Boolean,
    val audioRoute: String,
    val inCallRoutingSupported: Boolean,
    val dndEnabled: Boolean,
    val dndAccessGranted: Boolean,
    val torchSupported: Boolean,
    val torchAvailable: Boolean,
    val torchEnabled: Boolean,
    val ringMode: String
)

data class DeviceControlExecutionResult(
    val status: String,
    val detail: String? = null
)

interface DeviceControlsOsGateway {
    fun isWriteSettingsGranted(): Boolean
    fun isDndAccessGranted(): Boolean
    fun startObserving(onUpdated: () -> Unit): Boolean
    fun stopObserving()
    fun readState(): OsDeviceControlsSnapshot
    fun executeCommand(
        target: String,
        action: String,
        intValue: Int?,
        boolValue: Boolean?,
        modeValue: String?
    ): DeviceControlExecutionResult
}

/**
 * Official Android public-API gateway for Phone Controls (`device.controls.v1`):
 * - Media stream volume & mute (`AudioManager.STREAM_MUSIC`)
 * - System display brightness (`Settings.System`, gated on `Settings.System.canWrite`)
 * - Audio output route & active call speakerphone/communication routing (`AudioManager`)
 * - Do Not Disturb (`NotificationManager`, gated on `isNotificationPolicyAccessGranted`)
 * - Rear camera torch (`CameraManager.TorchCallback` & `setTorchMode`)
 * - Ring mode (`AudioManager.setRingerMode`, enforcing DND policy checks for Silent)
 */
class AndroidDeviceControlsGateway(
    private val context: Context
) : DeviceControlsOsGateway {

    companion object {
        private const val ACTION_VOLUME_CHANGED = "android.media.VOLUME_CHANGED_ACTION"
        private const val ACTION_STREAM_MUTE_CHANGED = "android.media.STREAM_MUTE_CHANGED_ACTION"
    }

    private val appContext = context.applicationContext
    private val osLock = Any()

    private val handlerThread = HandlerThread("nexus-device-controls").apply {
        isDaemon = true
        start()
    }
    private val osHandler = Handler(handlerThread.looper)

    @Volatile
    private var observing = false

    @Volatile
    private var onUpdatedCallback: (() -> Unit)? = null

    @Volatile
    private var torchCameraId: String? = discoverTorchCameraId()

    @Volatile
    private var torchAvailable: Boolean = torchCameraId != null

    @Volatile
    private var torchEnabled: Boolean = false
    @Volatile
    private var explicitDndWhileSilent: Boolean = false

    private var broadcastReceiver: BroadcastReceiver? = null
    private var settingsObserver: ContentObserver? = null
    private var audioDeviceCallback: AudioDeviceCallback? = null
    private var modeChangedListener: AudioManager.OnModeChangedListener? = null
    private var torchCallback: CameraManager.TorchCallback? = null

    override fun isWriteSettingsGranted(): Boolean =
        runCatching { Settings.System.canWrite(appContext) }.getOrDefault(false)

    override fun isDndAccessGranted(): Boolean {
        val nm = appContext.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return false
        return runCatching { nm.isNotificationPolicyAccessGranted }.getOrDefault(false)
    }

    override fun startObserving(onUpdated: () -> Unit): Boolean {
        synchronized(osLock) {
            onUpdatedCallback = onUpdated
            if (observing) return true
            observing = true

            registerSystemBroadcastsLocked()
            registerSettingsObserverLocked()
            registerAudioCallbacksLocked()
            registerTorchCallbackLocked()
            return true
        }
    }

    override fun stopObserving() {
        val rxToUnregister: BroadcastReceiver?
        val obsToUnregister: ContentObserver?
        val audioCbToUnregister: AudioDeviceCallback?
        val modeCbToUnregister: AudioManager.OnModeChangedListener?
        val torchCbToUnregister: CameraManager.TorchCallback?

        synchronized(osLock) {
            if (!observing) return
            observing = false
            onUpdatedCallback = null
            rxToUnregister = broadcastReceiver
            broadcastReceiver = null
            obsToUnregister = settingsObserver
            settingsObserver = null
            audioCbToUnregister = audioDeviceCallback
            audioDeviceCallback = null
            modeCbToUnregister = modeChangedListener
            modeChangedListener = null
            torchCbToUnregister = torchCallback
            torchCallback = null
        }

        osHandler.removeCallbacksAndMessages(null)
        if (rxToUnregister != null) {
            runCatching { appContext.unregisterReceiver(rxToUnregister) }
        }
        if (obsToUnregister != null) {
            runCatching { appContext.contentResolver.unregisterContentObserver(obsToUnregister) }
        }
        val audio = appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
        if (audio != null && audioCbToUnregister != null) {
            runCatching { audio.unregisterAudioDeviceCallback(audioCbToUnregister) }
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && audio != null && modeCbToUnregister != null) {
            runCatching { audio.removeOnModeChangedListener(modeCbToUnregister) }
        }
        val cam = appContext.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
        if (cam != null && torchCbToUnregister != null) {
            runCatching { cam.unregisterTorchCallback(torchCbToUnregister) }
        }
    }

    override fun readState(): OsDeviceControlsSnapshot {
        val audio = appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
        val nm = appContext.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
        val cr = appContext.contentResolver

        val minVol = if (audio != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            runCatching { audio.getStreamMinVolume(AudioManager.STREAM_MUSIC) }.getOrDefault(0).coerceAtLeast(0)
        } else {
            0
        }
        val maxVol = audio?.let { runCatching { it.getStreamMaxVolume(AudioManager.STREAM_MUSIC) }.getOrNull() }
            ?.coerceIn(1, 1000) ?: 15
        val rawVol = audio?.let { runCatching { it.getStreamVolume(AudioManager.STREAM_MUSIC) }.getOrNull() }
            ?.coerceIn(0, maxVol) ?: 0
        val muted = audio?.let { runCatching { it.isStreamMute(AudioManager.STREAM_MUSIC) }.getOrDefault(false) } ?: false

        // Normalize effective step to 0..volumeSpan so minVol>0 doesn't confuse UI
        val effectiveVol = (rawVol - minVol).coerceAtLeast(0)
        val effectiveMax = (maxVol - minVol).coerceAtLeast(1)

        val rawBrightness = runCatching { Settings.System.getInt(cr, Settings.System.SCREEN_BRIGHTNESS) }.getOrNull()
        val brightnessPercent = rawBrightness?.coerceIn(0, 255)?.let {
            ((it * 100.0) / 255.0).roundToInt().coerceIn(0, 100)
        }
        val brightnessMode = runCatching { Settings.System.getInt(cr, Settings.System.SCREEN_BRIGHTNESS_MODE) }.getOrNull()
        val brightnessAuto = brightnessMode?.let { it == Settings.System.SCREEN_BRIGHTNESS_MODE_AUTOMATIC }
        val brightnessWritable = isWriteSettingsGranted()

        val (audioRoute, inCallSupported) = readAudioRouting(audio)

        val dndAccess = isDndAccessGranted()
        val filter = nm?.let { runCatching { it.currentInterruptionFilter }.getOrNull() }
            ?: NotificationManager.INTERRUPTION_FILTER_ALL
        val ringMode = when (audio?.let { runCatching { it.ringerMode }.getOrNull() }) {
            AudioManager.RINGER_MODE_NORMAL -> DeviceRingModes.NORMAL
            AudioManager.RINGER_MODE_VIBRATE -> DeviceRingModes.VIBRATE
            AudioManager.RINGER_MODE_SILENT -> DeviceRingModes.SILENT
            else -> DeviceRingModes.UNKNOWN
        }
        val dndEnabled = if (ringMode == DeviceRingModes.SILENT && !explicitDndWhileSilent) {
            false
        } else {
            filter != NotificationManager.INTERRUPTION_FILTER_ALL &&
                filter != NotificationManager.INTERRUPTION_FILTER_UNKNOWN
        }

        val camId = torchCameraId ?: discoverTorchCameraId().also {
            torchCameraId = it
            if (it == null) torchAvailable = false
        }

        return OsDeviceControlsSnapshot(
            mediaVolume = effectiveVol.coerceIn(0, effectiveMax),
            mediaVolumeMax = effectiveMax,
            mediaMuted = muted || effectiveVol == 0,
            brightnessPercent = brightnessPercent,
            brightnessAuto = brightnessAuto,
            brightnessWritable = brightnessWritable,
            audioRoute = audioRoute,
            inCallRoutingSupported = inCallSupported,
            dndEnabled = dndEnabled,
            dndAccessGranted = dndAccess,
            torchSupported = camId != null,
            torchAvailable = camId != null && torchAvailable,
            torchEnabled = torchEnabled && camId != null,
            ringMode = ringMode
        )
    }

    override fun executeCommand(
        target: String,
        action: String,
        intValue: Int?,
        boolValue: Boolean?,
        modeValue: String?
    ): DeviceControlExecutionResult {
        return when (target) {
            DeviceControlTargets.MEDIA_VOLUME -> executeMediaVolume(action, intValue, boolValue)
            DeviceControlTargets.BRIGHTNESS -> executeBrightness(intValue)
            DeviceControlTargets.AUDIO_ROUTE -> executeAudioRoute(action, modeValue)
            DeviceControlTargets.DND -> executeDnd(action, boolValue)
            DeviceControlTargets.TORCH -> executeTorch(action, boolValue)
            DeviceControlTargets.RING_MODE -> executeRingMode(action, modeValue)
            else -> DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Unsupported control target.")
        }
    }

    private fun executeMediaVolume(action: String, intValue: Int?, boolValue: Boolean?): DeviceControlExecutionResult {
        val audio = appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
            ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Audio service unavailable.")
        val minVol = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            runCatching { audio.getStreamMinVolume(AudioManager.STREAM_MUSIC) }.getOrDefault(0).coerceAtLeast(0)
        } else {
            0
        }
        val maxVol = runCatching { audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC) }.getOrDefault(15).coerceAtLeast(1)

        return runCatching {
            when (action) {
                DeviceControlActions.SET_PERCENT -> {
                    val pct = (intValue ?: 0).coerceIn(0, 100)
                    val span = (maxVol - minVol).coerceAtLeast(1)
                    val step = (minVol + (pct * span / 100.0).roundToInt()).coerceIn(minVol, maxVol)
                    audio.setStreamVolume(AudioManager.STREAM_MUSIC, step, 0)
                    DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                }
                DeviceControlActions.SET_BOOL -> {
                    val mute = boolValue == true
                    audio.adjustStreamVolume(
                        AudioManager.STREAM_MUSIC,
                        if (mute) AudioManager.ADJUST_MUTE else AudioManager.ADJUST_UNMUTE,
                        0
                    )
                    DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                }
                else -> DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)
            }
        }.getOrElse {
            if (it is SecurityException) {
                DeviceControlExecutionResult(DeviceControlAckStatuses.PERMISSION_DENIED, "Audio adjustment blocked by OS policy.")
            } else {
                DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Failed to update phone media volume.")
            }
        }
    }

    private fun executeBrightness(intValue: Int?): DeviceControlExecutionResult {
        if (!isWriteSettingsGranted()) {
            return DeviceControlExecutionResult(
                DeviceControlAckStatuses.PERMISSION_DENIED,
                "Enable 'Modify system settings' for Nexus on your phone."
            )
        }
        val pct = (intValue ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)).coerceIn(0, 100)
        val raw = ((pct * 255.0) / 100.0).roundToInt().coerceIn(0, 255)
        val cr = appContext.contentResolver
        return runCatching {
            // Preserve the user's Adaptive/Auto brightness mode instead of forcing MANUAL.
            // Writing SCREEN_BRIGHTNESS adjusts brightness while leaving automatic mode enabled.
            Settings.System.putInt(cr, Settings.System.SCREEN_BRIGHTNESS, raw)
            DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
        }.getOrElse {
            if (it is SecurityException) {
                DeviceControlExecutionResult(DeviceControlAckStatuses.PERMISSION_DENIED, "Modify system settings permission required.")
            } else {
                DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Failed to update display brightness.")
            }
        }
    }

    private fun executeAudioRoute(action: String, modeValue: String?): DeviceControlExecutionResult {
        val audio = appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
            ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Audio service unavailable.")
        val mode = runCatching { audio.mode }.getOrDefault(AudioManager.MODE_NORMAL)
        if (mode != AudioManager.MODE_IN_CALL && mode != AudioManager.MODE_IN_COMMUNICATION) {
            return DeviceControlExecutionResult(
                DeviceControlAckStatuses.UNSUPPORTED,
                "Audio output switching is restricted by Android to active calls."
            )
        }

        val wantSpeaker = when {
            action == DeviceControlActions.SET_MODE && modeValue == DeviceAudioRoutes.SPEAKER -> true
            action == DeviceControlActions.SET_MODE && modeValue == DeviceAudioRoutes.DEFAULT_ROUTE -> false
            action == DeviceControlActions.TOGGLE -> !isCurrentlyOnSpeaker(audio)
            else -> return DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)
        }

        return runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                if (wantSpeaker) {
                    val speakerDev = audio.availableCommunicationDevices
                        .firstOrNull { it.type == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER }
                        ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Built-in speaker unavailable.")
                    val ok = audio.setCommunicationDevice(speakerDev)
                    if (ok) DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                    else DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Could not switch call audio to speaker.")
                } else {
                    audio.clearCommunicationDevice()
                    DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
                }
            } else {
                @Suppress("DEPRECATION")
                audio.isSpeakerphoneOn = wantSpeaker
                DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
            }
        }.getOrElse {
            DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Failed to change call audio route.")
        }
    }

    private fun executeDnd(action: String, boolValue: Boolean?): DeviceControlExecutionResult {
        val nm = appContext.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
            ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Notification service unavailable.")
        if (!isDndAccessGranted()) {
            return DeviceControlExecutionResult(
                DeviceControlAckStatuses.PERMISSION_DENIED,
                "Grant Do Not Disturb access for Nexus in phone Settings."
            )
        }
        val targetOn = when (action) {
            DeviceControlActions.SET_BOOL -> boolValue == true
            DeviceControlActions.TOGGLE -> {
                val filter = nm.currentInterruptionFilter
                val audio = appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
                val isSilent = audio?.ringerMode == AudioManager.RINGER_MODE_SILENT
                if (isSilent) {
                    !explicitDndWhileSilent
                } else {
                    filter == NotificationManager.INTERRUPTION_FILTER_ALL || filter == NotificationManager.INTERRUPTION_FILTER_UNKNOWN
                }
            }
            else -> return DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)
        }
        return runCatching {
            explicitDndWhileSilent = targetOn
            nm.setInterruptionFilter(
                if (targetOn) NotificationManager.INTERRUPTION_FILTER_PRIORITY else NotificationManager.INTERRUPTION_FILTER_ALL
            )
            DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
        }.getOrElse {
            if (it is SecurityException) {
                DeviceControlExecutionResult(DeviceControlAckStatuses.PERMISSION_DENIED, "Do Not Disturb access required.")
            } else {
                DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Failed to toggle Do Not Disturb.")
            }
        }
    }

    private fun executeTorch(action: String, boolValue: Boolean?): DeviceControlExecutionResult {
        val cam = appContext.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
            ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Camera service unavailable.")
        val id = torchCameraId ?: discoverTorchCameraId().also { torchCameraId = it }
            ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Phone has no controllable camera flash.")
        if (!torchAvailable) {
            return DeviceControlExecutionResult(DeviceControlAckStatuses.BUSY, "Flashlight unavailable while camera is in use.")
        }
        val targetOn = when (action) {
            DeviceControlActions.SET_BOOL -> boolValue == true
            DeviceControlActions.TOGGLE -> !torchEnabled
            else -> return DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)
        }
        return try {
            cam.setTorchMode(id, targetOn)
            torchEnabled = targetOn
            DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
        } catch (e: CameraAccessException) {
            when (e.reason) {
                CameraAccessException.CAMERA_IN_USE,
                CameraAccessException.MAX_CAMERAS_IN_USE ->
                    DeviceControlExecutionResult(DeviceControlAckStatuses.BUSY, "Flashlight busy because camera is in use.")
                else ->
                    DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Could not change flashlight state.")
            }
        } catch (_: IllegalArgumentException) {
            DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Flashlight unavailable on this camera.")
        } catch (_: Exception) {
            DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Failed to toggle flashlight.")
        }
    }

    private fun executeRingMode(action: String, modeValue: String?): DeviceControlExecutionResult {
        val audio = appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager
            ?: return DeviceControlExecutionResult(DeviceControlAckStatuses.UNSUPPORTED, "Audio service unavailable.")
        val current = audio.ringerMode
        val dndAccess = isDndAccessGranted()

        val targetInt = when (action) {
            DeviceControlActions.SET_MODE -> when (modeValue) {
                DeviceRingModes.NORMAL -> AudioManager.RINGER_MODE_NORMAL
                DeviceRingModes.VIBRATE -> AudioManager.RINGER_MODE_VIBRATE
                DeviceRingModes.SILENT -> AudioManager.RINGER_MODE_SILENT
                else -> return DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)
            }
            DeviceControlActions.CYCLE_RING -> when (current) {
                AudioManager.RINGER_MODE_NORMAL -> AudioManager.RINGER_MODE_VIBRATE
                AudioManager.RINGER_MODE_VIBRATE -> if (dndAccess) AudioManager.RINGER_MODE_SILENT else AudioManager.RINGER_MODE_NORMAL
                AudioManager.RINGER_MODE_SILENT -> AudioManager.RINGER_MODE_NORMAL
                else -> AudioManager.RINGER_MODE_NORMAL
            }
            else -> return DeviceControlExecutionResult(DeviceControlAckStatuses.INVALID_PARAMETER)
        }

        if ((targetInt == AudioManager.RINGER_MODE_SILENT || current == AudioManager.RINGER_MODE_SILENT) && !dndAccess) {
            return DeviceControlExecutionResult(
                DeviceControlAckStatuses.PERMISSION_DENIED,
                "Grant Do Not Disturb access on phone to enter or exit Silent mode."
            )
        }

        return try {
            if (targetInt != AudioManager.RINGER_MODE_SILENT) {
                explicitDndWhileSilent = false
            }
            audio.ringerMode = targetInt
            DeviceControlExecutionResult(DeviceControlAckStatuses.EXECUTED)
        } catch (_: SecurityException) {
            DeviceControlExecutionResult(
                DeviceControlAckStatuses.PERMISSION_DENIED,
                "Do Not Disturb access required for that ring mode transition."
            )
        } catch (_: Exception) {
            DeviceControlExecutionResult(DeviceControlAckStatuses.FAILED, "Failed to update ring mode.")
        }
    }

    private fun readAudioRouting(audio: AudioManager?): Pair<String, Boolean> {
        if (audio == null) return DeviceAudioRoutes.UNKNOWN to false
        val mode = runCatching { audio.mode }.getOrDefault(AudioManager.MODE_NORMAL)
        val inCall = mode == AudioManager.MODE_IN_CALL || mode == AudioManager.MODE_IN_COMMUNICATION

        if (inCall && Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            val commType = runCatching { audio.communicationDevice?.type }.getOrNull()
            if (commType != null) {
                return mapDeviceType(commType) to true
            }
        } else if (inCall) {
            @Suppress("DEPRECATION")
            if (runCatching { audio.isSpeakerphoneOn }.getOrDefault(false)) {
                return DeviceAudioRoutes.SPEAKER to true
            }
        }

        val outputs = runCatching { audio.getDevices(AudioManager.GET_DEVICES_OUTPUTS) }.getOrNull().orEmpty()
        val hasBluetooth = outputs.any {
            it.type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP ||
                (inCall && it.type == AudioDeviceInfo.TYPE_BLUETOOTH_SCO) ||
                (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                    (it.type == AudioDeviceInfo.TYPE_BLE_HEADSET || it.type == AudioDeviceInfo.TYPE_BLE_SPEAKER || it.type == AudioDeviceInfo.TYPE_BLE_BROADCAST)) ||
                (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P && it.type == AudioDeviceInfo.TYPE_HEARING_AID)
        }
        if (hasBluetooth) return DeviceAudioRoutes.BLUETOOTH to inCall

        val hasUsb = outputs.any {
            it.type == AudioDeviceInfo.TYPE_USB_HEADSET ||
                it.type == AudioDeviceInfo.TYPE_USB_DEVICE ||
                it.type == AudioDeviceInfo.TYPE_USB_ACCESSORY
        }
        if (hasUsb) return DeviceAudioRoutes.USB_AUDIO to inCall

        val hasWired = outputs.any {
            it.type == AudioDeviceInfo.TYPE_WIRED_HEADSET ||
                it.type == AudioDeviceInfo.TYPE_WIRED_HEADPHONES ||
                it.type == AudioDeviceInfo.TYPE_AUX_LINE
        }
        if (hasWired) return DeviceAudioRoutes.WIRED_HEADSET to inCall

        if (inCall && !isCurrentlyOnSpeaker(audio)) {
            return DeviceAudioRoutes.EARPIECE to true
        }
        if (outputs.any { it.type == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER }) {
            return DeviceAudioRoutes.SPEAKER to inCall
        }
        return DeviceAudioRoutes.UNKNOWN to inCall
    }

    private fun isCurrentlyOnSpeaker(audio: AudioManager): Boolean {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            val type = runCatching { audio.communicationDevice?.type }.getOrNull()
            if (type == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER) return true
        }
        @Suppress("DEPRECATION")
        return runCatching { audio.isSpeakerphoneOn }.getOrDefault(false)
    }

    private fun mapDeviceType(type: Int): String = when {
        type == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> DeviceAudioRoutes.SPEAKER
        type == AudioDeviceInfo.TYPE_BUILTIN_EARPIECE -> DeviceAudioRoutes.EARPIECE
        type == AudioDeviceInfo.TYPE_WIRED_HEADSET ||
            type == AudioDeviceInfo.TYPE_WIRED_HEADPHONES ||
            type == AudioDeviceInfo.TYPE_AUX_LINE -> DeviceAudioRoutes.WIRED_HEADSET
        type == AudioDeviceInfo.TYPE_USB_HEADSET ||
            type == AudioDeviceInfo.TYPE_USB_DEVICE ||
            type == AudioDeviceInfo.TYPE_USB_ACCESSORY -> DeviceAudioRoutes.USB_AUDIO
        type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP ||
            type == AudioDeviceInfo.TYPE_BLUETOOTH_SCO ||
            (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                (type == AudioDeviceInfo.TYPE_BLE_HEADSET || type == AudioDeviceInfo.TYPE_BLE_SPEAKER || type == AudioDeviceInfo.TYPE_BLE_BROADCAST)) ||
            (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P && type == AudioDeviceInfo.TYPE_HEARING_AID) -> DeviceAudioRoutes.BLUETOOTH
        else -> DeviceAudioRoutes.UNKNOWN
    }

    private fun discoverTorchCameraId(): String? {
        val cam = appContext.getSystemService(Context.CAMERA_SERVICE) as? CameraManager ?: return null
        val ids = runCatching { cam.cameraIdList }.getOrNull() ?: return null
        var fallbackId: String? = null
        for (id in ids) {
            val chars = runCatching { cam.getCameraCharacteristics(id) }.getOrNull() ?: continue
            val hasFlash = chars.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true
            if (!hasFlash) continue
            val facing = chars.get(CameraCharacteristics.LENS_FACING)
            if (facing == CameraCharacteristics.LENS_FACING_BACK) {
                return id
            }
            if (fallbackId == null) fallbackId = id
        }
        return fallbackId
    }

    private fun registerSystemBroadcastsLocked() {
        val rx = object : BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                if (observing) onUpdatedCallback?.invoke()
            }
        }
        val filter = IntentFilter().apply {
            addAction(ACTION_VOLUME_CHANGED)
            addAction(ACTION_STREAM_MUTE_CHANGED)
            addAction(AudioManager.RINGER_MODE_CHANGED_ACTION)
            addAction(NotificationManager.ACTION_INTERRUPTION_FILTER_CHANGED)
            addAction(AudioManager.ACTION_HEADSET_PLUG)
            addAction(AudioManager.ACTION_AUDIO_BECOMING_NOISY)
        }
        runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                appContext.registerReceiver(rx, filter, Context.RECEIVER_NOT_EXPORTED)
            } else {
                @Suppress("UnspecifiedRegisterReceiverFlag")
                appContext.registerReceiver(rx, filter)
            }
            broadcastReceiver = rx
        }
    }

    private fun registerSettingsObserverLocked() {
        val brightnessUri = Settings.System.getUriFor(Settings.System.SCREEN_BRIGHTNESS)
        val modeUri = Settings.System.getUriFor(Settings.System.SCREEN_BRIGHTNESS_MODE)
        val obs = object : ContentObserver(osHandler) {
            override fun onChange(selfChange: Boolean, uri: Uri?) {
                if (!observing) return
                if (uri == null || uri == brightnessUri || uri == modeUri) {
                    onUpdatedCallback?.invoke()
                }
            }
        }
        runCatching {
            appContext.contentResolver.registerContentObserver(brightnessUri, false, obs)
            appContext.contentResolver.registerContentObserver(modeUri, false, obs)
            settingsObserver = obs
        }
    }

    private fun registerAudioCallbacksLocked() {
        val audio = appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return
        val devCb = object : AudioDeviceCallback() {
            override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>?) {
                if (observing) onUpdatedCallback?.invoke()
            }
            override fun onAudioDevicesRemoved(removedDevices: Array<out AudioDeviceInfo>?) {
                if (observing) onUpdatedCallback?.invoke()
            }
        }
        runCatching {
            audio.registerAudioDeviceCallback(devCb, osHandler)
            audioDeviceCallback = devCb
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            val modeCb = AudioManager.OnModeChangedListener { _ ->
                if (observing) onUpdatedCallback?.invoke()
            }
            runCatching {
                audio.addOnModeChangedListener({ r -> osHandler.post(r) }, modeCb)
                modeChangedListener = modeCb
            }
        }
    }

    private fun registerTorchCallbackLocked() {
        val cam = appContext.getSystemService(Context.CAMERA_SERVICE) as? CameraManager ?: return
        val cb = object : CameraManager.TorchCallback() {
            override fun onTorchModeChanged(cameraId: String, enabled: Boolean) {
                if (torchCameraId == cameraId) {
                    torchAvailable = true
                    torchEnabled = enabled
                    if (observing) onUpdatedCallback?.invoke()
                }
            }

            override fun onTorchModeUnavailable(cameraId: String) {
                if (torchCameraId == cameraId) {
                    torchAvailable = false
                    torchEnabled = false
                    if (observing) onUpdatedCallback?.invoke()
                }
            }
        }
        runCatching {
            cam.registerTorchCallback(cb, osHandler)
            torchCallback = cb
        }
    }
}
