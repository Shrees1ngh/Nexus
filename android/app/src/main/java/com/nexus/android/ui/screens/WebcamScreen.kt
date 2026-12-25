package com.nexus.android.ui.screens

import android.Manifest
import android.graphics.Matrix
import android.graphics.SurfaceTexture
import android.view.Surface
import android.view.TextureView
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.rounded.Info
import androidx.compose.material.icons.rounded.Lock
import androidx.compose.material.icons.rounded.PlayArrow
import androidx.compose.material.icons.rounded.Search
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.boundsInWindow
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.unit.IntOffset
import kotlin.math.roundToInt
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusTokens
import com.nexus.android.webcam.CameraFacing
import com.nexus.android.webcam.WebcamCaptureState
import com.nexus.android.webcam.WebcamOrientation
import com.nexus.android.webcam.WebcamPreset
import com.nexus.android.webcam.WebcamSessionController
import com.nexus.android.webcam.WebcamStreamStatus
import kotlinx.coroutines.delay
import java.util.Locale

/**
 * Preview-only composable rendered exclusively inside Android Picture-in-Picture mode.
 * Zero chrome, zero buttons, zero settings cards.
 */
@Composable
fun WebcamPipPreview() {
    val context = LocalContext.current
    val controller = remember { WebcamSessionController.getInstance(context) }
    val state by controller.uiState.collectAsStateWithLifecycle()
    val bufW = state.activeConfig?.width ?: 1280
    val bufH = state.activeConfig?.height ?: 720
    var pipSurface by remember { mutableStateOf<Surface?>(null) }

    DisposableEffect(Unit) {
        onDispose {
            pipSurface?.release()
            pipSurface = null
        }
    }

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color(0xFF141617)),
        contentAlignment = Alignment.Center
    ) {
        AndroidView(
            factory = { ctx ->
                TextureView(ctx).apply {
                    surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                        override fun onSurfaceTextureAvailable(st: SurfaceTexture, w: Int, h: Int) {
                            st.setDefaultBufferSize(bufW, bufH)
                            val s = Surface(st)
                            pipSurface?.release()
                            pipSurface = s
                            controller.attachPreviewSurface(s)
                            applyPreviewTransform(this@apply, bufW, bufH, state.activeFacing)
                        }

                        override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, w: Int, h: Int) {
                            st.setDefaultBufferSize(bufW, bufH)
                            applyPreviewTransform(this@apply, bufW, bufH, state.activeFacing)
                        }

                        override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
                            controller.attachPreviewSurface(null)
                            pipSurface?.release()
                            pipSurface = null
                            return true
                        }

                        override fun onSurfaceTextureUpdated(st: SurfaceTexture) = Unit
                    }
                }
            },
            update = { view ->
                view.surfaceTexture?.setDefaultBufferSize(bufW, bufH)
                applyPreviewTransform(view, bufW, bufH, state.activeFacing)
            },
            modifier = Modifier.fillMaxSize()
        )

        if (state.isPaused) {
            Surface(
                shape = RoundedCornerShape(10.dp),
                color = Color(0xCC141617)
            ) {
                Text(
                    text = "PAUSED",
                    color = Color(0xFFD5DA95),
                    style = MaterialTheme.typography.labelLarge,
                    fontWeight = FontWeight.Bold,
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp)
                )
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun WebcamScreen(
    onBack: () -> Unit = {},
    onEnterPip: () -> Unit = {},
    isInPip: Boolean = false
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    val controller = remember { WebcamSessionController.getInstance(context) }
    val state by controller.uiState.collectAsStateWithLifecycle()

    var previewSurface by remember { mutableStateOf<Surface?>(null) }
    var showInfoSheet by remember { mutableStateOf(false) }
    var zoomExpanded by remember { mutableStateOf(false) }
    var focusPulseKey by remember { mutableStateOf(0) }
    var showFocusRing by remember { mutableStateOf(false) }

    // Track exact preview slot coordinates inside the root Box so the single TextureView
    // can stay mounted permanently across PiP enter/exit without ever recreating its Surface.
    var rootOriginY by remember { mutableFloatStateOf(0f) }
    var rootOriginX by remember { mutableFloatStateOf(0f) }
    var slotOffsetX by remember { mutableIntStateOf(0) }
    var slotOffsetY by remember { mutableIntStateOf(0) }
    var slotWidthPx by remember { mutableIntStateOf(0) }
    var slotHeightPx by remember { mutableIntStateOf(0) }
    val density = LocalDensity.current

    LaunchedEffect(focusPulseKey) {
        if (focusPulseKey > 0) {
            showFocusRing = true
            delay(750)
            showFocusRing = false
        }
    }

    val permissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        controller.refreshCapabilities()
        if (granted) {
            if (state.pendingApproval != null) {
                controller.approvePendingStartRequest()
            } else {
                controller.startCapture()
            }
        }
    }

    LaunchedEffect(Unit) {
        controller.refreshCapabilities()
    }

    val isSessionActive = state.captureState == WebcamCaptureState.STARTING ||
        state.captureState == WebcamCaptureState.CAPTURING ||
        state.captureState == WebcamCaptureState.RECONFIGURING ||
        state.isPaused

    val activity = context as? com.nexus.android.MainActivity
    LaunchedEffect(isSessionActive, state.isPaused) {
        activity?.setOnWebcamScreen(true)
    }
    DisposableEffect(Unit) {
        activity?.setOnWebcamScreen(true)
        onDispose {
            activity?.setOnWebcamScreen(false)
            controller.attachPreviewSurface(null)
            previewSurface?.release()
            previewSurface = null
        }
    }

    BackHandler(enabled = isSessionActive) {
        onEnterPip()
    }

    val isLive = state.streamStatus == WebcamStreamStatus.STREAMING && !state.isPaused
    val statusDotColor = when {
        isLive -> Color(0xFF25D366)
        state.streamStatus == WebcamStreamStatus.ERROR -> Color(0xFFE5534B)
        else -> Color(0xFFF5C542)
    }

    val statusText = when {
        state.isPaused -> "PAUSED"
        isLive -> "LIVE"
        state.streamStatus == WebcamStreamStatus.CONNECTING -> "CONNECTING"
        state.streamStatus == WebcamStreamStatus.RECONNECTING -> "RECONNECTING"
        state.streamStatus == WebcamStreamStatus.ERROR -> "ERROR"
        else -> "READY"
    }

    val canAdjustZoom = isSessionActive && !state.isPaused && state.maxZoom > state.minZoom + 0.05f
    val canToggleFlash = isSessionActive && !state.isPaused && state.flashSupported
    val bufW = state.activeConfig?.width ?: 1280
    val bufH = state.activeConfig?.height ?: 720

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(if (isInPip) Color(0xFF141617) else Color.Transparent)
            .onGloballyPositioned { coords ->
                val p = coords.positionInRoot()
                rootOriginX = p.x
                rootOriginY = p.y
            }
    ) {
        if (!isInPip) {
            Column(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(horizontal = 14.dp, vertical = 8.dp),
                verticalArrangement = Arrangement.SpaceBetween
            ) {
                // ─── TOP COMPACT ICON HEADER ───────────────────────────────────────
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Surface(
                        onClick = onBack,
                        shape = CircleShape,
                        color = semantic.cardBackground,
                        border = BorderStroke(1.dp, semantic.cardBorder),
                        modifier = Modifier
                            .size(42.dp)
                            .semantics { contentDescription = "Back" }
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Icon(
                                imageVector = Icons.AutoMirrored.Rounded.ArrowBack,
                                contentDescription = null,
                                tint = semantic.textPrimary,
                                modifier = Modifier.size(20.dp)
                            )
                        }
                    }

                    Column(horizontalAlignment = Alignment.CenterHorizontally) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            Box(
                                modifier = Modifier
                                    .size(7.dp)
                                    .clip(CircleShape)
                                    .background(statusDotColor)
                            )
                            Text(
                                text = state.connectedPcName ?: "No PC",
                                style = MaterialTheme.typography.titleMedium,
                                color = semantic.textPrimary,
                                fontWeight = FontWeight.SemiBold,
                                maxLines = 1
                            )
                        }
                        Text(
                            text = "Webcam",
                            style = MaterialTheme.typography.labelSmall,
                            color = semantic.textSecondary
                        )
                    }

                    Surface(
                        onClick = { showInfoSheet = true },
                        shape = CircleShape,
                        color = semantic.cardBackground,
                        border = BorderStroke(1.dp, if (showInfoSheet) semantic.accent else semantic.cardBorder),
                        modifier = Modifier
                            .size(42.dp)
                            .semantics { contentDescription = "Info and settings" }
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Icon(
                                imageVector = Icons.Rounded.Info,
                                contentDescription = null,
                                tint = if (showInfoSheet) semantic.accent else semantic.textPrimary,
                                modifier = Modifier.size(20.dp)
                            )
                        }
                    }
                }

                // ─── SCROLLABLE MIDDLE: PREVIEW SLOT + INTERACTIVE ICON CARDS ──────
                Column(
                    modifier = Modifier
                        .weight(1f)
                        .fillMaxWidth()
                        .verticalScroll(rememberScrollState()),
                    verticalArrangement = Arrangement.spacedBy(16.dp)
                ) {
                    Spacer(Modifier.height(2.dp))

                    // Windows-initiated consent card (kept compact & clear)
                    state.pendingApproval?.let { req ->
                        Surface(
                            shape = RoundedCornerShape(20.dp),
                            color = semantic.cardBackground,
                            border = BorderStroke(1.5.dp, semantic.accent),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Column(
                                modifier = Modifier.padding(16.dp),
                                verticalArrangement = Arrangement.spacedBy(12.dp)
                            ) {
                                Text(
                                    text = "${req.pcName} wants camera access",
                                    style = MaterialTheme.typography.titleSmall,
                                    color = semantic.textPrimary,
                                    fontWeight = FontWeight.SemiBold
                                )
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    Button(
                                        onClick = {
                                            if (!state.hasCameraPermission) {
                                                permissionLauncher.launch(Manifest.permission.CAMERA)
                                            } else {
                                                controller.approvePendingStartRequest()
                                            }
                                        },
                                        shape = CircleShape,
                                        colors = ButtonDefaults.buttonColors(
                                            containerColor = semantic.accent,
                                            contentColor = MaterialTheme.colorScheme.onPrimary
                                        ),
                                        modifier = Modifier
                                            .weight(1f)
                                            .height(44.dp)
                                    ) {
                                        Text("Allow", fontWeight = FontWeight.SemiBold)
                                    }
                                    OutlinedButton(
                                        onClick = { controller.declineStartRequest(req.requestId) },
                                        shape = CircleShape,
                                        border = BorderStroke(1.dp, semantic.cardBorder),
                                        modifier = Modifier
                                            .weight(1f)
                                            .height(44.dp)
                                    ) {
                                        Text("Decline", color = semantic.textPrimary)
                                    }
                                }
                            }
                        }
                    }

                    // Measured 16:9 placeholder slot (the single TextureView overlays this exact rect)
                    Box(
                        modifier = Modifier
                            .fillMaxWidth()
                            .aspectRatio(16f / 9f)
                            .onGloballyPositioned { coords ->
                                val pos = coords.positionInRoot()
                                slotOffsetX = (pos.x - rootOriginX).roundToInt()
                                slotOffsetY = (pos.y - rootOriginY).roundToInt()
                                slotWidthPx = coords.size.width
                                slotHeightPx = coords.size.height
                                val b = coords.boundsInWindow()
                                if (b.width > 0f && b.height > 0f) {
                                    activity?.updatePreviewSourceRect(
                                        android.graphics.Rect(
                                            b.left.roundToInt(),
                                            b.top.roundToInt(),
                                            b.right.roundToInt(),
                                            b.bottom.roundToInt()
                                        )
                                    )
                                }
                            }
                    )

            // Compact error pill if needed
            state.errorMessage?.let { err ->
                Surface(
                    shape = RoundedCornerShape(14.dp),
                    color = semantic.cardBackground,
                    border = BorderStroke(1.dp, MaterialTheme.colorScheme.error),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Text(
                        text = err,
                        color = MaterialTheme.colorScheme.error,
                        style = MaterialTheme.typography.bodySmall,
                        modifier = Modifier.padding(horizontal = 14.dp, vertical = 10.dp)
                    )
                }
            }

            // ─── INTERACTIVE ZOOM CARD ─────────────────────────────────────
            Surface(
                shape = RoundedCornerShape(22.dp),
                color = semantic.cardBackground,
                border = BorderStroke(
                    width = 1.dp,
                    color = if (zoomExpanded && canAdjustZoom) semantic.accent else semantic.cardBorder
                ),
                modifier = Modifier
                    .fillMaxWidth()
                    .clickable(enabled = canAdjustZoom) { zoomExpanded = !zoomExpanded }
            ) {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .alpha(if (canAdjustZoom) 1f else 0.45f)
                        .padding(horizontal = 20.dp, vertical = 18.dp),
                    horizontalAlignment = Alignment.CenterHorizontally
                ) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.Center,
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(40.dp)
                    ) {
                        Icon(
                            imageVector = Icons.Rounded.Search,
                            contentDescription = null,
                            tint = if (zoomExpanded || state.zoom > 1.05f) semantic.accent else semantic.textPrimary,
                            modifier = Modifier.size(24.dp)
                        )
                        Spacer(Modifier.width(12.dp))
                        Text(
                            text = "Zoom",
                            style = MaterialTheme.typography.titleMedium,
                            color = semantic.textPrimary,
                            fontWeight = FontWeight.Medium
                        )
                        if (isSessionActive) {
                            Spacer(Modifier.width(12.dp))
                            Surface(
                                shape = CircleShape,
                                color = if (state.zoom > 1.05f) semantic.accent.copy(alpha = 0.18f) else semantic.secondarySurface
                            ) {
                                Text(
                                    text = String.format(Locale.US, "%.1f×", state.zoom),
                                    color = if (state.zoom > 1.05f) semantic.accent else semantic.textSecondary,
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.SemiBold,
                                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp)
                                )
                            }
                        }
                    }

                    AnimatedVisibility(
                        visible = zoomExpanded && canAdjustZoom,
                        enter = expandVertically() + fadeIn(),
                        exit = shrinkVertically() + fadeOut()
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(top = 10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            Slider(
                                value = state.zoom.coerceIn(state.minZoom, state.maxZoom),
                                onValueChange = { controller.setZoomFromLocal(it) },
                                valueRange = state.minZoom..state.maxZoom.coerceAtLeast(state.minZoom + 0.1f),
                                colors = SliderDefaults.colors(
                                    thumbColor = semantic.accent,
                                    activeTrackColor = semantic.accent,
                                    inactiveTrackColor = semantic.cardBorder
                                ),
                                modifier = Modifier.weight(1f)
                            )
                            Surface(
                                onClick = { controller.setZoomFromLocal(1f) },
                                shape = CircleShape,
                                color = semantic.secondarySurface,
                                border = BorderStroke(1.dp, semantic.cardBorder)
                            ) {
                                Text(
                                    text = "1×",
                                    color = semantic.textPrimary,
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.SemiBold,
                                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp)
                                )
                            }
                        }
                    }
                }
            }

            // ─── INTERACTIVE STUDIO LIGHT / FLASH CARD ─────────────────────
            Surface(
                shape = RoundedCornerShape(22.dp),
                color = if (state.flashEnabled && canToggleFlash) {
                    semantic.accent.copy(alpha = 0.14f)
                } else {
                    semantic.cardBackground
                },
                border = BorderStroke(
                    width = 1.dp,
                    color = if (state.flashEnabled && canToggleFlash) semantic.accent else semantic.cardBorder
                ),
                modifier = Modifier
                    .fillMaxWidth()
                    .clickable(enabled = canToggleFlash) { controller.toggleFlashFromLocal() }
            ) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .alpha(if (canToggleFlash) 1f else 0.45f)
                        .padding(horizontal = 20.dp, vertical = 22.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.Center
                ) {
                    BulbIcon(
                        color = if (state.flashEnabled && canToggleFlash) semantic.accent else semantic.textPrimary,
                        glowing = state.flashEnabled && canToggleFlash,
                        modifier = Modifier.size(25.dp)
                    )
                    Spacer(Modifier.width(12.dp))
                    Text(
                        text = "Light",
                        style = MaterialTheme.typography.titleMedium,
                        color = if (state.flashEnabled && canToggleFlash) semantic.accent else semantic.textPrimary,
                        fontWeight = FontWeight.Medium
                    )
                    Spacer(Modifier.width(10.dp))
                    Text(
                        text = if (state.flashEnabled && canToggleFlash) "ON" else "OFF",
                        style = MaterialTheme.typography.labelSmall,
                        color = if (state.flashEnabled && canToggleFlash) semantic.accent else semantic.textSecondary,
                        fontWeight = FontWeight.SemiBold
                    )
                }
            }

            // ─── COMPACT QUALITY STRIP ─────────────────────────────────────
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                WebcamPreset.entries.forEach { preset ->
                    val selected = state.selectedPreset == preset
                    Surface(
                        onClick = { controller.selectPreset(preset) },
                        shape = CircleShape,
                        color = if (selected) semantic.accent.copy(alpha = 0.16f) else semantic.cardBackground,
                        border = BorderStroke(1.dp, if (selected) semantic.accent else semantic.cardBorder),
                        modifier = Modifier
                            .weight(1f)
                            .height(44.dp)
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Text(
                                text = preset.shortLabel(),
                                color = if (selected) semantic.accent else semantic.textPrimary,
                                style = MaterialTheme.typography.labelLarge,
                                fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Medium,
                                maxLines = 1
                            )
                        }
                    }
                }
            }

            Spacer(Modifier.height(4.dp))
        }

        // ─── BOTTOM CIRCULAR ICON DOCK (raised into thumb zone) ────────────
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .navigationBarsPadding()
                .padding(top = 12.dp, bottom = 52.dp),
            horizontalArrangement = Arrangement.spacedBy(24.dp, Alignment.CenterHorizontally),
            verticalAlignment = Alignment.CenterVertically
        ) {
            // Switch front/rear camera
            val canSwitch = state.availableCameras.size > 1 && !state.isPaused
            Surface(
                onClick = { controller.switchCamera() },
                enabled = canSwitch,
                shape = CircleShape,
                color = semantic.cardBackground,
                border = BorderStroke(1.dp, semantic.cardBorder),
                modifier = Modifier
                    .size(54.dp)
                    .semantics { contentDescription = "Switch front or rear camera" }
            ) {
                Box(
                    contentAlignment = Alignment.Center,
                    modifier = Modifier.alpha(if (canSwitch) 1f else 0.4f)
                ) {
                    FlipCameraIcon(
                        color = semantic.textPrimary,
                        modifier = Modifier.size(26.dp)
                    )
                }
            }

            // Primary Start / Stop camera circle button
            Surface(
                onClick = {
                    if (isSessionActive) {
                        controller.stopCapture()
                    } else if (!state.hasCameraPermission) {
                        permissionLauncher.launch(Manifest.permission.CAMERA)
                    } else {
                        controller.startCapture()
                    }
                },
                shape = CircleShape,
                color = if (isSessionActive) Color(0xFFE5534B) else Color(0xFF25D366),
                modifier = Modifier
                    .size(68.dp)
                    .semantics {
                        contentDescription = if (isSessionActive) "Stop webcam" else "Start webcam"
                    }
            ) {
                Box(contentAlignment = Alignment.Center) {
                    VideoCameraIcon(
                        color = Color.White,
                        slashed = isSessionActive,
                        modifier = Modifier.size(30.dp)
                    )
                }
            }

            // Pause / Resume circle button
            Surface(
                onClick = { controller.togglePauseFromLocal() },
                enabled = isSessionActive,
                shape = CircleShape,
                color = if (state.isPaused) semantic.accent.copy(alpha = 0.2f) else semantic.cardBackground,
                border = BorderStroke(1.dp, if (state.isPaused) semantic.accent else semantic.cardBorder),
                modifier = Modifier
                    .size(54.dp)
                    .semantics { contentDescription = if (state.isPaused) "Resume" else "Pause" }
            ) {
                Box(
                    contentAlignment = Alignment.Center,
                    modifier = Modifier.alpha(if (isSessionActive) 1f else 0.4f)
                ) {
                    if (state.isPaused) {
                        Icon(
                            imageVector = Icons.Rounded.PlayArrow,
                            contentDescription = null,
                            tint = semantic.accent,
                            modifier = Modifier.size(26.dp)
                        )
                    } else {
                        PauseBarsIcon(
                            color = semantic.textPrimary,
                            modifier = Modifier.size(20.dp)
                        )
                    }
                }
            }
        }
            }
        }

        // ─── SINGLE PERSISTENT CAMERA PREVIEW SURFACE ──────────────────────
        // Kept at one fixed Compose call site inside the root Box so entering/exiting
        // Picture-in-Picture NEVER destroys the TextureView or reconfigures Camera2.
        val previewModifier = if (isInPip) {
            Modifier.fillMaxSize()
        } else {
            val wDp = with(density) { slotWidthPx.toDp() }
            val hDp = with(density) { slotHeightPx.toDp() }
            Modifier
                .offset { IntOffset(slotOffsetX, slotOffsetY) }
                .then(
                    if (slotWidthPx > 0 && slotHeightPx > 0) {
                        Modifier.width(wDp).height(hDp)
                    } else {
                        Modifier.fillMaxWidth().padding(horizontal = 14.dp).aspectRatio(16f / 9f)
                    }
                )
        }
        val cornerRadius = if (isInPip) 0.dp else 22.dp

        Surface(
            shape = RoundedCornerShape(cornerRadius),
            color = Color(0xFF141617),
            border = if (isInPip) null else BorderStroke(
                width = 1.dp,
                color = if (isLive) semantic.accent.copy(alpha = 0.45f) else semantic.cardBorder
            ),
            modifier = previewModifier
        ) {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .clip(RoundedCornerShape(cornerRadius))
                    .background(Color(0xFF141617))
                    .pointerInput(isSessionActive, state.isPaused, isInPip) {
                        detectTapGestures {
                            if (!isInPip && isSessionActive && !state.isPaused) {
                                controller.triggerFocusFromLocal()
                                focusPulseKey++
                            }
                        }
                    },
                contentAlignment = Alignment.Center
            ) {
                AndroidView(
                    factory = { ctx ->
                        TextureView(ctx).apply {
                            surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                                override fun onSurfaceTextureAvailable(st: SurfaceTexture, w: Int, h: Int) {
                                    st.setDefaultBufferSize(bufW, bufH)
                                    val s = Surface(st)
                                    previewSurface?.release()
                                    previewSurface = s
                                    controller.attachPreviewSurface(s)
                                    applyPreviewTransform(this@apply, bufW, bufH, state.activeFacing)
                                }

                                override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, w: Int, h: Int) {
                                    st.setDefaultBufferSize(bufW, bufH)
                                    applyPreviewTransform(this@apply, bufW, bufH, state.activeFacing)
                                }

                                override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
                                    keepScreenOn = false
                                    controller.attachPreviewSurface(null)
                                    previewSurface?.release()
                                    previewSurface = null
                                    return true
                                }

                                override fun onSurfaceTextureUpdated(st: SurfaceTexture) = Unit
                            }
                        }
                    },
                    update = { view ->
                        view.keepScreenOn = isSessionActive && !state.isPaused
                        view.surfaceTexture?.setDefaultBufferSize(bufW, bufH)
                        applyPreviewTransform(view, bufW, bufH, state.activeFacing)
                    },
                    modifier = Modifier.fillMaxSize()
                )

                // Badges & focus feedback hidden in PiP for pure camera-only floating window
                if (!isInPip) {
                    Surface(
                        shape = CircleShape,
                        color = Color(0xBB141617),
                        border = BorderStroke(1.dp, if (isLive) Color(0x9925D366) else Color(0x44FFFFFF)),
                        modifier = Modifier
                            .align(Alignment.TopStart)
                            .padding(12.dp)
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp)
                        ) {
                            Box(
                                modifier = Modifier
                                    .size(7.dp)
                                    .clip(CircleShape)
                                    .background(statusDotColor)
                            )
                            Spacer(Modifier.width(6.dp))
                            Text(
                                text = statusText,
                                color = Color(0xFFF0F1E9),
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.SemiBold,
                                letterSpacing = 0.5.sp
                            )
                        }
                    }

                    if (isSessionActive) {
                        Surface(
                            shape = CircleShape,
                            color = Color(0xBB141617),
                            modifier = Modifier
                                .align(Alignment.TopEnd)
                                .padding(12.dp)
                        ) {
                            Text(
                                text = state.selectedPreset.shortLabel(),
                                color = Color(0xFFD5DA95),
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.SemiBold,
                                modifier = Modifier.padding(horizontal = 9.dp, vertical = 4.dp)
                            )
                        }
                    }

                    androidx.compose.animation.AnimatedVisibility(
                        visible = showFocusRing,
                        enter = fadeIn(tween(120)),
                        exit = fadeOut(tween(300))
                    ) {
                        Box(
                            modifier = Modifier
                                .size(58.dp)
                                .background(Color.Transparent, RoundedCornerShape(12.dp))
                        ) {
                            Canvas(modifier = Modifier.fillMaxSize()) {
                                drawRoundRect(
                                    color = Color(0xFFD5DA95),
                                    cornerRadius = CornerRadius(12f, 12f),
                                    style = Stroke(width = 3f)
                                )
                            }
                        }
                    }

                    if (state.isPaused) {
                        Surface(
                            shape = CircleShape,
                            color = Color(0xCC141617),
                            border = BorderStroke(1.dp, semantic.accent.copy(alpha = 0.6f)),
                            modifier = Modifier.size(64.dp)
                        ) {
                            Box(contentAlignment = Alignment.Center) {
                                PauseBarsIcon(color = semantic.accent, modifier = Modifier.size(26.dp))
                            }
                        }
                    } else if (!isSessionActive) {
                        Surface(
                            shape = CircleShape,
                            color = Color(0xAA232729),
                            border = BorderStroke(1.dp, Color(0x44FFFFFF)),
                            modifier = Modifier.size(68.dp)
                        ) {
                            Box(contentAlignment = Alignment.Center) {
                                VideoCameraIcon(
                                    color = Color(0xFFD5DA95),
                                    slashed = false,
                                    modifier = Modifier.size(30.dp)
                                )
                            }
                        }
                    }
                } else if (state.isPaused) {
                    Surface(
                        shape = RoundedCornerShape(10.dp),
                        color = Color(0xCC141617)
                    ) {
                        Text(
                            text = "PAUSED",
                            color = Color(0xFFD5DA95),
                            style = MaterialTheme.typography.labelLarge,
                            fontWeight = FontWeight.Bold,
                            modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp)
                        )
                    }
                }
            }
        }
    }

    // ─── INFO & PRIVACY BOTTOM SHEET ───────────────────────────────────────
    if (!isInPip && showInfoSheet) {
        val sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)
        ModalBottomSheet(
            onDismissRequest = { showInfoSheet = false },
            sheetState = sheetState,
            containerColor = semantic.cardBackground
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 20.dp)
                    .padding(bottom = 28.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp)
            ) {
                Text(
                    text = "Webcam info",
                    style = MaterialTheme.typography.titleMedium,
                    color = semantic.textPrimary,
                    fontWeight = FontWeight.SemiBold
                )

                // Lock-screen toggle
                Surface(
                    shape = RoundedCornerShape(16.dp),
                    color = semantic.secondarySurface,
                    border = BorderStroke(1.dp, semantic.cardBorder),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 14.dp, vertical = 12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            modifier = Modifier.weight(1f).padding(end = 12.dp)
                        ) {
                            Icon(
                                imageVector = Icons.Rounded.Lock,
                                contentDescription = null,
                                tint = if (state.allowLockedScreenStreaming) semantic.accent else semantic.textSecondary,
                                modifier = Modifier.size(20.dp)
                            )
                            Spacer(Modifier.width(10.dp))
                            Column {
                                Text(
                                    text = "Keep streaming when locked",
                                    style = MaterialTheme.typography.bodyMedium,
                                    color = semantic.textPrimary,
                                    fontWeight = FontWeight.Medium
                                )
                                Text(
                                    text = "Off stops camera on screen lock",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = semantic.textSecondary
                                )
                            }
                        }
                        Switch(
                            checked = state.allowLockedScreenStreaming,
                            onCheckedChange = { controller.setAllowLockedScreenStreaming(it) }
                        )
                    }
                }

                Text(
                    text = "Home or Back enters PiP while live. Swipe Nexus from Recents to stop.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary
                )
            }
        }
    }
}

