package com.nexus.android.crosscontrol

import android.content.Intent
import android.os.Bundle
import android.provider.Settings
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.nexus.android.NexusApplication
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusStatusIndicator
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusTheme

/** Cross Control settings and per-device authorization screen. */
class CrossControlConsentActivity : ComponentActivity() {
    private val container get() = (application as NexusApplication).container

    private var displayedPeer by mutableStateOf<CrossControlPeer?>(null)
    private var hostName by mutableStateOf<String?>(null)
    private var serviceReady by mutableStateOf(false)
    private var authorized by mutableStateOf(false)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        refresh()
        setContent {
            NexusTheme {
                val semantic = LocalNexusSemanticColors.current
                val diag by CrossControlAccessibilityService.diagnostics.collectAsState()
                var showAdvanced by remember { mutableStateOf(false) }

                Surface(
                    modifier = Modifier.fillMaxSize(),
                    color = semantic.background
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxSize()
                            .statusBarsPadding()
                            .navigationBarsPadding()
                            .verticalScroll(rememberScrollState())
                            .padding(20.dp),
                        verticalArrangement = Arrangement.spacedBy(16.dp)
                    ) {
                        Text(
                            text = "Cross Control",
                            style = MaterialTheme.typography.headlineSmall,
                            fontWeight = FontWeight.SemiBold,
                            color = semantic.textPrimary
                        )
                        Text(
                            text = "Allow your paired Windows PC to move a pointer and perform gestures when you move its cursor past the configured screen edge. Nexus never reads screen content.",
                            style = MaterialTheme.typography.bodyMedium,
                            color = semantic.textSecondary
                        )

                        NexusCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(
                                    modifier = Modifier.weight(1f),
                                    verticalArrangement = Arrangement.spacedBy(4.dp)
                                ) {
                                    Text(
                                        text = "Allow mouse sharing",
                                        style = MaterialTheme.typography.titleSmall,
                                        color = semantic.textPrimary
                                    )
                                    Text(
                                        text = if (displayedPeer != null) {
                                            "Authorize ${hostName ?: "paired PC"} for edge switching and optional control during screen mirroring"
                                        } else {
                                            "Connect to a paired Windows PC to authorize"
                                        },
                                        style = MaterialTheme.typography.bodySmall,
                                        color = semantic.textSecondary
                                    )
                                }
                                Switch(
                                    checked = authorized,
                                    enabled = displayedPeer != null,
                                    onCheckedChange = { checked ->
                                        val peer = displayedPeer ?: return@Switch
                                        container.setCrossControlAuthorized(peer.id, checked)
                                        authorized = checked
                                    }
                                )
                            }
                        }

                        NexusCard {
                            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(
                                        text = "Paired PC",
                                        style = MaterialTheme.typography.labelLarge,
                                        color = semantic.textSecondary
                                    )
                                    NexusStatusIndicator(
                                        label = hostName ?: "Not connected",
                                        color = if (displayedPeer != null) semantic.success else semantic.offline
                                    )
                                }
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(
                                        text = "Accessibility service",
                                        style = MaterialTheme.typography.labelLarge,
                                        color = semantic.textSecondary
                                    )
                                    NexusStatusIndicator(
                                        label = if (serviceReady) "Enabled" else "Disabled",
                                        color = if (serviceReady) semantic.success else semantic.warning
                                    )
                                }
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(
                                        text = "Laptop keyboard",
                                        style = MaterialTheme.typography.labelLarge,
                                        color = semantic.textSecondary
                                    )
                                    NexusStatusIndicator(
                                        label = if (serviceReady) "Ready (Gboard stays active)" else "Needs Accessibility",
                                        color = if (serviceReady) semantic.success else semantic.textMuted
                                    )
                                }
                                Text(
                                    text = "Navigation: drag up from bottom pill for Recents/Home, right-click for Back, or use Alt+Tab (Recents) / Ctrl+H (Home). Emergency stop: STOP pill, phone lock, or Ctrl+Alt+Esc.",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = semantic.textMuted
                                )
                            }
                        }

                        if (!serviceReady) {
                            NexusSecondaryButton(
                                text = "Open Accessibility settings",
                                onClick = { startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)) },
                                modifier = Modifier.fillMaxWidth()
                            )
                        }

                        if (diag.armed) {
                            NexusSecondaryButton(
                                text = "Stop active control",
                                onClick = { CrossControlAccessibilityService.stop("user_manual_stop") },
                                modifier = Modifier.fillMaxWidth()
                            )
                        }

                        NexusCard {
                            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clickable { showAdvanced = !showAdvanced },
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(
                                        text = "Advanced diagnostics",
                                        style = MaterialTheme.typography.titleSmall,
                                        color = semantic.textPrimary
                                    )
                                    Text(
                                        text = if (showAdvanced) "Hide" else "Show",
                                        style = MaterialTheme.typography.labelMedium,
                                        color = semantic.accent
                                    )
                                }
                                AnimatedVisibility(visible = showAdvanced) {
                                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                        Text(
                                            text = "Service: ${if (diag.serviceAvailable || serviceReady) "Connected" else "Unavailable"} · Authorized: $authorized · Active: ${diag.armed} · Overlay: ${diag.cursorOverlayActive}",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = semantic.textSecondary
                                        )
                                        Text(
                                            text = "Events Rx: ${diag.receivedCount} · Accepted: ${diag.acceptedCount} · Rejected: ${diag.rejectedCount}",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = semantic.textSecondary
                                        )
                                        Text(
                                            text = "Last rejection: ${diag.lastRejectionReason}",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = semantic.textMuted
                                        )
                                        Text(
                                            text = "Last gesture: ${diag.lastGestureResult}",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = semantic.textMuted
                                        )
                                    }
                                }
                            }
                        }

                        NexusSecondaryButton(
                            text = "Done",
                            onClick = { finish() },
                            modifier = Modifier.fillMaxWidth()
                        )
                    }
                }
            }
        }
    }

    override fun onResume() {
        super.onResume()
        refresh()
    }

    private fun refresh() {
        val peer = runCatching { container.activeCrossControlPeer() }.getOrNull()
        displayedPeer = peer
        hostName = runCatching { container.crossControlHostName() }.getOrNull()
        serviceReady = CrossControlAccessibilityService.available()
        authorized = peer != null && runCatching { container.isCrossControlAuthorized(peer.id) }.getOrDefault(false)
    }
}
