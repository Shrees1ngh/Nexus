package com.nexus.android.ui.screens

import android.Manifest
import android.content.pm.PackageManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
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
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors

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
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        if (state.pairingFeedback != null) {
            NexusCard {
                Text(
                    text = state.pairingFeedback,
                    style = MaterialTheme.typography.bodyMedium,
                    color = if (state.pairingFeedback.startsWith("Invalid")) semantic.danger else MaterialTheme.colorScheme.primary
                )
            }
        }

        NexusCard {
            Text(
                text = "Scan QR Code",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = "Open Nexus Desktop on your Windows PC, click Pair New Device, and scan the QR code.",
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            if (permissionDenied) {
                Text(
                    text = "Camera permission was denied. You can grant it in system settings or paste the pairing payload manually below.",
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.warning
                )
            }
            Button(
                onClick = {
                    val hasCam = ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) ==
                        PackageManager.PERMISSION_GRANTED
                    if (hasCam) {
                        showScanner = true
                    } else {
                        cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
                    }
                },
                modifier = Modifier
                    .fillMaxWidth()
                    .heightIn(min = 48.dp)
            ) {
                Text("Open Camera Scanner")
            }
        }

        NexusCard {
            Text(
                text = "Manual Pairing Fallback",
                style = MaterialTheme.typography.titleMedium
            )
            Text(
                text = "Paste a Nexus JSON pairing payload if the camera is unavailable. The input is cleared automatically after submission.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            OutlinedTextField(
                value = manualJson,
                onValueChange = { manualJson = it },
                label = { Text("Pairing JSON Payload") },
                modifier = Modifier.fillMaxWidth(),
                minLines = 3,
                maxLines = 5
            )
            OutlinedButton(
                enabled = manualJson.isNotBlank(),
                onClick = {
                    val payload = manualJson
                    manualJson = ""
                    if (onSubmitRawPayload(payload)) {
                        onDone()
                    }
                },
                modifier = Modifier
                    .fillMaxWidth()
                    .heightIn(min = 48.dp)
            ) {
                Text("Pair Using Payload")
            }
        }
    }
}
