package com.nexus.android.webcam

import android.annotation.SuppressLint
import android.content.Context
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.params.OutputConfiguration
import android.hardware.camera2.params.SessionConfiguration
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.util.Range
import android.view.Surface
import java.util.concurrent.Executor

/**
 * Single-session Camera2 capture engine running strictly off the main UI thread.
 * Rejects stale callbacks using generation tokens so rapid switching or stopping
 * cannot leak devices or overwrite active sessions.
 */
class WebcamCaptureEngine(
    private val context: Context,
    private val onSessionReady: (Long) -> Unit,
    private val onCameraError: (Long, String) -> Unit,
    private val onCameraDisconnected: (Long) -> Unit
) {
    private var thread: HandlerThread? = null
    private var handler: Handler? = null
    private var cameraDevice: CameraDevice? = null
    private var captureSession: CameraCaptureSession? = null
    private var activeCameraInfo: CameraCapabilityInfo? = null
    private var activeEncoderSurface: Surface? = null
    private var activePreviewSurface: Surface? = null
    private var activeTargets: List<Surface> = emptyList()
    private var activeFpsRange: FpsRangeInfo? = null
    @Volatile
    private var currentZoomRatio: Float = 1f
    @Volatile
    private var currentFlashEnabled: Boolean = false
    @Volatile
    private var activeGeneration: Long = 0
    @Volatile
    private var captureSessionSeq: Long = 0

    /**
     * Safely attaches or detaches a preview Surface on an ALREADY running CameraCaptureSession
     * without stopping MediaCodec, advancing stream generation, or restarting the network stream.
     * Fixes black previews when TextureView becomes available after camera open (e.g. Windows-initiated start).
     */
    fun attachPreviewSurfaceToActiveSession(previewSurface: Surface?) {
        val validPreview = previewSurface?.takeIf { it.isValid }
        if (activePreviewSurface === validPreview) return
        activePreviewSurface = validPreview

        val device = cameraDevice ?: return
        val encSurface = activeEncoderSurface?.takeIf { it.isValid } ?: return
        val cam = activeCameraInfo ?: return
        val camHandler = handler ?: return
        val gen = activeGeneration
        if (gen == 0L) return

        val targets = buildList {
            add(encSurface)
            if (validPreview != null) add(validPreview)
        }
        camHandler.post {
            if (activeGeneration != gen || cameraDevice !== device) return@post
            runCatching { captureSession?.stopRepeating() }
            runCatching { captureSession?.close() }
            captureSession = null
            createSession(gen, device, cam, targets, activeFpsRange, camHandler)
        }
    }

    fun getSupportedZoomRange(): Pair<Float, Float> {
        val cam = activeCameraInfo ?: return 1f to 1f
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val manager = context.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
            val range = runCatching {
                manager?.getCameraCharacteristics(cam.cameraId)
                    ?.get(android.hardware.camera2.CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE)
            }.getOrNull()
            if (range != null) {
                return range.lower to range.upper
            }
        }
        return 1f to cam.maxDigitalZoom.coerceAtLeast(1f)
    }

    fun applyZoom(requestedZoom: Float): Float {
        val (minZ, maxZ) = getSupportedZoomRange()
        val clamped = requestedZoom.coerceIn(minZ, maxZ)
        currentZoomRatio = clamped
        updateRepeatingRequest()
        return clamped
    }

    fun applyFlash(enabled: Boolean): Boolean {
        val cam = activeCameraInfo ?: return false
        if (!cam.hasFlash) {
            currentFlashEnabled = false
            return false
        }
        currentFlashEnabled = enabled
        updateRepeatingRequest()
        return currentFlashEnabled
    }

    fun triggerAutofocus(): Boolean {
        val cam = activeCameraInfo ?: return false
        if (!cam.hasAutofocus) return false
        val device = cameraDevice ?: return false
        val session = captureSession ?: return false
        val camHandler = handler ?: return false
        return runCatching {
            val builder = buildBaseRequest(device, cam) ?: return false
            builder.set(CaptureRequest.CONTROL_AF_TRIGGER, CaptureRequest.CONTROL_AF_TRIGGER_START)
            session.capture(builder.build(), null, camHandler)
            updateRepeatingRequest()
            true
        }.getOrDefault(false)
    }

    private fun buildBaseRequest(device: CameraDevice, camera: CameraCapabilityInfo): CaptureRequest.Builder? {
        if (activeTargets.isEmpty()) return null
        return device.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).apply {
            activeTargets.forEach { if (it.isValid) addTarget(it) }
            if (camera.hasAutofocus) {
                set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO)
            }
            // Disable Electronic Image Stabilization (EIS) which applies a hidden ~1.2x-1.4x
            // crop on Qualcomm/Motorola sensors and makes webcam video look zoomed-in.
            set(CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE, CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE_OFF)
            set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO)
            set(CaptureRequest.CONTROL_AWB_MODE, CaptureRequest.CONTROL_AWB_MODE_AUTO)
            activeFpsRange?.let {
                set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, Range(it.minFps, it.maxFps))
            }
            if (camera.hasFlash) {
                set(
                    CaptureRequest.FLASH_MODE,
                    if (currentFlashEnabled) CaptureRequest.FLASH_MODE_TORCH else CaptureRequest.FLASH_MODE_OFF
                )
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                set(CaptureRequest.CONTROL_ZOOM_RATIO, currentZoomRatio)
            }
        }
    }

    private fun updateRepeatingRequest() {
        val device = cameraDevice ?: return
        val session = captureSession ?: return
        val cam = activeCameraInfo ?: return
        val camHandler = handler ?: return
        runCatching {
            val builder = buildBaseRequest(device, cam) ?: return
            session.setRepeatingRequest(builder.build(), null, camHandler)
        }
    }

    fun getOrCreateHandler(): Handler {
        val existing = handler
        if (existing != null && thread?.isAlive == true) return existing
        val ht = HandlerThread("NexusWebcamCamera").apply { start() }
        val h = Handler(ht.looper)
        thread = ht
        handler = h
        return h
    }

    @SuppressLint("MissingPermission")
    fun openAndStart(
        generation: Long,
        camera: CameraCapabilityInfo,
        config: WebcamVideoConfig,
        encoderSurface: Surface,
        previewSurface: Surface?
    ) {
        activeGeneration = generation
        activeCameraInfo = camera
        activeEncoderSurface = encoderSurface
        activePreviewSurface = previewSurface?.takeIf { it.isValid }
        val camHandler = getOrCreateHandler()
        val manager = context.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
        if (manager == null) {
            onCameraError(generation, "Camera service is unavailable on this device.")
            return
        }

        val targets = buildList {
            add(encoderSurface)
            val curPreview = activePreviewSurface?.takeIf { it.isValid }
            if (curPreview != null) {
                add(curPreview)
            }
        }

        val candidateFpsRanges = camera.supportedFpsRanges.filter { it.maxFps >= config.fps }
        val steadyFpsRanges = candidateFpsRanges.filter { it.minFps >= minOf(20, config.fps) }
        val bestFpsRange = (steadyFpsRanges.ifEmpty { candidateFpsRanges })
            .minByOrNull { (it.maxFps - config.fps) * 2 + (config.fps - it.minFps).coerceAtLeast(0) }

        try {
            manager.openCamera(
                camera.cameraId,
                object : CameraDevice.StateCallback() {
                    override fun onOpened(device: CameraDevice) {
                        if (activeGeneration != generation) {
                            device.close()
                            return
                        }
                        cameraDevice = device
                        // Always read the LATEST activePreviewSurface at onOpened time (fixes race when
                        // TextureView attaches while openCamera() is still in flight!).
                        val liveTargets = buildList {
                            add(encoderSurface)
                            activePreviewSurface?.takeIf { it.isValid }?.let { add(it) }
                        }
                        createSession(generation, device, camera, liveTargets, bestFpsRange, camHandler)
                    }

                    override fun onDisconnected(device: CameraDevice) {
                        device.close()
                        if (activeGeneration == generation) {
                            cameraDevice = null
                            captureSession = null
                            onCameraDisconnected(generation)
                        }
                    }

                    override fun onError(device: CameraDevice, error: Int) {
                        device.close()
                        if (activeGeneration == generation) {
                            cameraDevice = null
                            captureSession = null
                            onCameraError(generation, "Camera error code $error.")
                        }
                    }
                },
                camHandler
            )
        } catch (se: SecurityException) {
            onCameraError(generation, "Camera permission is required to start the webcam.")
        } catch (e: Exception) {
            onCameraError(generation, "Failed to open camera: ${e.message ?: e::class.java.simpleName}")
        }
    }

    private fun createSession(
        generation: Long,
        device: CameraDevice,
        camera: CameraCapabilityInfo,
        targets: List<Surface>,
        fpsRange: FpsRangeInfo?,
        camHandler: Handler
    ) {
        val mySeq = ++captureSessionSeq
        val stateCallback = object : CameraCaptureSession.StateCallback() {
            override fun onConfigured(session: CameraCaptureSession) {
                if (activeGeneration != generation || captureSessionSeq != mySeq) {
                    runCatching { session.close() }
                    return
                }
                captureSession = session
                activeCameraInfo = camera
                activeTargets = targets
                activeFpsRange = fpsRange
                currentFlashEnabled = false
                try {
                    val requestBuilder = buildBaseRequest(device, camera)
                        ?: throw IllegalStateException("No valid capture targets.")
                    session.setRepeatingRequest(requestBuilder.build(), null, camHandler)
                    onSessionReady(generation)

                    // If a preview Surface attached while createSession() was in flight,
                    // immediately reconfigure to include it so local preview is never black.
                    val latestPreview = activePreviewSurface?.takeIf { it.isValid }
                    val encSurface = activeEncoderSurface?.takeIf { it.isValid }
                    if (latestPreview != null && encSurface != null && !targets.contains(latestPreview)) {
                        attachPreviewSurfaceToActiveSession(latestPreview)
                    }
                } catch (e: Exception) {
                    if (activeGeneration != generation || captureSessionSeq != mySeq) {
                        runCatching { session.close() }
                        return
                    }
                    onCameraError(generation, "Failed to start capture request: ${e.message ?: e::class.java.simpleName}")
                }
            }

            override fun onConfigureFailed(session: CameraCaptureSession) {
                if (activeGeneration == generation && captureSessionSeq == mySeq) {
                    onCameraError(generation, "Camera capture session configuration failed.")
                } else {
                    runCatching { session.close() }
                }
            }
        }

        val validTargets = targets.filter { it.isValid }
        if (validTargets.isEmpty()) {
            onCameraError(generation, "No valid camera output surface available.")
            return
        }
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                val outputs = validTargets.map { OutputConfiguration(it) }
                val executor = Executor { command -> camHandler.post(command) }
                val sessionConfig = SessionConfiguration(
                    SessionConfiguration.SESSION_REGULAR,
                    outputs,
                    executor,
                    stateCallback
                )
                device.createCaptureSession(sessionConfig)
            } else {
                @Suppress("DEPRECATION")
                device.createCaptureSession(validTargets, stateCallback, camHandler)
            }
        } catch (e: Exception) {
            val encOnly = activeEncoderSurface?.takeIf { it.isValid }
            val msg = e.message.orEmpty()
            val canRetryEncoderOnly = encOnly != null &&
                validTargets.size > 1 &&
                validTargets.contains(encOnly) &&
                (msg.contains("Broken pipe", ignoreCase = true) ||
                    msg.contains("CAMERA_ERROR", ignoreCase = true) ||
                    msg.contains("Error configuring streams", ignoreCase = true))
            if (canRetryEncoderOnly) {
                android.util.Log.w("Nexus", "[Webcam] Preview surface broke stream config ($msg); retrying encoder-only.")
                activePreviewSurface = null
                createSession(generation, device, camera, listOf(encOnly), fpsRange, camHandler)
                return
            }
            onCameraError(generation, "Failed to create capture session: ${e.message ?: e::class.java.simpleName}")
        }
    }

    /**
     * Fast preset/resolution reconfiguration on an ALREADY-OPEN CameraDevice (avoids closing &
     * reopening camera hardware when switching 480p <-> 720p <-> 1080p on the same lens).
     * Returns true if fast reconfigure was scheduled; false if full openAndStart() is required.
     */
    fun reconfigureOutputs(
        generation: Long,
        camera: CameraCapabilityInfo,
        config: WebcamVideoConfig,
        encoderSurface: Surface,
        previewSurface: Surface?
    ): Boolean {
        val device = cameraDevice ?: return false
        if (activeCameraInfo?.cameraId != camera.cameraId) return false
        val camHandler = getOrCreateHandler()

        activeGeneration = generation
        activeCameraInfo = camera
        activeEncoderSurface = encoderSurface
        activePreviewSurface = previewSurface?.takeIf { it.isValid }

        val candidateFpsRanges = camera.supportedFpsRanges.filter { it.maxFps >= config.fps }
        val steadyFpsRanges = candidateFpsRanges.filter { it.minFps >= minOf(20, config.fps) }
        val bestFpsRange = (steadyFpsRanges.ifEmpty { candidateFpsRanges })
            .minByOrNull { (it.maxFps - config.fps) * 2 + (config.fps - it.minFps).coerceAtLeast(0) }

        val targets = buildList {
            add(encoderSurface)
            activePreviewSurface?.takeIf { it.isValid }?.let { add(it) }
        }
        camHandler.post {
            if (activeGeneration != generation || cameraDevice !== device) return@post
            runCatching { captureSession?.stopRepeating() }
            runCatching { captureSession?.close() }
            captureSession = null
            createSession(generation, device, camera, targets, bestFpsRange, camHandler)
        }
        return true
    }

    fun closeSessionAndDevice() {
        activeGeneration = 0
        currentFlashEnabled = false
        currentZoomRatio = 1f
        activeTargets = emptyList()
        activeEncoderSurface = null
        activePreviewSurface = null
        runCatching { captureSession?.stopRepeating() }
        runCatching { captureSession?.abortCaptures() }
        runCatching { captureSession?.close() }
        captureSession = null
        runCatching { cameraDevice?.close() }
        cameraDevice = null
    }

    fun release() {
        closeSessionAndDevice()
        thread?.quitSafely()
        thread = null
        handler = null
    }
}
