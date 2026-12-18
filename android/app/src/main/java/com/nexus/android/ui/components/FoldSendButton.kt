package com.nexus.android.ui.components

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.CubicBezierEasing
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathMeasure
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.boundsInRoot
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlin.math.atan2

enum class FoldSendStage {
    Ready,
    Fold,
    Wait,
    Fly,
    Done,
    Error
}

private val FoldEase = CubicBezierEasing(0.22f, 1f, 0.36f, 1f)

@Composable
fun FoldSendButton(
    onSend: suspend () -> Unit,
    modifier: Modifier = Modifier,
    onSuccess: (() -> Unit)? = null,
    onError: ((Throwable) -> Unit)? = null,
    onStageChanged: ((FoldSendStage) -> Unit)? = null,
    onFlightProgress: ((Float) -> Unit)? = null,
    onPlaneCenterChanged: ((Offset) -> Unit)? = null,
    flightState: androidx.compose.runtime.State<Float>? = null,
    externalFlightOverlay: Boolean = false,
    label: String = "Send",
    pendingLabel: String = "Sending",
    successLabel: String = "Sent",
    retryLabel: String = "Try again",
    backgroundColor: Color = Color(0xFFD5DA95),
    contentColor: Color = Color(0xFF141617),
    borderColor: Color = Color(0xFFD5DA95),
    successColor: Color = Color(0xFF8CD8B6),
    errorColor: Color = Color(0xFFF29B91),
    height: Dp = 52.dp,
    cornerRadius: Dp = 16.dp,
    foldDurationMs: Int = 460,
    flightDurationMs: Int = 720,
    resetDelayMs: Int = 1800,
    enabled: Boolean = true
) {
    var stage by remember { mutableStateOf(FoldSendStage.Ready) }
    var version by remember { mutableIntStateOf(0) }
    var tileCenterInRoot by remember { mutableStateOf<Offset?>(null) }
    val scope = rememberCoroutineScope()

    val foldProgress = remember { Animatable(0f) }
    val flightProgress = remember { Animatable(0f) }
    val checkProgress = remember { Animatable(0f) }

    if (flightState is androidx.compose.runtime.MutableState<Float>) {
        androidx.compose.runtime.LaunchedEffect(Unit) {
            androidx.compose.runtime.snapshotFlow { flightProgress.value }
                .collect { flightState.value = it }
        }
    }

    fun setStage(next: FoldSendStage) {
        stage = next
        onStageChanged?.invoke(next)
    }

    DisposableEffect(Unit) {
        onDispose { version++ }
    }

    val pending = stage == FoldSendStage.Fold || stage == FoldSendStage.Wait || stage == FoldSendStage.Fly
    val done = stage == FoldSendStage.Done
    val failed = stage == FoldSendStage.Error
    val flying = stage == FoldSendStage.Fly

    val interactionSource = remember { MutableInteractionSource() }
    val pressed by interactionSource.collectIsPressedAsState()
    val tapScale by animateFloatAsState(
        targetValue = if (pressed && enabled && !pending && !done) 0.965f else 1f,
        animationSpec = tween(durationMillis = 100, easing = FastOutSlowInEasing),
        label = "foldSendTapScale"
    )

    val weightMs = minOf(foldDurationMs, 300).coerceAtLeast(120)
    val labelAlpha by animateFloatAsState(
        targetValue = if (pending) 0f else 1f,
        animationSpec = tween(
            durationMillis = if (pending) 120 else 220,
            delayMillis = if (pending) 0 else 60,
            easing = FoldEase
        ),
        label = "foldSendLabelAlpha"
    )

    val animatedBg by animateColorAsState(
        targetValue = when {
            pending -> Color(0xFF232729)
            done -> Color(0xFF192B22)
            failed -> Color(0xFF2B1E1E)
            else -> backgroundColor
        },
        animationSpec = tween(durationMillis = weightMs, easing = FoldEase),
        label = "foldSendBg"
    )
    val animatedBorder by animateColorAsState(
        targetValue = when {
            pending -> backgroundColor.copy(alpha = 0.78f)
            done -> successColor.copy(alpha = 0.78f)
            failed -> errorColor.copy(alpha = 0.78f)
            else -> borderColor
        },
        animationSpec = tween(durationMillis = weightMs, easing = FoldEase),
        label = "foldSendBorder"
    )
    val planeColor by animateColorAsState(
        targetValue = if (pending) backgroundColor else contentColor,
        animationSpec = tween(durationMillis = 180, easing = FoldEase),
        label = "foldSendPlaneColor"
    )
    val activeTextColor = when {
        done -> successColor
        failed -> errorColor
        else -> contentColor
    }

    val waitTransition = rememberInfiniteTransition(label = "foldSendWait")
    val waitBob by waitTransition.animateFloat(
        initialValue = 0f,
        targetValue = 1f,
        animationSpec = infiniteRepeatable(
            animation = tween(durationMillis = 520, easing = FastOutSlowInEasing),
            repeatMode = RepeatMode.Reverse
        ),
        label = "foldSendWaitBob"
    )

    fun triggerSend() {
        if (!enabled || pending || done) return
        val token = ++version
        val isActive = { token == version }

        scope.launch {
            setStage(FoldSendStage.Fold)
            foldProgress.snapTo(0f)
            flightProgress.snapTo(0f)
            checkProgress.snapTo(0f)
            onFlightProgress?.invoke(0f)

            var sendResult: Result<Unit>? = null

            val foldJob = launch {
                foldProgress.animateTo(
                    targetValue = 1f,
                    animationSpec = tween(durationMillis = foldDurationMs.coerceAtLeast(0), easing = FastOutSlowInEasing)
                )
            }

            val sendJob = launch {
                sendResult = runCatching { onSend() }
            }

            foldJob.join()
            if (!isActive()) return@launch

            if (sendResult == null) {
                setStage(FoldSendStage.Wait)
                sendJob.join()
            }
            if (!isActive()) return@launch

            val res = sendResult ?: Result.failure(IllegalStateException("Send cancelled"))
            if (res.isFailure) {
                setStage(FoldSendStage.Error)
                onError?.invoke(res.exceptionOrNull() ?: IllegalStateException("Send failed"))
                return@launch
            }

            if (flightDurationMs > 0) {
                setStage(FoldSendStage.Fly)
                flightProgress.animateTo(
                    targetValue = 1f,
                    animationSpec = tween(
                        durationMillis = flightDurationMs,
                        easing = CubicBezierEasing(0.20f, 0.82f, 0.24f, 1.0f)
                    )
                ) {
                    onFlightProgress?.invoke(value)
                }
            }
            if (!isActive()) return@launch

            setStage(FoldSendStage.Done)
            checkProgress.snapTo(0f)
            launch {
                checkProgress.animateTo(
                    targetValue = 1f,
                    animationSpec = tween(durationMillis = if (flightDurationMs <= 0) 0 else 280, easing = FoldEase)
                )
            }
            onSuccess?.invoke()

            delay(resetDelayMs.coerceAtLeast(0).toLong())
            if (isActive()) {
                foldProgress.snapTo(0f)
                flightProgress.snapTo(0f)
                onFlightProgress?.invoke(0f)
                setStage(FoldSendStage.Ready)
            }
        }
    }

    val statusText = when {
        done -> successLabel
        failed -> retryLabel
        pending -> pendingLabel
        else -> label
    }

    val localDensity = LocalDensity.current
    val pullBackPx = with(localDensity) { -12.dp.toPx() }
    val waitBobPx = with(localDensity) { -2.dp.toPx() }

    LaunchedEffect(onPlaneCenterChanged, pullBackPx, waitBobPx) {
        if (onPlaneCenterChanged == null) return@LaunchedEffect
        snapshotFlow {
            val center = tileCenterInRoot ?: return@snapshotFlow null
            if (stage == FoldSendStage.Fly) return@snapshotFlow null
            val cx = when (stage) {
                FoldSendStage.Fold -> pullBackPx * foldProgress.value
                FoldSendStage.Wait -> pullBackPx
                else -> 0f
            }
            val cy = if (stage == FoldSendStage.Wait) waitBobPx * waitBob else 0f
            center + Offset(cx, cy)
        }.collect { offset ->
            if (offset != null) onPlaneCenterChanged(offset)
        }
    }

    val glyphSize = (height.value * 0.48f).dp
    val clampedRadius = minOf(height / 2, cornerRadius)

    BoxWithConstraints(
        modifier = modifier
            .height(height)
            .graphicsLayer {
                scaleX = tapScale
                scaleY = tapScale
            }
            .alpha(if (enabled) 1f else 0.5f)
            .semantics {
                contentDescription = if (failed) "Send failed. $retryLabel" else statusText
            }
            .clickable(
                interactionSource = interactionSource,
                indication = null,
                enabled = enabled && !pending && !done,
                role = Role.Button,
                onClick = ::triggerSend
            ),
        contentAlignment = Alignment.Center
    ) {
        val fullWidth = maxWidth
        // Keep full width for zero-jitter smooth glide
        val targetSurfaceWidth = fullWidth
        val animatedWidth by animateDpAsState(
            targetValue = targetSurfaceWidth,
            animationSpec = tween(durationMillis = weightMs, easing = FoldEase),
            label = "foldSendSurfaceWidth"
        )
        val animatedRadius by animateDpAsState(
            targetValue = clampedRadius,
            animationSpec = tween(durationMillis = weightMs, easing = FoldEase),
            label = "foldSendSurfaceRadius"
        )

        val surfaceShape = RoundedCornerShape(animatedRadius)

        Box(
            modifier = Modifier
                .width(animatedWidth)
                .fillMaxHeight()
                .clip(surfaceShape)
                .background(animatedBg)
                .border(BorderStroke(1.2.dp, animatedBorder), surfaceShape)
        )

        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 14.dp),
            horizontalArrangement = Arrangement.Center,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Box(
                modifier = Modifier
                    .size(glyphSize)
                    .onGloballyPositioned { coords ->
                        tileCenterInRoot = coords.boundsInRoot().center
                    },
                contentAlignment = Alignment.Center
            ) {
                when {
                    done -> {
                        Canvas(modifier = Modifier.fillMaxSize()) {
                            val p = checkProgress.value
                            val sx = size.width / 32f
                            val sy = size.height / 32f
                            val checkPath = Path().apply {
                                moveTo(5.5f * sx, 16f * sy)
                                lineTo(12.5f * sx, 23f * sy)
                                lineTo(26.5f * sx, 9f * sy)
                            }
                            val pm = PathMeasure()
                            pm.setPath(checkPath, false)
                            val partial = Path()
                            pm.getSegment(0f, pm.length * p, partial, true)
                            drawPath(
                                path = partial,
                                color = successColor,
                                style = Stroke(
                                    width = 2.9f * sx,
                                    cap = StrokeCap.Round,
                                    join = StrokeJoin.Round
                                )
                            )
                        }
                    }

                    failed -> {
                        Canvas(modifier = Modifier.fillMaxSize()) {
                            val sx = size.width / 32f
                            val sy = size.height / 32f
                            val retryPath = Path().apply {
                                addArc(
                                    oval = Rect(4f * sx, 4f * sy, 28f * sx, 28f * sy),
                                    startAngleDegrees = 205f,
                                    sweepAngleDegrees = 310f
                                )
                                moveTo(5f * sx, 4f * sy)
                                lineTo(5f * sx, 12f * sy)
                                lineTo(13f * sx, 12f * sy)
                            }
                            drawPath(
                                path = retryPath,
                                color = errorColor,
                                style = Stroke(
                                    width = 2.6f * sx,
                                    cap = StrokeCap.Round,
                                    join = StrokeJoin.Round
                                )
                            )
                        }
                    }

                    else -> {
                        val endX = with(localDensity) { fullWidth.toPx() * 0.42f }

                        Canvas(
                            modifier = Modifier
                                .fillMaxSize()
                                .graphicsLayer {
                                    val fp = if (pending) foldProgress.value else 0f
                                    val flyT = if (flying && !externalFlightOverlay) flightProgress.value else 0f
                                    val curX = if (flying && !externalFlightOverlay) {
                                        pullBackPx + (endX - pullBackPx) * flyT
                                    } else if (stage == FoldSendStage.Fold) {
                                        pullBackPx * fp
                                    } else if (stage == FoldSendStage.Wait || (flying && externalFlightOverlay)) {
                                        pullBackPx
                                    } else 0f
                                    val curY = if (stage == FoldSendStage.Wait) {
                                        waitBobPx * waitBob
                                    } else 0f
                                    val tiltAngle = when (stage) {
                                        FoldSendStage.Fold -> -14f * fp
                                        FoldSendStage.Wait -> -14f - 4f * waitBob
                                        FoldSendStage.Fly -> -14f + 14f * flyT
                                        else -> 0f
                                    }
                                    val planeScale = when {
                                        flying && !externalFlightOverlay -> evalKeyframes(flyT, floatArrayOf(0f, 0.3f, 0.8f, 1f), floatArrayOf(1.0f, 1.15f, 1.0f, 0.65f))
                                        stage == FoldSendStage.Fold -> 1.0f - 0.05f * fp
                                        stage == FoldSendStage.Wait -> 0.95f
                                        else -> 1f
                                    }
                                    val planeAlpha = when {
                                        flying && externalFlightOverlay -> 0f
                                        flying -> if (flyT > 0.78f) ((1f - flyT) / 0.22f).coerceIn(0f, 1f) else 1f
                                        else -> 1f
                                    }

                                    translationX = curX
                                    translationY = curY
                                    rotationZ = tiltAngle
                                    scaleX = planeScale
                                    scaleY = planeScale
                                    alpha = planeAlpha
                                }
                        ) {
                            val w = size.width
                            val h = size.height
                            val nose = Offset(w * 0.94f, h * 0.50f)
                            val topTail = Offset(w * 0.12f, h * 0.14f)
                            val botTail = Offset(w * 0.12f, h * 0.86f)
                            val innerNotch = Offset(w * 0.30f, h * 0.50f)

                            val planePath = Path().apply {
                                moveTo(topTail.x, topTail.y)
                                lineTo(nose.x, nose.y)
                                lineTo(botTail.x, botTail.y)
                                lineTo(innerNotch.x, innerNotch.y)
                                close()
                            }
                            drawPath(planePath, color = planeColor.copy(alpha = 0.20f))
                            drawPath(
                                planePath,
                                color = planeColor,
                                style = Stroke(width = w * 0.075f, cap = StrokeCap.Round, join = StrokeJoin.Round)
                            )
                            drawLine(
                                color = planeColor,
                                start = innerNotch,
                                end = nose,
                                strokeWidth = w * 0.065f,
                                cap = StrokeCap.Round
                            )
                        }
                    }
                }
            }

            if (pending || labelAlpha > 0.01f) {
                Spacer(modifier = Modifier.width(8.dp))
                Text(
                    text = if (done) successLabel else if (failed) retryLabel else label,
                    color = activeTextColor.copy(alpha = labelAlpha),
                    fontSize = 14.sp,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }
    }
}

