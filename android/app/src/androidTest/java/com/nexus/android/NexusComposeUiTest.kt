package com.nexus.android

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.protocol.FileTransferDirection
import com.nexus.android.protocol.FileTransferState
import com.nexus.android.storage.ThemeMode
import com.nexus.android.transfers.TransferHistoryEntry
import com.nexus.android.ui.navigation.NexusAppShell
import com.nexus.android.ui.state.HostStatusCategory
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.state.StartupState
import com.nexus.android.ui.state.TrustedHostUiItem
import com.nexus.android.ui.theme.NexusTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test

class NexusComposeUiTest {
    @get:Rule
    val composeRule = createComposeRule()

    @Test
    fun fiveTabNavigationAndDeviceManagementAndFilesWork() {
        var forgottenId: String? = null
        val offlineHost = TrustedHostUiItem(
            hostDeviceId = "host-1",
            hostName = "Workstation PC",
            tlsCertSha256 = "AA".repeat(32),
            endpoints = listOf("wss://192.168.1.20:5443/ws"),
            discoveredEndpoints = emptyList(),
            pairedAtUtc = "2026-11-28T10:00:00Z",
            revokedAtUtc = null,
            isPreferred = true,
            isSelected = false,
            statusCategory = HostStatusCategory.TRUSTED_OFFLINE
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
                        trustedHosts = listOf(offlineHost),
                        transferHistory = listOf(
                            TransferHistoryEntry(
                                "test-transfer",
                                "example.pdf",
                                1234,
                                FileTransferDirection.AndroidToWindows,
                                "host-1",
                                "Workstation PC",
                                "2026-12-03T09:00:00Z",
                                FileTransferState.Completed
                            )
                        )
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
                    onClearLogs = {},
                    onBuildDiagnosticsExport = { "" }
                )
            }
        }

        // Home hero & 5 tabs
        composeRule.onNodeWithText("Workstation PC").assertIsDisplayed()
        composeRule.onNodeWithText("Files").performClick()
        composeRule.onNodeWithText("Choose files").assertIsNotEnabled()
        composeRule.onNodeWithText("example.pdf").performScrollTo().assertIsDisplayed()

        // Clipboard tab
        composeRule.onNodeWithText("Clipboard").performClick()
        composeRule.onNodeWithText("Send clipboard").assertIsNotEnabled()

        // Tools tab
        composeRule.onNodeWithText("Tools").performClick()
        composeRule.onNodeWithText("Remote interaction").assertIsDisplayed()

        // Settings -> My devices -> Remove confirmation
        composeRule.onNodeWithText("Settings").performClick()
        composeRule.onNodeWithText("My devices").performClick()
        composeRule.onNodeWithText("Workstation PC").assertIsDisplayed()
        composeRule.onNodeWithTag("host_status_badge_host-1").assertIsDisplayed()
        composeRule.onNodeWithText("Details").performClick()
        composeRule.onNodeWithText("Remove device").performScrollTo().performClick()
        composeRule.onNodeWithText("Remove \"Workstation PC\"?").assertIsDisplayed()
        composeRule.onNodeWithText("Remove Device").performClick()
        assertEquals("host-1", forgottenId)
    }

    @Test
    fun onboardingHidesBottomNavigationAndDismissesCleanly() {
        var dismissed = false
        composeRule.setContent {
            NexusTheme(themeMode = ThemeMode.DARK) {
                NexusAppShell(
                    state = NexusUiState(
                        startupState = StartupState.NEEDS_ONBOARDING,
                        isInitialStateRestored = true
                    ),
                    onConnectHost = {},
                    onDisconnect = {},
                    onTogglePreferred = { _, _ -> },
                    onForgetHost = {},
                    onAutoConnectChanged = {},
                    onThemeModeChanged = {},
                    onDismissOnboarding = { dismissed = true },
                    onSubmitRawPayload = { false },
                    onClearPairingFeedback = {},
                    onRefreshDiscovery = {},
                    onSendPing = {},
                    onClearLogs = {},
                    onBuildDiagnosticsExport = { "" }
                )
            }
        }

        composeRule.onNodeWithText("Pair with Windows PC").assertIsDisplayed()
        composeRule.onNodeWithText("Files").assertDoesNotExist()
        composeRule.onNodeWithText("Clipboard").assertDoesNotExist()
        composeRule.onNodeWithText("Tools").assertDoesNotExist()
        composeRule.onNodeWithText("Settings").assertDoesNotExist()

        composeRule.onNodeWithText("Explore app first").performClick()
        assertEquals(true, dismissed)
    }
}
