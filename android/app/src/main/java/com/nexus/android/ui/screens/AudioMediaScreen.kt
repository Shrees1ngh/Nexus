package com.nexus.android.ui.screens

import android.Manifest
import android.content.pm.PackageManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.nexus.android.audio.AudioBridgeController
import com.nexus.android.audio.AudioBridgeProtocol
import com.nexus.android.audio.AudioBridgeUiState
import com.nexus.android.pcremote.PcRemoteController
import com.nexus.android.pcremote.PcRemoteUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens
import kotlin.math.roundToInt

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AudioMediaScreen(
    isConnected: Boolean,
    audioState: AudioBridgeUiState,
    pcRemoteState: PcRemoteUiState,
    pcRemoteController: PcRemoteController?,
    initialMode: String? = null,
    onNavigateBack: () -> Unit,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    var volumeSlider by remember(pcRemoteState.volumePercent) {
        mutableFloatStateOf(pcRemoteState.volumePercent.toFloat())
    }

    val micPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            AudioBridgeController.requestStartFromPhone(AudioBridgeProtocol.MODE_MIC_TO_PC)
        } else {
            AudioBridgeController.reportLocalError("Microphone permission is required for Phone microphone.")
        }
    }

    fun startOrStopMode(mode: String) {
        if (!isConnected) return
        if (audioState.mode == mode && (audioState.isActive || audioState.isConnecting)) {
            AudioBridgeController.requestStopFromPhone()
            return
        }
        if (mode == AudioBridgeProtocol.MODE_MIC_TO_PC) {
            val granted = ContextCompat.checkSelfPermission(
                context,
                Manifest.permission.RECORD_AUDIO
            ) == PackageManager.PERMISSION_GRANTED
            if (!granted) {
                micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                return
            }
        }
        AudioBridgeController.requestStartFromPhone(mode)
    }

    Scaffold(
        modifier = modifier.fillMaxSize(),
        containerColor = Color.Transparent,
        topBar = {
            TopAppBar(
                title = { Text("Sound & audio", fontWeight = FontWeight.SemiBold) },
                colors = TopAppBarDefaults.topAppBarColors(
                    containerColor = Color.Transparent,
                    titleContentColor = semantic.textPrimary
                ),
                navigationIcon = {
                    IconButton(onClick = onNavigateBack) {
                        Icon(NexusIcons.ChevronLeft, contentDescription = "Back", tint = semantic.textPrimary)
                    }
                },
                actions = {
                    val badgeColor = when {
                        audioState.isActive -> semantic.success
                        audioState.isConnecting -> semantic.accent
                        !isConnected -> semantic.offline
                        else -> semantic.textSecondary
                    }
                    val badgeText = when {
                        audioState.isActive -> "Live"
                        audioState.isConnecting -> "Starting"
                        !isConnected -> "Offline"
                        else -> "Ready"
                    }
                    Surface(
                        color = semantic.cardBackground,
                        shape = RoundedCornerShape(999.dp),
                        border = BorderStroke(1.dp, semantic.borderStrong),
                        modifier = Modifier.padding(end = 12.dp)
                    ) {
                        Row(
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 5.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            Box(
                                modifier = Modifier
                                    .size(7.dp)
                                    .clip(CircleShape)
                                    .background(badgeColor)
                            )
                            Text(badgeText, style = MaterialTheme.typography.labelMedium, color = semantic.textPrimary)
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
                .verticalScroll(rememberScrollState())
                .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            if (!isConnected) {
                Surface(
                    shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
                    color = semantic.cardBackground,
                    border = BorderStroke(1.dp, semantic.cardBorder)
                ) {
                    Text(
                        text = "Connect to your paired Windows PC on Wi-Fi to stream audio or microphone.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = semantic.textSecondary,
                        modifier = Modifier.padding(16.dp)
                    )
                }
            }

            if (audioState.isActive || audioState.isConnecting) {
                val activeTitle = when (audioState.mode) {
                    AudioBridgeProtocol.MODE_PC_TO_PHONE -> "PC audio on phone"
                    AudioBridgeProtocol.MODE_PHONE_TO_PC -> "Phone audio on PC"
                    AudioBridgeProtocol.MODE_MIC_TO_PC -> "Phone microphone live"
                    else -> "Audio bridge active"
                }
                val activeSub = when (audioState.mode) {
                    AudioBridgeProtocol.MODE_PC_TO_PHONE -> "Windows playback → Phone speakers (48 kHz PCM)"
                    AudioBridgeProtocol.MODE_PHONE_TO_PC -> "Android app audio → PC speakers (48 kHz PCM)"
                    AudioBridgeProtocol.MODE_MIC_TO_PC -> "Phone mic input → PC speakers (/ws/audio)"
                    else -> "Encrypted audio channel active"
                }
                Surface(
                    shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
                    color = semantic.selectedBackground,
                    border = BorderStroke(1.dp, semantic.accent)
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            AudioWaveBadge(active = audioState.isActive)
                            Column(modifier = Modifier.weight(1f)) {
                                Text(activeTitle, style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
                                Text(activeSub, style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)
                            }
                        }
                        OutlinedButton(
                            onClick = { AudioBridgeController.requestStopFromPhone() },
                            modifier = Modifier.fillMaxWidth(),
                            colors = ButtonDefaults.outlinedButtonColors(contentColor = MaterialTheme.colorScheme.error),
                            border = BorderStroke(1.dp, MaterialTheme.colorScheme.error.copy(alpha = 0.55f))
                        ) {
                            Icon(NexusIcons.Stop, contentDescription = null, modifier = Modifier.size(16.dp))
                            Spacer(Modifier.width(8.dp))
                            Text("Stop audio stream")
                        }
                    }
                }
            }

            if (!audioState.error.isNullOrBlank()) {
                Surface(
                    shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
                    color = MaterialTheme.colorScheme.errorContainer.copy(alpha = 0.35f),
                    border = BorderStroke(1.dp, MaterialTheme.colorScheme.error.copy(alpha = 0.45f))
                ) {
                    Text(
                        text = audioState.error,
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textPrimary,
                        modifier = Modifier.fillMaxWidth().padding(14.dp)
                    )
                }
            }

            AudioModeCard(
                title = "PC audio on phone",
                subtitle = "Use your phone speaker or headphones as a wireless PC audio output.",
                icon = NexusIcons.Headphones,
                isActive = audioState.isActive && audioState.mode == AudioBridgeProtocol.MODE_PC_TO_PHONE,
                isConnecting = audioState.isConnecting && audioState.mode == AudioBridgeProtocol.MODE_PC_TO_PHONE,
                isHighlighted = initialMode == AudioBridgeProtocol.MODE_PC_TO_PHONE,
                enabled = isConnected,
                onClick = { startOrStopMode(AudioBridgeProtocol.MODE_PC_TO_PHONE) }
            )

            AudioModeCard(
                title = "Phone audio on PC",
                subtitle = "Forward Android media playback directly to your Windows PC speakers.",
                icon = NexusIcons.Volume,
                isActive = audioState.isActive && audioState.mode == AudioBridgeProtocol.MODE_PHONE_TO_PC,
                isConnecting = audioState.isConnecting && audioState.mode == AudioBridgeProtocol.MODE_PHONE_TO_PC,
                isHighlighted = initialMode == AudioBridgeProtocol.MODE_PHONE_TO_PC,
                enabled = isConnected,
                onClick = { startOrStopMode(AudioBridgeProtocol.MODE_PHONE_TO_PC) }
            )

            AudioModeCard(
                title = "Phone microphone",
                subtitle = "Send live microphone audio over encrypted /ws/audio to Windows PC speakers.",
                icon = NexusIcons.Microphone,
                isActive = audioState.isActive && audioState.mode == AudioBridgeProtocol.MODE_MIC_TO_PC,
                isConnecting = audioState.isConnecting && audioState.mode == AudioBridgeProtocol.MODE_MIC_TO_PC,
                isHighlighted = initialMode == AudioBridgeProtocol.MODE_MIC_TO_PC,
                enabled = isConnected,
                onClick = { startOrStopMode(AudioBridgeProtocol.MODE_MIC_TO_PC) }
            )

            if (pcRemoteController != null && isConnected && pcRemoteState.isEnabledOnPc) {
                Surface(
                    shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
                    color = semantic.cardBackground,
                    border = BorderStroke(1.dp, semantic.cardBorder)
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(10.dp)
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text("PC master volume", style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                            Text(
                                if (pcRemoteState.isMuted) "Muted" else "${volumeSlider.roundToInt()}%",
                                style = MaterialTheme.typography.labelLarge,
                                color = semantic.accent
                            )
                        }
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            IconButton(onClick = { pcRemoteController.toggleMute() }) {
                                Icon(
                                    if (pcRemoteState.isMuted) NexusIcons.VolumeMute else NexusIcons.Volume,
                                    contentDescription = "Mute toggle",
                                    tint = semantic.textPrimary
                                )
                            }
                            Slider(
                                value = volumeSlider,
                                onValueChange = { volumeSlider = it },
                                onValueChangeFinished = { pcRemoteController.setVolume(volumeSlider.roundToInt()) },
                                valueRange = 0f..100f,
                                modifier = Modifier.weight(1f)
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun AudioModeCard(
    title: String,
    subtitle: String,
    icon: ImageVector,
    isActive: Boolean,
    isConnecting: Boolean,
    isHighlighted: Boolean,
    enabled: Boolean,
    onClick: () -> Unit
) {
    val semantic = LocalNexusSemanticColors.current
    Surface(
        shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
        color = when {
            isActive -> semantic.selectedBackground
            isHighlighted -> semantic.deviceSurface
            else -> semantic.cardBackground
        },
        border = BorderStroke(
            1.dp,
            when {
                isActive -> semantic.accent
                isHighlighted -> semantic.borderStrong
                else -> semantic.cardBorder
            }
        ),
        modifier = Modifier.fillMaxWidth()
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Box(
                modifier = Modifier
                    .size(42.dp)
                    .clip(RoundedCornerShape(11.dp))
                    .background(if (isActive) semantic.accent.copy(alpha = 0.2f) else semantic.deviceSurface),
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    imageVector = icon,
                    contentDescription = null,
                    tint = if (isActive) semantic.accent else semantic.textPrimary,
                    modifier = Modifier.size(20.dp)
                )
            }
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(title, style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary, maxLines = 1, overflow = TextOverflow.Ellipsis)
                Text(subtitle, style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary, maxLines = 2, overflow = TextOverflow.Ellipsis)
            }
            Button(
                onClick = onClick,
                enabled = enabled && !isConnecting,
                colors = if (isActive) {
                    ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error)
                } else {
                    ButtonDefaults.buttonColors(containerColor = semantic.accent, contentColor = Color(0xFF141617))
                },
                shape = RoundedCornerShape(10.dp)
            ) {
                Text(
                    when {
                        isConnecting -> "..."
                        isActive -> "Stop"
                        else -> "Start"
                    },
                    fontWeight = FontWeight.SemiBold
                )
            }
        }
    }
}

@Composable
private fun AudioWaveBadge(active: Boolean) {
    val semantic = LocalNexusSemanticColors.current
    val transition = rememberInfiniteTransition(label = "audio_wave")
    val bar1 by if (active) {
        transition.animateFloat(
            initialValue = 0.35f,
            targetValue = 1.0f,
            animationSpec = infiniteRepeatable(tween(420, easing = FastOutSlowInEasing), RepeatMode.Reverse),
            label = "b1"
        )
    } else remember { mutableFloatStateOf(0.5f) }
    val bar2 by if (active) {
        transition.animateFloat(
            initialValue = 0.9f,
            targetValue = 0.3f,
            animationSpec = infiniteRepeatable(tween(510, easing = FastOutSlowInEasing), RepeatMode.Reverse),
            label = "b2"
        )
    } else remember { mutableFloatStateOf(0.5f) }
    val bar3 by if (active) {
        transition.animateFloat(
            initialValue = 0.45f,
            targetValue = 0.95f,
            animationSpec = infiniteRepeatable(tween(370, easing = FastOutSlowInEasing), RepeatMode.Reverse),
            label = "b3"
        )
    } else remember { mutableFloatStateOf(0.5f) }

    Box(
        modifier = Modifier
            .size(40.dp)
            .clip(RoundedCornerShape(11.dp))
            .background(semantic.accent.copy(alpha = 0.18f)),
        contentAlignment = Alignment.Center
    ) {
        Row(
            horizontalArrangement = Arrangement.spacedBy(3.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            listOf(bar1, bar2, bar3).forEach { frac ->
                Box(
                    modifier = Modifier
                        .width(4.dp)
                        .height((18f * frac).dp)
                        .clip(RoundedCornerShape(2.dp))
                        .background(semantic.accent)
                )
            }
        }
    }
}
