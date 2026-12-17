package com.nexus.android.ui.screens

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.content.pm.ActivityInfo
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectTransformGestures
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.displayCutoutPadding
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.nexus.android.pcdisplay.PcDisplayController
import com.nexus.android.pcdisplay.PcDisplayUiState
import com.nexus.android.pcdisplay.PcDisplayViewportMath
import com.nexus.android.ui.theme.NexusIcons

private tailrec fun Context.findActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> baseContext.findActivity()
    else -> null
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PcDisplayViewerScreen(
    state: PcDisplayUiState,
    controller: PcDisplayController,
    onNavigateBack: () -> Unit,
    modifier: Modifier = Modifier
) {
    var touchClickEnabled by remember { mutableStateOf(false) }
    var isFullscreen by rememberSaveable { mutableStateOf(false) }
    var hasEnteredFullscreen by remember { mutableStateOf(false) }
    var zoomScale by remember { mutableFloatStateOf(1f) }
    var panX by remember { mutableFloatStateOf(0f) }
    var panY by remember { mutableFloatStateOf(0f) }
    var viewportSize by remember { mutableStateOf(IntSize.Zero) }

    val context = LocalContext.current
    val view = LocalView.current
    val initialOrientation = remember(context) {
        context.findActivity()?.requestedOrientation ?: ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
    }

    BackHandler(enabled = isFullscreen) {
        isFullscreen = false
    }

    LaunchedEffect(isFullscreen) {
        val activity = context.findActivity() ?: return@LaunchedEffect
        val controllerCompat = WindowCompat.getInsetsController(activity.window, view)
        if (isFullscreen) {
            hasEnteredFullscreen = true
            activity.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
            controllerCompat.systemBarsBehavior =
                WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            controllerCompat.hide(WindowInsetsCompat.Type.systemBars())
        } else if (hasEnteredFullscreen) {
            controllerCompat.show(WindowInsetsCompat.Type.systemBars())
            activity.requestedOrientation = if (initialOrientation == ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED) {
                ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
            } else {
                initialOrientation
            }
        }
    }

    DisposableEffect(Unit) {
        onDispose {
            val activity = context.findActivity()
            if (activity != null) {
                WindowCompat.getInsetsController(activity.window, view).show(WindowInsetsCompat.Type.systemBars())
                activity.requestedOrientation = initialOrientation
            }
        }
    }

    fun resetZoom() {
        zoomScale = 1f
        panX = 0f
        panY = 0f
    }

    val bmp = state.latestBitmap

    val videoCanvas: @Composable (Modifier) -> Unit = { boxModifier ->
        Box(
            modifier = boxModifier
                .background(Color.Black)
                .clipToBounds()
                .onSizeChanged { viewportSize = it }
                .pointerInput(state.isStreaming, bmp?.width, bmp?.height, viewportSize) {
                    if (!state.isStreaming || bmp == null) return@pointerInput
                    detectTransformGestures { _, pan, gestureZoom, _ ->
                        val nextZoom = (zoomScale * gestureZoom).coerceIn(1f, 4f)
                        zoomScale = nextZoom
                        val (clampedX, clampedY) = PcDisplayViewportMath.clampPan(
                            panX = if (nextZoom > 1f) panX + pan.x else 0f,
                            panY = if (nextZoom > 1f) panY + pan.y else 0f,
                            viewportWidth = viewportSize.width.toFloat(),
                            viewportHeight = viewportSize.height.toFloat(),
                            bitmapWidth = bmp.width,
                            bitmapHeight = bmp.height,
                            zoom = nextZoom
                        )
                        panX = clampedX
                        panY = clampedY
                    }
                }
                .pointerInput(touchClickEnabled, state.isStreaming, bmp?.width, bmp?.height, viewportSize) {
                    if (!state.isStreaming || bmp == null) return@pointerInput
                    detectTapGestures(
                        onDoubleTap = if (!touchClickEnabled) {
                            {
                                if (zoomScale > 1.05f) {
                                    resetZoom()
                                } else {
                                    zoomScale = 2f
                                }
                            }
                        } else null,
                        onTap = { offset ->
                            if (!touchClickEnabled) return@detectTapGestures
                            val point = PcDisplayViewportMath.mapViewportPointToDisplayNormalized(
                                tapX = offset.x,
                                tapY = offset.y,
                                viewportWidth = viewportSize.width.toFloat(),
                                viewportHeight = viewportSize.height.toFloat(),
                                bitmapWidth = bmp.width,
                                bitmapHeight = bmp.height,
                                zoom = zoomScale,
                                panX = panX,
                                panY = panY
                            ) ?: return@detectTapGestures
                            controller.sendTouchInput("tap", point.normX, point.normY)
                        },
                        onLongPress = { offset ->
                            if (!touchClickEnabled) return@detectTapGestures
                            val point = PcDisplayViewportMath.mapViewportPointToDisplayNormalized(
                                tapX = offset.x,
                                tapY = offset.y,
                                viewportWidth = viewportSize.width.toFloat(),
                                viewportHeight = viewportSize.height.toFloat(),
                                bitmapWidth = bmp.width,
                                bitmapHeight = bmp.height,
                                zoom = zoomScale,
                                panX = panX,
                                panY = panY
                            ) ?: return@detectTapGestures
                            controller.sendTouchInput("right_click", point.normX, point.normY)
                        }
                    )
                },
            contentAlignment = Alignment.Center
        ) {
            if (bmp != null && state.isStreaming) {
                Image(
                    bitmap = bmp.asImageBitmap(),
                    contentDescription = "PC screen feed",
                    contentScale = ContentScale.Fit,
                    modifier = Modifier
                        .fillMaxSize()
                        .graphicsLayer {
                            scaleX = zoomScale
                            scaleY = zoomScale
                            translationX = panX
                            translationY = panY
                        }
                )

                // Top-right lightweight live pills
                Row(
                    modifier = Modifier
                        .align(Alignment.TopEnd)
                        .then(
                            if (isFullscreen) {
                                Modifier.statusBarsPadding().displayCutoutPadding()
                            } else {
                                Modifier
                            }
                        )
                        .padding(10.dp),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (zoomScale > 1.05f) {
                        Surface(
                            color = Color.Black.copy(alpha = 0.65f),
                            shape = RoundedCornerShape(20.dp),
                            modifier = Modifier.clickable { resetZoom() }
                        ) {
                            Text(
                                text = "${"%.1f".format(zoomScale)}× Reset",
                                color = Color.White,
                                style = MaterialTheme.typography.labelSmall,
                                modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                            )
                        }
                    }
                    Surface(
                        color = Color.Black.copy(alpha = 0.68f),
                        shape = CircleShape,
                        modifier = Modifier.clickable {
                            resetZoom()
                            isFullscreen = !isFullscreen
                        }
                    ) {
                        Icon(
                            imageVector = if (isFullscreen) NexusIcons.Collapse else NexusIcons.Expand,
                            contentDescription = if (isFullscreen) "Exit fullscreen" else "Fullscreen",
                            tint = Color.White,
                            modifier = Modifier.padding(8.dp).size(18.dp)
                        )
                    }
                }
            } else {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(10.dp),
                    modifier = Modifier.padding(24.dp)
                ) {
                    Icon(
                        imageVector = NexusIcons.Monitor,
                        contentDescription = null,
                        tint = Color.White.copy(alpha = 0.45f),
                        modifier = Modifier.size(40.dp)
                    )
                    Text(
                        text = if (state.isConnected) "Tap Cast PC monitor below" else "Connect to Windows first",
                        color = Color.White.copy(alpha = 0.72f),
                        style = MaterialTheme.typography.bodyMedium
                    )
                }
            }
        }
    }

    if (isFullscreen) {
        Box(modifier = modifier.fillMaxSize().background(Color.Black)) {
            videoCanvas(Modifier.fillMaxSize())

            // Floating landscape pill bar
            Surface(
                color = Color.Black.copy(alpha = 0.78f),
                shape = RoundedCornerShape(24.dp),
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .navigationBarsPadding()
                    .displayCutoutPadding()
                    .padding(bottom = 12.dp)
            ) {
                Row(
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (state.canInjectTouch) {
                        FilterChip(
                            selected = touchClickEnabled,
                            onClick = { touchClickEnabled = !touchClickEnabled },
                            label = { Text("Touch") }
                        )
                    }
                    if (state.isStreaming) {
                        OutlinedButton(
                            onClick = {
                                resetZoom()
                                controller.stopCasting()
                                isFullscreen = false
                            },
                            colors = ButtonDefaults.outlinedButtonColors(contentColor = Color.White)
                        ) {
                            Icon(Icons.Default.Close, contentDescription = null, modifier = Modifier.size(16.dp))
                            Spacer(Modifier.width(4.dp))
                            Text("Stop")
                        }
                    }
                    FilledTonalButton(
                        onClick = {
                            resetZoom()
                            isFullscreen = false
                        }
                    ) {
                        Icon(
                            imageVector = NexusIcons.Collapse,
                            contentDescription = "Exit fullscreen",
                            modifier = Modifier.size(18.dp)
                        )
                    }
                }
            }
        }
        return
    }

    Scaffold(
        modifier = modifier,
        topBar = {
            TopAppBar(
                title = { Text("Second Screen") },
                navigationIcon = {
                    IconButton(onClick = onNavigateBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back")
                    }
                },
                actions = {
                    if (state.isStreaming && state.width > 0 && state.height > 0) {
                        Surface(
                            color = MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.6f),
                            shape = RoundedCornerShape(16.dp),
                            modifier = Modifier.padding(end = 12.dp)
                        ) {
                            Text(
                                text = "${state.width}×${state.height}",
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.SemiBold,
                                color = MaterialTheme.colorScheme.onPrimaryContainer,
                                modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp)
                            )
                        }
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .padding(horizontal = 16.dp, vertical = 10.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            // Single-row compact status + display chip bar
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(12.dp))
                    .background(MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.7f))
                    .padding(horizontal = 12.dp, vertical = 9.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Box(
                    modifier = Modifier
                        .size(8.dp)
                        .clip(CircleShape)
                        .background(
                            if (state.isStreaming) MaterialTheme.colorScheme.primary
                            else MaterialTheme.colorScheme.outline
                        )
                )
                Text(
                    text = state.statusMessage,
                    style = MaterialTheme.typography.bodySmall,
                    fontWeight = FontWeight.Medium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f)
                )
            }

            if (state.monitors.isNotEmpty()) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .horizontalScroll(rememberScrollState()),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    state.monitors.forEach { mon ->
                        FilterChip(
                            selected = state.activeDisplayId == mon.displayId,
                            onClick = {
                                resetZoom()
                                controller.requestStart(displayId = mon.displayId)
                            },
                            label = { Text(mon.label, maxLines = 1) }
                        )
                    }
                }
            }

            // Maximized Video Viewport
            videoCanvas(
                Modifier
                    .fillMaxWidth()
                    .weight(1f)
                    .clip(RoundedCornerShape(16.dp))
                    .border(1.dp, MaterialTheme.colorScheme.outlineVariant, RoundedCornerShape(16.dp))
            )

            // Clean Bottom Control Row
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                if (state.isStreaming) {
                    OutlinedButton(
                        onClick = {
                            resetZoom()
                            controller.stopCasting()
                        },
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(Icons.Default.Close, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text("Stop cast")
                    }
                } else {
                    Button(
                        onClick = {
                            resetZoom()
                            controller.requestStart(displayId = state.activeDisplayId ?: "")
                        },
                        enabled = state.isConnected,
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(Icons.Default.PlayArrow, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text("Cast PC monitor")
                    }
                }

                if (state.canInjectTouch) {
                    FilterChip(
                        selected = touchClickEnabled,
                        onClick = { touchClickEnabled = !touchClickEnabled },
                        label = { Text("Touch") }
                    )
                }

                if (state.isStreaming) {
                    FilledTonalButton(onClick = {
                        resetZoom()
                        isFullscreen = true
                    }) {
                        Icon(
                            imageVector = NexusIcons.Expand,
                            contentDescription = "Fullscreen",
                            modifier = Modifier.size(18.dp)
                        )
                    }
                }
            }
        }
    }
}
