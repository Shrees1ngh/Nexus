package com.nexus.android.webcam

import android.content.Context
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build

object WebcamCapabilityDiscovery {
    private const val AVC_MIME = MediaFormat.MIMETYPE_VIDEO_AVC

    fun discoverCameras(context: Context): List<CameraCapabilityInfo> {
        val manager = context.getSystemService(Context.CAMERA_SERVICE) as? CameraManager ?: return emptyList()
        val result = mutableListOf<CameraCapabilityInfo>()

        for (id in manager.cameraIdList) {
            val chars = runCatching { manager.getCameraCharacteristics(id) }.getOrNull() ?: continue
            val lensFacing = chars.get(CameraCharacteristics.LENS_FACING) ?: continue
            val facing = when (lensFacing) {
                CameraCharacteristics.LENS_FACING_BACK -> CameraFacing.BACK
                CameraCharacteristics.LENS_FACING_FRONT -> CameraFacing.FRONT
                else -> continue
            }

            val streamMap = chars.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: continue
            val sizes = streamMap.getOutputSizes(SurfaceTexture::class.java)
                ?.map { VideoResolution(it.width, it.height) }
                ?.distinct()
                ?.sortedByDescending { it.pixelCount }
                ?: emptyList()

            val fpsRanges = chars.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)
                ?.map { FpsRangeInfo(it.lower, it.upper) }
                ?: emptyList()

            val orientation = chars.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 0
            val hasFlash = chars.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true
            val afModes = chars.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES) ?: IntArray(0)
            val hasAf = afModes.any { it != CameraCharacteristics.CONTROL_AF_MODE_OFF }
            val maxZoom = chars.get(CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM) ?: 1f

            val hwLevel = when (chars.get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL)) {
                CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_3 -> "LEVEL_3"
                CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_FULL -> "FULL"
                CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_LIMITED -> "LIMITED"
                CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_LEGACY -> "LEGACY"
                CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_EXTERNAL -> "EXTERNAL"
                else -> "UNKNOWN"
            }

            result += CameraCapabilityInfo(
                cameraId = id,
                facing = facing,
                supportedResolutions = sizes,
                supportedFpsRanges = fpsRanges,
                sensorOrientationDeg = orientation,
                hasFlash = hasFlash,
                hasAutofocus = hasAf,
                maxDigitalZoom = maxZoom,
                hardwareLevel = hwLevel
            )
        }
        return result
    }

    fun selectBestAvcEncoder(): EncoderCapabilityInfo? {
        val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
        val candidates = mutableListOf<EncoderCapabilityInfo>()

        for (info in list.codecInfos) {
            if (!info.isEncoder) continue
            if (!info.supportedTypes.any { it.equals(AVC_MIME, ignoreCase = true) }) continue

            val caps = runCatching { info.getCapabilitiesForType(AVC_MIME) }.getOrNull() ?: continue
            val videoCaps = caps.videoCapabilities ?: continue
            val supportsSurface = caps.colorFormats.contains(MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            if (!supportsSurface) continue

            val isHardware = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                info.isHardwareAccelerated
            } else {
                !info.name.startsWith("OMX.google.", ignoreCase = true)
            }

            candidates += EncoderCapabilityInfo(
                codecName = info.name,
                isHardwareAccelerated = isHardware,
                supportsSurfaceInput = true,
                maxWidth = videoCaps.supportedWidths.upper,
                maxHeight = videoCaps.supportedHeights.upper,
                maxFps = videoCaps.supportedFrameRates.upper.toInt().coerceAtLeast(15)
            )
        }

        // Prefer hardware-accelerated encoders first, then highest capability.
        return candidates
            .sortedWith(
                compareByDescending<EncoderCapabilityInfo> { it.isHardwareAccelerated }
                    .thenByDescending { it.maxWidth.toLong() * it.maxHeight.toLong() }
            )
            .firstOrNull()
    }
}
