package com.nexus.android

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.assertTextEquals
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performScrollToNode
import androidx.compose.ui.test.hasScrollToIndexAction
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.performClick
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.storage.ThemeMode
import com.nexus.android.ui.navigation.NexusAppShell
import com.nexus.android.ui.state.HostStatusCategory
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.TrustedHostUiItem
import com.nexus.android.ui.theme.NexusTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test

class NexusComposeUiTest {
    @get:Rule
    val composeRule = createComposeRule()

    @Test
    fun navigationAndForgetConfirmationAndRevokedDisabledWork() {
        var forgottenId: String? = null
        val revokedHost = TrustedHostUiItem(
            hostDeviceId = "revoked-host-1",
            hostName = "Revoked PC",
            tlsCertSha256 = "AA".repeat(32),
            endpoints = listOf("wss://192.168.1.20:5443/ws"),
            discoveredEndpoints = emptyList(),
            pairedAtUtc = "2026-11-28T10:00:00Z",
            revokedAtUtc = "2026-11-28T11:00:00Z",
            isPreferred = false,
            isSelected = false,
            statusCategory = HostStatusCategory.REVOKED
        )

        composeRule.setContent {
            NexusTheme(themeMode = ThemeMode.DARK) {
                NexusAppShell(
                    state = NexusUiState(
                        localDeviceId = "android-1",
                        localDeviceName = "Motorola",
                        connectionState = ConnectionState.Disconnected,
                        friendlyStatusTitle = "Disconnected",
                        friendlyStatusSubtitle = "Ready to connect.",
                        trustedHosts = listOf(revokedHost),
                        transferHistory = listOf(com.nexus.android.transfers.TransferHistoryEntry(
                            "test-transfer", "example.pdf", 1234, com.nexus.android.protocol.FileTransferDirection.AndroidToWindows,
                            "host", "My PC", "2026-12-03T09:00:00Z", com.nexus.android.protocol.FileTransferState.Completed
                        ))
                    ),
                    onConnectHost = {},
                    onDisconnect = {},
                    onTogglePreferred = { _, _ -> },
                    onForgetHost = { forgottenId = it },
                    onAutoConnectChanged = {},
                    onThemeModeChanged = {},
                    onSubmitRawPayload = { false },
                    onClearPairingFeedback = {},
                    onRefreshDiscovery = {},
                    onSendPing = {},
                    onSendDiagnosticMessage = { false },
                    onClearLogs = {},
                    onBuildDiagnosticsExport = { "" }
                )
            }
        }

        composeRule.onNodeWithText("Pair a PC").assertIsDisplayed()
        composeRule.onNodeWithText("Choose files").assertDoesNotExist()
        composeRule.onNodeWithText("example.pdf").assertDoesNotExist()
        composeRule.onNodeWithText("Files").performClick()
        composeRule.onNodeWithText("Choose files").performScrollTo().assertIsNotEnabled()
        composeRule.onNodeWithText("History").performClick()
        composeRule.onNodeWithText("example.pdf").assertIsDisplayed()
        composeRule.onNodeWithText("Home").performClick()
        composeRule.onNodeWithText("File transfers").performScrollTo().performClick()
        composeRule.onNodeWithText("Choose files").assertIsNotEnabled()

        // Navigate to Devices
        composeRule.onNodeWithText("Devices").performClick()
        composeRule.onNodeWithText("Revoked PC").assertIsDisplayed()
        composeRule.onNodeWithTag("host_status_badge_revoked-host-1")
            .assertIsDisplayed()
            .assertTextEquals("Revoked")
        composeRule.onNodeWithTag("host_connect_button_revoked-host-1")
            .assertIsDisplayed()
            .assertIsNotEnabled()

        // Forget requires confirmation
        composeRule.onNodeWithText("Forget").performClick()
        composeRule.onNodeWithText("Forget \"Revoked PC\"?").assertIsDisplayed()
        composeRule.onNodeWithText("Forget Device").performClick()
        assertEquals("revoked-host-1", forgottenId)

        // Navigate to Settings -> Diagnostics
        composeRule.onNodeWithText("Settings").performClick()
        composeRule.onNodeWithText("Open Advanced & Diagnostics").performScrollTo().performClick()
        composeRule.onNode(hasScrollToIndexAction()).performScrollToNode(hasText("Send Ping"))
        composeRule.onNodeWithText("Send Ping").assertIsNotEnabled()
    }
}