private fun WebcamPreset.shortLabel(): String = when (this) {
    WebcamPreset.DATA_SAVER -> "480p"
    WebcamPreset.BALANCED -> "720p"
    WebcamPreset.HIGH_QUALITY -> "1080p"
}

@Composable
private fun VideoCameraIcon(
    color: Color,
    slashed: Boolean,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier) {
        val w = size.width
        val h = size.height
        val strokeWidth = w * 0.085f
        val stroke = Stroke(width = strokeWidth, cap = StrokeCap.Round, join = StrokeJoin.Round)

        // Camera body
        drawRoundRect(
            color = color,
            topLeft = Offset(w * 0.08f, h * 0.24f),
            size = Size(w * 0.56f, h * 0.52f),
            cornerRadius = CornerRadius(w * 0.12f, w * 0.12f),
            style = stroke
        )
        // Lens triangle
        val lens = Path().apply {
            moveTo(w * 0.64f, h * 0.42f)
            lineTo(w * 0.92f, h * 0.26f)
            lineTo(w * 0.92f, h * 0.74f)
            lineTo(w * 0.64f, h * 0.58f)
            close()
        }
        drawPath(lens, color = color, style = stroke)

        if (slashed) {
            drawLine(
                color = color,
                start = Offset(w * 0.12f, h * 0.12f),
                end = Offset(w * 0.88f, h * 0.88f),
                strokeWidth = strokeWidth * 1.15f,
                cap = StrokeCap.Round
            )
        }
    }
}

