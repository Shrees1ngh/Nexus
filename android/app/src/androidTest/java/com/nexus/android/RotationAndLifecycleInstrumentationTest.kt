package com.nexus.android

import android.content.pm.ActivityInfo
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Assert.assertSame
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class RotationAndLifecycleInstrumentationTest {
    @get:Rule
    val composeRule = createEmptyComposeRule()

    @Test
    fun activityRecreatePreservesContainerAndNavigationAcrossScreens() {
        ActivityScenario.launch(MainActivity::class.java).use { scenario ->
            var initialContainer: Any? = null
            scenario.onActivity { activity ->
                initialContainer = (activity.application as NexusApplication).container
            }

            composeRule.onNodeWithText("Nexus").assertIsDisplayed()

            // Navigate to Settings and recreate (simulating configuration change)
            composeRule.onNodeWithText("Settings").performClick()
            composeRule.onNodeWithText("Appearance").assertIsDisplayed()

            scenario.recreate()
            composeRule.waitForIdle()

            scenario.onActivity { activity ->
                assertSame(initialContainer, (activity.application as NexusApplication).container)
            }
            composeRule.onNodeWithText("Appearance").assertIsDisplayed()

            // Switch theme while recreated and rotate orientation
            composeRule.onNodeWithText("Dark").performClick()
            scenario.onActivity { it.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE }
            composeRule.waitForIdle()
            composeRule.onNodeWithText("Appearance").assertIsDisplayed()

            scenario.onActivity { it.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_PORTRAIT }
            composeRule.waitForIdle()
            composeRule.onNodeWithText("Appearance").assertIsDisplayed()

            // Navigate to Devices and Diagnostics across recreation
            composeRule.onNodeWithText("Devices").performClick()
            scenario.recreate()
            composeRule.waitForIdle()
            composeRule.onNodeWithText("My Devices").assertIsDisplayed()
        }
    }
}
