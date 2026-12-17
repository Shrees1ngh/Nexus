package com.nexus.android.ui.screens

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowLeft
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Refresh
import com.nexus.android.ui.theme.NexusIcons
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Slider
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.nexus.android.pcremote.LiveTextDelta
import com.nexus.android.pcremote.PcRemoteController
import com.nexus.android.pcremote.PcRemoteLiveTyping
import com.nexus.android.pcremote.PcRemoteUiState
import com.nexus.android.protocol.PcRemoteButtons
import com.nexus.android.protocol.PcRemotePresentationCommands
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlin.math.roundToInt

private sealed interface LiveKeyboardOp {
    data class TextDelta(val delta: LiveTextDelta) : LiveKeyboardOp
    data class TapKey(val key: String) : LiveKeyboardOp
}

enum class PcRemoteMode(
    val routeArg: String,
    val screenTitle: String
) {
    ALL("all", "Control PC"),
    KEYBOARD("keyboard", "Wireless keyboard"),
    TRACKPAD("trackpad", "Trackpad"),
    PRESENTATION("presentation", "Presentation mode"),
    MEDIA("media", "PC volume & media"),
    LOCK("lock", "Lock PC");

    companion object {
        fun fromRouteArg(arg: String?): PcRemoteMode =
            entries.firstOrNull { it.routeArg == arg } ?: ALL
    }
}

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun PcRemoteScreen(
    state: PcRemoteUiState,
    controller: PcRemoteController,
    onNavigateBack: () -> Unit,
    modifier: Modifier = Modifier,
    mode: PcRemoteMode = PcRemoteMode.ALL
) {
    val showTrackpad = mode == PcRemoteMode.ALL || mode == PcRemoteMode.TRACKPAD
    val showKeyboard = mode == PcRemoteMode.ALL || mode == PcRemoteMode.KEYBOARD
    val showPresentation = mode == PcRemoteMode.ALL || mode == PcRemoteMode.PRESENTATION
    val showMedia = mode == PcRemoteMode.ALL || mode == PcRemoteMode.MEDIA
    val showLockOnly = mode == PcRemoteMode.LOCK

    var liveTypingEnabled by remember { mutableStateOf(true) }
    var typedText by remember { mutableStateOf("") }
    var showLockDialog by remember { mutableStateOf(false) }
    var accumDx by remember { mutableFloatStateOf(0f) }
    var accumDy by remember { mutableFloatStateOf(0f) }
    var lastMoveSentAt by remember { mutableLongStateOf(0L) }
    var volumeSlider by remember(state.volumePercent) { mutableFloatStateOf(state.volumePercent.toFloat()) }

    val canSend = state.isConnected && state.peerSupported && state.isEnabledOnPc
    val liveQueue = remember(canSend, liveTypingEnabled, showKeyboard) { Channel<LiveKeyboardOp>(Channel.UNLIMITED) }

    DisposableEffect(liveQueue) {
        onDispose { liveQueue.close() }
    }

    LaunchedEffect(canSend) {
        if (!canSend) {
            typedText = ""
        }
    }

    LaunchedEffect(canSend, liveTypingEnabled, showKeyboard, liveQueue) {
        if (!canSend || !liveTypingEnabled || !showKeyboard) return@LaunchedEffect
        val recentSendTimes = ArrayDeque<Long>()

        suspend fun sendPaced(sendBlock: () -> Boolean): Boolean {
            var now = android.os.SystemClock.uptimeMillis()
            while (recentSendTimes.isNotEmpty() && now - recentSendTimes.first() >= 1050L) {
                recentSendTimes.removeFirst()
            }
            if (recentSendTimes.size >= 22) {
                val waitMs = (1050L - (now - recentSendTimes.first())).coerceAtLeast(25L)
                delay(waitMs)
                now = android.os.SystemClock.uptimeMillis()
                while (recentSendTimes.isNotEmpty() && now - recentSendTimes.first() >= 1050L) {
                    recentSendTimes.removeFirst()
                }
            }
            val ok = sendBlock()
            if (ok) {
                recentSendTimes.addLast(android.os.SystemClock.uptimeMillis())
            }
            return ok
        }

        for (op in liveQueue) {
            when (op) {
                is LiveKeyboardOp.TextDelta -> {
                    var failed = false
                    for (i in 0 until op.delta.backspaceCount) {
                        if (!sendPaced { controller.tapKey("backspace") }) {
                            failed = true
                            break
                        }
                    }
                    if (!failed && op.delta.appendText.isNotEmpty()) {
                        for (chunk in PcRemoteLiveTyping.chunkTextSafely(op.delta.appendText, maxTotalLength = Int.MAX_VALUE)) {
                            if (!sendPaced { controller.typeText(chunk) }) break
                        }
                    }
                }
                is LiveKeyboardOp.TapKey -> {
                    sendPaced { controller.tapKey(op.key) }
                }
            }
        }
    }

    if (showLockDialog) {
        AlertDialog(
            onDismissRequest = { showLockDialog = false },
            title = { Text("Lock Windows PC?") },
            text = { Text("This will lock ${state.hostName ?: "your Windows PC"} immediately.") },
            confirmButton = {
                Button(
                    onClick = {
                        showLockDialog = false
                        controller.lockWorkstationConfirmed()
                    },
                    colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error)
                ) {
                    Text("Lock PC")
                }
            },
            dismissButton = {
                TextButton(onClick = { showLockDialog = false }) {
                    Text("Cancel")
                }
            }
        )
    }

    Scaffold(
        modifier = modifier,
        topBar = {
            TopAppBar(
                title = { Text(mode.screenTitle) },
                navigationIcon = {
                    IconButton(onClick = onNavigateBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back")
                    }
                },
                actions = {
                    IconButton(onClick = { controller.requestRefresh() }) {
                        Icon(Icons.Default.Refresh, contentDescription = "Refresh status")
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .verticalScroll(rememberScrollState())
                .padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp)
        ) {
            Card(
                colors = CardDefaults.cardColors(
                    containerColor = if (canSend) {
                        MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.45f)
                    } else {
                        MaterialTheme.colorScheme.surfaceVariant
                    }
                )
            ) {
                Column(modifier = Modifier.fillMaxWidth().padding(14.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(
                        text = when {
                            !state.isConnected -> "Not connected to Windows"
                            !state.peerSupported -> "Windows host needs update"
                            !state.isEnabledOnPc -> "Waiting for PC permission"
                            else -> "Connected to ${state.hostName ?: "Windows PC"}"
                        },
                        style = MaterialTheme.typography.titleSmall,
                        fontWeight = FontWeight.SemiBold
                    )
                    Text(
                        text = state.lastFeedback
                            ?: "Tap Tools > PC remote on Windows to allow cursor, keyboard, media, and presentation control.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }

            if (showTrackpad) {
                // Touchpad surface + dedicated scroll strip + mouse buttons
                if (mode == PcRemoteMode.ALL) {
                    Text("Trackpad", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                }
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(if (mode == PcRemoteMode.TRACKPAD) 380.dp else 210.dp),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    Box(
                        modifier = Modifier
                            .weight(1f)
                            .fillMaxHeight()
                            .clip(RoundedCornerShape(16.dp))
                            .background(MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.6f))
                            .border(1.dp, MaterialTheme.colorScheme.outlineVariant, RoundedCornerShape(16.dp))
                            .pointerInput(canSend) {
                                if (!canSend) return@pointerInput
                                detectTapGestures(
                                    onTap = { controller.click(PcRemoteButtons.LEFT) },
                                    onDoubleTap = { controller.click(PcRemoteButtons.LEFT, doubleClick = true) },
                                    onLongPress = { controller.click(PcRemoteButtons.RIGHT) }
                                )
                            }
                            .pointerInput(canSend) {
                                if (!canSend) return@pointerInput
                                detectDragGestures(
                                    onDragEnd = {
                                        val dx = accumDx.roundToInt()
                                        val dy = accumDy.roundToInt()
                                        accumDx = 0f
                                        accumDy = 0f
                                        if (dx != 0 || dy != 0) controller.movePointer(dx, dy)
                                    },
                                    onDrag = { change, dragAmount ->
                                        change.consume()
                                        accumDx += dragAmount.x * 1.4f
                                        accumDy += dragAmount.y * 1.4f
                                        val now = android.os.SystemClock.uptimeMillis()
                                        if (now - lastMoveSentAt >= 16L) {
                                            val dx = accumDx.roundToInt()
                                            val dy = accumDy.roundToInt()
                                            if (dx != 0 || dy != 0) {
                                                controller.movePointer(dx, dy)
                                                accumDx -= dx
                                                accumDy -= dy
                                                lastMoveSentAt = now
                                            }
                                        }
                                    }
                                )
                            },
                        contentAlignment = Alignment.Center
                    ) {
                        Text(
                            text = if (canSend) "Drag to move\nTap = Left click • Long press = Right click" else "Enable PC remote on Windows",
                            style = MaterialTheme.typography.bodySmall,
                            textAlign = TextAlign.Center,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.padding(horizontal = 16.dp)
                        )
                    }

                    // Vertical scroll rail
                    Box(
                        modifier = Modifier
                            .width(if (mode == PcRemoteMode.TRACKPAD) 54.dp else 46.dp)
                            .fillMaxHeight()
                            .clip(RoundedCornerShape(16.dp))
                            .background(MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.85f))
                            .border(1.dp, MaterialTheme.colorScheme.outlineVariant, RoundedCornerShape(16.dp))
                            .pointerInput(canSend) {
                                if (!canSend) return@pointerInput
                                var scrollAccum = 0f
                                detectDragGestures { change, dragAmount ->
                                    change.consume()
                                    scrollAccum += -dragAmount.y * 3.0f
                                    val step = scrollAccum.roundToInt()
                                    if (kotlin.math.abs(step) >= 24) {
                                        controller.scroll(0, step)
                                        scrollAccum -= step
                                    }
                                }
                            },
                        contentAlignment = Alignment.Center
                    ) {
                        Text("⇅", style = MaterialTheme.typography.titleMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }

                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(onClick = { controller.click(PcRemoteButtons.LEFT) }, enabled = canSend, modifier = Modifier.weight(1f)) {
                        Text("Left click")
                    }
                    OutlinedButton(onClick = { controller.click(PcRemoteButtons.MIDDLE) }, enabled = canSend, modifier = Modifier.weight(1f)) {
                        Text("Middle")
                    }
                    OutlinedButton(onClick = { controller.click(PcRemoteButtons.RIGHT) }, enabled = canSend, modifier = Modifier.weight(1f)) {
                        Text("Right click")
                    }
                }
            }

            if (showKeyboard) {
                // Wireless keyboard text entry + common keys
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        if (mode == PcRemoteMode.ALL) {
                            Text("Keyboard", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                        }
                        Text(
                            text = if (liveTypingEnabled) "Typing appears live on PC" else "Compose text and tap Send",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Text(
                            text = "Live",
                            style = MaterialTheme.typography.labelLarge,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        Switch(
                            checked = liveTypingEnabled,
                            onCheckedChange = { enabled ->
                                liveTypingEnabled = enabled
                                typedText = ""
                            }
                        )
                    }
                }
                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                    OutlinedTextField(
                        value = typedText,
                        onValueChange = { nextText ->
                            val sanitized = nextText.replace("\r", "")
                            if (liveTypingEnabled) {
                                val delta = PcRemoteLiveTyping.computeDelta(typedText, sanitized)
                                typedText = sanitized
                                if (!delta.isEmpty) {
                                    liveQueue.trySend(LiveKeyboardOp.TextDelta(delta))
                                }
                            } else {
                                typedText = sanitized
                            }
                        },
                        placeholder = {
                            Text(if (liveTypingEnabled) "Type here — appears live on PC..." else "Type text to send to PC...")
                        },
                        trailingIcon = if (typedText.isNotEmpty() && canSend) {
                            {
                                IconButton(onClick = { typedText = "" }) {
                                    Icon(Icons.Default.Close, contentDescription = "Clear phone input")
                                }
                            }
                        } else null,
                        singleLine = true,
                        enabled = canSend,
                        keyboardOptions = KeyboardOptions(
                            autoCorrectEnabled = !liveTypingEnabled,
                            imeAction = if (liveTypingEnabled) ImeAction.Send else ImeAction.Done
                        ),
                        keyboardActions = KeyboardActions(
                            onSend = {
                                if (liveTypingEnabled && canSend) {
                                    liveQueue.trySend(LiveKeyboardOp.TapKey("enter"))
                                    typedText = ""
                                }
                            },
                            onDone = {
                                if (!liveTypingEnabled && canSend && typedText.isNotEmpty() && controller.typeText(typedText)) {
                                    typedText = ""
                                }
                            }
                        ),
                        modifier = Modifier
                            .weight(1f)
                            .onPreviewKeyEvent { event ->
                                if (liveTypingEnabled &&
                                    canSend &&
                                    typedText.isEmpty() &&
                                    event.type == KeyEventType.KeyDown &&
                                    event.key == Key.Backspace
                                ) {
                                    liveQueue.trySend(LiveKeyboardOp.TapKey("backspace"))
                                    true
                                } else {
                                    false
                                }
                            }
                    )
                    if (liveTypingEnabled) {
                        FilledTonalButton(
                            onClick = {
                                liveQueue.trySend(LiveKeyboardOp.TapKey("enter"))
                                typedText = ""
                            },
                            enabled = canSend,
                            contentPadding = PaddingValues(horizontal = 16.dp, vertical = 14.dp),
                            modifier = Modifier.semantics { contentDescription = "Press Enter on PC" }
                        ) {
                            Text("↵", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold)
                        }
                    } else {
                        Button(
                            onClick = {
                                if (typedText.isNotEmpty() && controller.typeText(typedText)) {
                                    typedText = ""
                                }
                            },
                            enabled = canSend && typedText.isNotEmpty(),
                            contentPadding = PaddingValues(horizontal = 14.dp, vertical = 14.dp)
                        ) {
                            Icon(Icons.AutoMirrored.Filled.Send, contentDescription = "Send text")
                        }
                    }
                }

                val keyboardKeys = buildList {
                    add("Backspace" to "backspace")
                    add("Enter" to "enter")
                    add("Tab" to "tab")
                    add("Esc" to "escape")
                    add("Space" to "space")
                    if (mode == PcRemoteMode.KEYBOARD) {
                        add("Home" to "home")
                        add("End" to "end")
                        add("PgUp" to "page_up")
                        add("PgDn" to "page_down")
                    }
                    add("◀" to "left")
                    add("▲" to "up")
                    add("▼" to "down")
                    add("▶" to "right")
                }

                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    keyboardKeys.forEach { (label, keyId) ->
                        FilledTonalButton(
                            onClick = {
                                if (liveTypingEnabled) {
                                    liveQueue.trySend(LiveKeyboardOp.TapKey(keyId))
                                    when (keyId) {
                                        "backspace" -> if (typedText.isNotEmpty()) {
                                            typedText = PcRemoteLiveTyping.dropLastCodePoint(typedText)
                                        }
                                        "space" -> if (typedText.isNotEmpty()) {
                                            typedText += " "
                                        }
                                        "enter", "tab", "escape", "home", "end", "page_up", "page_down", "left", "up", "down", "right" -> typedText = ""
                                    }
                                } else {
                                    controller.tapKey(keyId)
                                }
                            },
                            enabled = canSend
                        ) {
                            Text(label)
                        }
                    }
                }
            }

            if (showPresentation) {
                // Presentation Mode
                if (mode == PcRemoteMode.ALL) {
                    Text("Presentation remote", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                }
                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    FilledTonalButton(
                        onClick = { controller.sendPresentation(PcRemotePresentationCommands.PREVIOUS) },
                        enabled = canSend,
                        modifier = Modifier
                            .weight(1f)
                            .height(if (mode == PcRemoteMode.PRESENTATION) 96.dp else 52.dp)
                    ) {
                        Icon(Icons.AutoMirrored.Filled.KeyboardArrowLeft, contentDescription = null)
                        Spacer(Modifier.width(4.dp))
                        Text("Prev")
                    }
                    Button(
                        onClick = { controller.sendPresentation(PcRemotePresentationCommands.NEXT) },
                        enabled = canSend,
                        modifier = Modifier
                            .weight(1.4f)
                            .height(if (mode == PcRemoteMode.PRESENTATION) 96.dp else 52.dp)
                    ) {
                        Text("Next slide")
                        Spacer(Modifier.width(4.dp))
                        Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, contentDescription = null)
                    }
                }
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(onClick = { controller.sendPresentation(PcRemotePresentationCommands.START_BEGINNING) }, enabled = canSend) {
                        Text("Start (F5)")
                    }
                    OutlinedButton(onClick = { controller.sendPresentation(PcRemotePresentationCommands.START_CURRENT) }, enabled = canSend) {
                        Text("Current (Shift+F5)")
                    }
                    OutlinedButton(onClick = { controller.sendPresentation(PcRemotePresentationCommands.BLACK_SCREEN) }, enabled = canSend) {
                        Text("Black (B)")
                    }
                    OutlinedButton(onClick = { controller.sendPresentation(PcRemotePresentationCommands.EXIT) }, enabled = canSend) {
                        Text("Exit (Esc)")
                    }
                    if (mode == PcRemoteMode.PRESENTATION) {
                        OutlinedButton(onClick = { controller.tapKey("home") }, enabled = canSend) {
                            Text("First slide")
                        }
                        OutlinedButton(onClick = { controller.tapKey("end") }, enabled = canSend) {
                            Text("Last slide")
                        }
                    }
                }
            }

            if (showMedia) {
                // Windows Audio & Media controls (+ inline Lock button in ALL mode)
                if (mode == PcRemoteMode.ALL) {
                    Text("PC media & volume", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                }
                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    IconButton(onClick = { controller.toggleMute() }, enabled = canSend) {
                        Icon(
                            NexusIcons.Volume,
                            contentDescription = if (state.isMuted) "Unmute PC" else "Mute PC",
                            tint = if (state.isMuted) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface
                        )
                    }
                    Slider(
                        value = volumeSlider,
                        onValueChange = { volumeSlider = it },
                        onValueChangeFinished = { controller.setVolume(volumeSlider.roundToInt()) },
                        valueRange = 0f..100f,
                        enabled = canSend,
                        modifier = Modifier.weight(1f)
                    )
                    Text("${volumeSlider.roundToInt()}%", style = MaterialTheme.typography.labelLarge)
                }

                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(onClick = { controller.tapKey("media_prev") }, enabled = canSend, modifier = Modifier.weight(1f)) {
                        Icon(Icons.AutoMirrored.Filled.KeyboardArrowLeft, contentDescription = "Previous media")
                    }
                    OutlinedButton(onClick = { controller.tapKey("media_play_pause") }, enabled = canSend, modifier = Modifier.weight(1f)) {
                        Icon(Icons.Default.PlayArrow, contentDescription = "Play or pause media")
                    }
                    OutlinedButton(onClick = { controller.tapKey("media_next") }, enabled = canSend, modifier = Modifier.weight(1f)) {
                        Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, contentDescription = "Next media")
                    }
                    if (mode == PcRemoteMode.ALL) {
                        OutlinedButton(
                            onClick = { showLockDialog = true },
                            enabled = canSend,
                            colors = ButtonDefaults.outlinedButtonColors(contentColor = MaterialTheme.colorScheme.error)
                        ) {
                            Icon(Icons.Default.Lock, contentDescription = "Lock PC")
                        }
                    }
                }
            }

            if (showLockOnly) {
                Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant)) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        Text(
                            text = "Lock your Windows session remotely with confirmation.",
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        Button(
                            onClick = { showLockDialog = true },
                            enabled = canSend,
                            colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Icon(Icons.Default.Lock, contentDescription = null)
                            Spacer(Modifier.width(8.dp))
                            Text("Lock Windows PC")
                        }
                    }
                }
            }
        }
    }
}
