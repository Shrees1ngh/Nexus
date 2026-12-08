package com.nexus.android.clipboard

import android.content.Intent
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.Gravity
import android.view.WindowManager
import android.widget.Toast
import androidx.activity.ComponentActivity
import com.nexus.android.NexusApplication

/**
 * Lightweight, translucent, focusable activity used by the Quick Settings tile,
 * notification action, and ACTION_PROCESS_TEXT to read the Android clipboard only
 * after obtaining actual window focus, or to forward explicitly selected text.
 */
class ClipboardSendActivity : ComponentActivity() {
    private val mainHandler = Handler(Looper.getMainLooper())
    private var completed = false
    private var waitingForFocus = false
    private val focusTimeoutRunnable = Runnable {
        if (!completed && waitingForFocus) {
            finishWithToast("Could not obtain focus to read Android clipboard.")
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        disableTransitions()
        super.onCreate(savedInstanceState)

        window.setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
        window.clearFlags(WindowManager.LayoutParams.FLAG_DIM_BEHIND)
        window.setLayout(1, 1)
        window.setGravity(Gravity.TOP or Gravity.START)

        val container = (application as? NexusApplication)?.container
        if (container == null) {
            finish()
            return
        }

        if (intent?.action == Intent.ACTION_PROCESS_TEXT) {
            val selected = intent.getCharSequenceExtra(Intent.EXTRA_PROCESS_TEXT)?.toString()
            if (selected.isNullOrEmpty()) {
                finishWithToast("No selected text to send.")
                return
            }
            val (_, message) = container.sendExplicitClipboardText(selected)
            finishWithToast(message)
            return
        }

        waitingForFocus = true
        mainHandler.postDelayed(focusTimeoutRunnable, 2000L)
        if (hasWindowFocus()) {
            performFocusedRead()
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus && waitingForFocus && !completed) {
            performFocusedRead()
        }
    }

    override fun onDestroy() {
        mainHandler.removeCallbacks(focusTimeoutRunnable)
        super.onDestroy()
    }

    private fun performFocusedRead() {
        val container = (application as? NexusApplication)?.container ?: run {
            finish()
            return
        }
        waitingForFocus = false
        mainHandler.removeCallbacks(focusTimeoutRunnable)
        container.setForeground(true)
        container.setWindowFocus(true)
        val (_, message) = container.sendCurrentClipboard()
        finishWithToast(message)
    }

    private fun finishWithToast(message: String) {
        if (completed) return
        completed = true
        Toast.makeText(applicationContext, message, Toast.LENGTH_SHORT).show()
        finish()
        disableTransitions()
    }

    private fun disableTransitions() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            overrideActivityTransition(OVERRIDE_TRANSITION_OPEN, 0, 0)
            overrideActivityTransition(OVERRIDE_TRANSITION_CLOSE, 0, 0)
        } else {
            @Suppress("DEPRECATION")
            overridePendingTransition(0, 0)
        }
    }
}
