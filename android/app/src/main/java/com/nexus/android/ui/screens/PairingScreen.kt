package com.nexus.android.ui.screens

import android.Manifest
import android.content.pm.PackageManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.nexus.android.ui.QrScannerScreen
import com.nexus.android.ui.components.NexusCapabilityBanner
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusErrorBanner
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens

@Composable
fun PairingScreen(
    state: NexusUiState,
    onSubmitRawPayload: (String) -> Boolean,
    onClearFeedback: () -> Unit,
    onDone: () -> Unit,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current

    var showScanner by rememberSaveable { mutableStateOf(false) }
    var permissionDenied by rememberSaveable { mutableStateOf(false) }
    var manualJson by remember { mutableStateOf("") }

    DisposableEffect(Unit) {
        onDispose {
            manualJson = ""
            onClearFeedback()
        }
    }

    val cameraPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            permissionDenied = false
            showScanner = true
        } else {
            permissionDenied = true
        }
    }

    if (showScanner) {
        QrScannerScreen(
            onQrScanned = { raw ->
                showScanner = false
                if (onSubmitRawPayload(raw)) {
                    onDone()
                }
            },
            onCancel = { showScanner = false }
        )
        return
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .imePadding()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = NexusTokens.Space16),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        if (state.pairingFeedback != null) {
            if (state.pairingFeedback.startsWith("Invalid")) {
                NexusErrorBanner(
                    title = "Pairing could not start",
                    message = state.pairingFeedback
                )
            } else {
                NexusCapabilityBanner(
                    title = "Pairing",
                    detail = state.pairingFeedback
                )
            }
        }

        NexusCard {
            Text(
                text = "Scan QR code",
                style = MaterialTheme.typography.titleMedium,
                color = semantic.textPrimary
            )
            Text(
                text = "Open Nexus Desktop on your Windows PC, select Pair new device, and scan the QR code.",
                style = MaterialTheme.typography.bodyMedium,
                color = semantic.textSecondary
            )
            if (permissionDenied) {
                Text(
                    text = "Camera permission was denied. Grant it in system settings or paste the pairing payload below.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.warning
                )
            }
            NexusPrimaryButton(
                text = "Open camera scanner",
                icon = NexusIcons.Qr,
                onClick = {
                    val hasCam = ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) ==
                        PackageManager.PERMISSION_GRANTED
                    if (hasCam) {
                        showScanner = true
                    } else {
                        cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
                    }
                },
                modifier = Modifier.fillMaxWidth()
            )
        }

        NexusCard {
            Text(
                text = "Manual pairing fallback",
                style = MaterialTheme.typography.titleMedium,
                color = semantic.textPrimary
            )
            Text(
                text = "Paste a Nexus JSON pairing payload if the camera is unavailable. The input clears automatically after submission.",
                style = MaterialTheme.typography.bodySmall,
                color = semantic.textSecondary
            )
            OutlinedTextField(
                value = manualJson,
                onValueChange = { manualJson = it },
                label = { Text("Pairing JSON payload") },
                shape = RoundedCornerShape(NexusTokens.SearchCornerRadius),
                colors = OutlinedTextFieldDefaults.colors(
                    focusedContainerColor = semantic.secondarySurface,
                    unfocusedContainerColor = semantic.secondarySurface,
                    focusedBorderColor = semantic.accent,
                    unfocusedBorderColor = semantic.cardBorder,
                    focusedTextColor = semantic.textPrimary,
                    unfocusedTextColor = semantic.textPrimary
                ),
                modifier = Modifier.fillMaxWidth(),
                minLines = 3,
                maxLines = 5
            )
            NexusSecondaryButton(
                text = "Pair using payload",
                enabled = manualJson.isNotBlank(),
                onClick = {
                    val payload = manualJson
                    manualJson = ""
                    if (onSubmitRawPayload(payload)) {
                        onDone()
                    }
                },
                modifier = Modifier.fillMaxWidth()
            )
        }
    }
}