@Composable
private fun FlipCameraIcon(color: Color, modifier: Modifier = Modifier) {
    Canvas(modifier = modifier) {
        val w = size.width
        val h = size.height
        val sw = w * 0.085f
        val stroke = Stroke(width = sw, cap = StrokeCap.Round, join = StrokeJoin.Round)
        val inset = w * 0.16f
        val arcSize = Size(w - inset * 2f, h - inset * 2f)

        // Top curved arrow (left -> right)
        drawArc(
            color = color,
            startAngle = 200f,
            sweepAngle = 140f,
            useCenter = false,
            topLeft = Offset(inset, inset),
            size = arcSize,
            style = stroke
        )
        val topHead = Path().apply {
            moveTo(w * 0.78f, h * 0.14f)
            lineTo(w * 0.80f, h * 0.34f)
            lineTo(w * 0.61f, h * 0.33f)
        }
        drawPath(topHead, color = color, style = stroke)

        // Bottom curved arrow (right -> left)
        drawArc(
            color = color,
            startAngle = 20f,
            sweepAngle = 140f,
            useCenter = false,
            topLeft = Offset(inset, inset),
            size = arcSize,
            style = stroke
        )
        val botHead = Path().apply {
            moveTo(w * 0.22f, h * 0.86f)
            lineTo(w * 0.20f, h * 0.66f)
            lineTo(w * 0.39f, h * 0.67f)
        }
        drawPath(botHead, color = color, style = stroke)
    }
}