private fun evalKeyframes(t: Float, times: FloatArray, values: FloatArray): Float {
    val clamped = t.coerceIn(0f, 1f)
    for (i in 0 until times.size - 1) {
        if (clamped <= times[i + 1]) {
            val span = (times[i + 1] - times[i]).coerceAtLeast(1e-5f)
            val local = ((clamped - times[i]) / span).coerceIn(0f, 1f)
            return values[i] + (values[i + 1] - values[i]) * local
        }
    }
    return values.last()
}

private fun lerp3(t: Float, a: Float, b: Float, c: Float): Float {
    return if (t <= 0.5f) {
        val k = t * 2f
        a + (b - a) * k
    } else {
        val k = (t - 0.5f) * 2f
        b + (c - b) * k
    }
}

private fun buildMorphedOuterPlane(t: Float, sx: Float, sy: Float): Path {
    val mX = 4f * sx
    val mY = lerp3(t, 12f, 11f, 9f) * sy
    val q1cX = 2f * sx
    val q1cY = lerp3(t, 11f, 10f, 7f) * sy
    val q1eX = lerp3(t, 4f, 4f, 5f) * sx
    val q1eY = lerp3(t, 10.4f, 10f, 7.4f) * sy

    val l1X = lerp3(t, 26f, 28f, 29f) * sx
    val l1Y = lerp3(t, 3.8f, 9f, 11f) * sy
    val q2cX = lerp3(t, 29f, 30f, 31f) * sx
    val q2cY = lerp3(t, 3f, 9f, 11.4f) * sy
    val q2eX = lerp3(t, 28f, 28f, 29f) * sx
    val q2eY = lerp3(t, 6f, 11f, 13f) * sy

    val l2X = lerp3(t, 21f, 9f, 9f) * sx
    val l2Y = lerp3(t, 28f, 23f, 27f) * sy
    val q3cX = lerp3(t, 20.4f, 7f, 7f) * sx
    val q3cY = lerp3(t, 30f, 24f, 28f) * sy
    val q3eX = lerp3(t, 19.3f, 8f, 8f) * sx
    val q3eY = lerp3(t, 28f, 22f, 26f) * sy

    val l3X = lerp3(t, 14f, 12f, 11f) * sx
    val l3Y = lerp3(t, 18f, 16f, 16f) * sy
    val q4cX = lerp3(t, 13.8f, 12.5f, 11.2f) * sx
    val q4cY = lerp3(t, 17.5f, 15f, 15.4f) * sy
    val q4eX = lerp3(t, 13.2f, 11f, 10.5f) * sx
    val q4eY = lerp3(t, 17.2f, 14.5f, 15f) * sy

    return Path().apply {
        moveTo(mX, mY)
        quadraticTo(q1cX, q1cY, q1eX, q1eY)
        lineTo(l1X, l1Y)
        quadraticTo(q2cX, q2cY, q2eX, q2eY)
        lineTo(l2X, l2Y)
        quadraticTo(q3cX, q3cY, q3eX, q3eY)
        lineTo(l3X, l3Y)
        quadraticTo(q4cX, q4cY, q4eX, q4eY)
        close()
    }
}

private fun buildMorphedCrease(t: Float, sx: Float, sy: Float): Path {
    val x1 = lerp3(t, 14f, 12f, 11f) * sx
    val y1 = lerp3(t, 18f, 15f, 15.5f) * sy
    val x2 = lerp3(t, 27.5f, 28f, 29f) * sx
    val y2 = lerp3(t, 4.5f, 10f, 12f) * sy
    return Path().apply {
        moveTo(x1, y1)
        lineTo(x2, y2)
    }
}

private fun buildMorphedInnerWing(t: Float, sx: Float, sy: Float): Path {
    val x1 = lerp3(t, 14f, 12f, 11f) * sx
    val y1 = lerp3(t, 18f, 15f, 15.5f) * sy
    val x2 = lerp3(t, 14f, 9f, 16f) * sx
    val y2 = lerp3(t, 18f, 22f, 22f) * sy
    val x3 = lerp3(t, 14f, 15f, 17f) * sx
    val y3 = lerp3(t, 18f, 18f, 14.5f) * sy
    return Path().apply {
        moveTo(x1, y1)
        lineTo(x2, y2)
        lineTo(x3, y3)
    }
}
