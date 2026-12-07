package com.nexus.android

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.os.PersistableBundle
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.nexus.android.clipboard.AndroidClipboardProvider
import com.nexus.android.clipboard.ClipboardWriteResult
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class SmartClipboardInstrumentationTest {
    @Test
    fun ordinaryAppWritesFromBackgroundAndForegroundReadbackConfirmsIt() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val platform = context.getSystemService(ClipboardManager::class.java)!!
        val provider = AndroidClipboardProvider(context) {}
        val marker = "Nexus clipboard device test"

        ActivityScenario.launch(MainActivity::class.java).use { scenario ->
            awaitFocus(scenario)
            assertEquals(ClipboardWriteResult.APPLIED, provider.write("foreground test", canVerify = true))
            assertTrue(provider.read().fromNexus)
        }

        instrumentation.waitForIdleSync()
        assertEquals(ClipboardWriteResult.UNVERIFIED, provider.write(marker, canVerify = false))
        assertEquals("Background reads are restricted", null, provider.read().text)

        ActivityScenario.launch(MainActivity::class.java).use { scenario ->
            awaitFocus(scenario)
            val clip = provider.read()
            assertEquals(marker, clip.text)
            assertTrue(clip.fromNexus)

            val sensitive = ClipData.newPlainText("test", "sensitive test fixture")
            sensitive.description.extras = PersistableBundle().apply {
                putBoolean("android.content.extra.IS_SENSITIVE", true)
            }
            platform.setPrimaryClip(sensitive)
            assertTrue(provider.read().sensitive)
            assertEquals(null, provider.read().text)

            platform.setPrimaryClip(ClipData.newPlainText("test", marker))
            assertFalse(provider.read().fromNexus)
            assertEquals(marker, provider.read().text)
        }
    }

    private fun awaitFocus(scenario: ActivityScenario<MainActivity>) {
        val deadline = android.os.SystemClock.elapsedRealtime() + 5_000L
        do {
            var matched = false
            scenario.onActivity { matched = it.hasWindowFocus() }
            if (matched) return
            Thread.sleep(50)
        } while (android.os.SystemClock.elapsedRealtime() < deadline)
        error("Nexus window did not gain focus")
    }
}