@Composable
private fun PauseBarsIcon(color: Color, modifier: Modifier = Modifier) {
    Canvas(modifier = modifier) {
        val w = size.width
        val h = size.height
        val barW = w * 0.24f
        drawRoundRect(
            color = color,
            topLeft = Offset(w * 0.18f, h * 0.1f),
            size = Size(barW, h * 0.8f),
            cornerRadius = CornerRadius(barW / 2f, barW / 2f)
        )
        drawRoundRect(
            color = color,
            topLeft = Offset(w * 0.58f, h * 0.1f),
            size = Size(barW, h * 0.8f),
            cornerRadius = CornerRadius(barW / 2f, barW / 2f)
        )
    }
}

@Composable
private fun BulbIcon(color: Color, glowing: Boolean, modifier: Modifier = Modifier) {
    Canvas(modifier = modifier) {
        val w = size.width
        val h = size.height
        val stroke = Stroke(width = w * 0.085f, cap = StrokeCap.Round, join = StrokeJoin.Round)
        val cx = w * 0.5f
        val cy = h * 0.38f
        val r = w * 0.25f

        if (glowing) {
            drawCircle(
                color = color.copy(alpha = 0.28f),
                radius = r * 1.45f,
                center = Offset(cx, cy)
            )
        }
        drawCircle(
            color = color,
            radius = r,
            center = Offset(cx, cy),
            style = stroke
        )
        // Base lines
        drawLine(
            color = color,
            start = Offset(w * 0.38f, h * 0.72f),
            end = Offset(w * 0.62f, h * 0.72f),
            strokeWidth = w * 0.085f,
            cap = StrokeCap.Round
        )
        drawLine(
            color = color,
            start = Offset(w * 0.42f, h * 0.86f),
            end = Offset(w * 0.58f, h * 0.86f),
            strokeWidth = w * 0.085f,
            cap = StrokeCap.Round
        )
    }
}

private fun applyPreviewTransform(view: TextureView, bufferWidth: Int, bufferHeight: Int, facing: CameraFacing) {
    val vw = view.width.toFloat()
    val vh = view.height.toFloat()
    if (vw <= 0f || vh <= 0f || bufferWidth <= 0 || bufferHeight <= 0) return

    val displayRotationDeg = when (view.display?.rotation) {
        Surface.ROTATION_90 -> 90
        Surface.ROTATION_180 -> 180
        Surface.ROTATION_270 -> 270
        else -> 0
    }

    val (sx, sy) = WebcamOrientation.computePreviewScale(
        viewWidth = vw,
        viewHeight = vh,
        bufferWidth = bufferWidth.toFloat(),
        bufferHeight = bufferHeight.toFloat(),
        displayRotationDeg = displayRotationDeg,
        centerCrop = true
    )

    val matrix = Matrix()
    val cx = vw / 2f
    val cy = vh / 2f
    // TextureView already mirrors front-camera preview natively on Android.
    // Do NOT apply mirrorX = -1f here or it double-mirrors (un-mirrors) Android,
    // making the phone preview opposite to Windows!
    matrix.setScale(sx, sy, cx, cy)
    view.setTransform(matrix)
}
