package com.nexus.android.crosscontrol

import android.inputmethodservice.InputMethodService
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.KeyEvent
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import android.graphics.Color
import android.view.Gravity
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull

/**
 * Minimal, privacy-preserving InputMethodService for Cross Control keyboard sharing.
 * Only accepts keystrokes when Cross Control is actively armed for the current peer.
 */
class CrossControlInputMethodService : InputMethodService() {
    companion object {
        @Volatile private var instance: CrossControlInputMethodService? = null
        fun isActive(): Boolean = instance != null

        fun deliverKey(peer: CrossControlPeer, payload: JsonElement?) {
            val svc = instance ?: return
            if (!CrossControlAccessibilityService.isArmedFor(peer)) return
            svc.main.post { svc.handleKey(peer, payload) }
        }
    }

    private val main = Handler(Looper.getMainLooper())

    override fun onCreate() {
        super.onCreate()
        instance = this
    }

    override fun onDestroy() {
        if (instance === this) instance = null
        super.onDestroy()
    }

    override fun onCreateInputView(): View {
        val d = resources.displayMetrics.density
        return LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setBackgroundColor(Color.rgb(20, 22, 23))
            val padH = (16 * d).toInt()
            val padV = (10 * d).toInt()
            setPadding(padH, padV, padH, padV)
            addView(TextView(context).apply {
                text = "Nexus Cross Control Keyboard · Type on your laptop"
                setTextColor(Color.rgb(213, 218, 149))
                textSize = 13f
            })
        }
    }

    override fun onEvaluateInputViewShown(): Boolean {
        super.onEvaluateInputViewShown()
        return CrossControlAccessibilityService.isArmed()
    }

    private fun handleKey(peer: CrossControlPeer, payload: JsonElement?) {
        if (!CrossControlAccessibilityService.isArmedFor(peer)) return
        val ic = currentInputConnection ?: return
        val obj = payload as? JsonObject ?: return
        val kind = (obj["kind"] as? JsonPrimitive)?.takeIf { it.isString }?.content ?: return
        val ctrl = (obj["ctrl"] as? JsonPrimitive)?.booleanOrNull == true
        val shift = (obj["shift"] as? JsonPrimitive)?.booleanOrNull == true
        val alt = (obj["alt"] as? JsonPrimitive)?.booleanOrNull == true

        when (kind) {
            "text" -> {
                val text = (obj["text"] as? JsonPrimitive)?.takeIf { it.isString }?.content ?: return
                if (text.isEmpty() || text.length > 64) return
                ic.commitText(text, 1)
            }
            "key" -> {
                val key = (obj["key"] as? JsonPrimitive)?.takeIf { it.isString }?.content ?: return
                val keyCode = mapKeyCode(key) ?: return
                var meta = 0
                if (ctrl) meta = meta or KeyEvent.META_CTRL_ON or KeyEvent.META_CTRL_LEFT_ON
                if (shift) meta = meta or KeyEvent.META_SHIFT_ON or KeyEvent.META_SHIFT_LEFT_ON
                if (alt) meta = meta or KeyEvent.META_ALT_ON or KeyEvent.META_ALT_LEFT_ON
                val now = SystemClock.uptimeMillis()
                ic.sendKeyEvent(KeyEvent(now, now, KeyEvent.ACTION_DOWN, keyCode, 0, meta))
                ic.sendKeyEvent(KeyEvent(now, now, KeyEvent.ACTION_UP, keyCode, 0, meta))
            }
        }
    }

    private fun mapKeyCode(key: String): Int? = when (key) {
        "enter" -> KeyEvent.KEYCODE_ENTER
        "backspace" -> KeyEvent.KEYCODE_DEL
        "delete" -> KeyEvent.KEYCODE_FORWARD_DEL
        "tab" -> KeyEvent.KEYCODE_TAB
        "escape" -> KeyEvent.KEYCODE_ESCAPE
        "space" -> KeyEvent.KEYCODE_SPACE
        "up" -> KeyEvent.KEYCODE_DPAD_UP
        "down" -> KeyEvent.KEYCODE_DPAD_DOWN
        "left" -> KeyEvent.KEYCODE_DPAD_LEFT
        "right" -> KeyEvent.KEYCODE_DPAD_RIGHT
        "home" -> KeyEvent.KEYCODE_MOVE_HOME
        "end" -> KeyEvent.KEYCODE_MOVE_END
        "page_up" -> KeyEvent.KEYCODE_PAGE_UP
        "page_down" -> KeyEvent.KEYCODE_PAGE_DOWN
        "a" -> KeyEvent.KEYCODE_A
        "c" -> KeyEvent.KEYCODE_C
        "v" -> KeyEvent.KEYCODE_V
        "x" -> KeyEvent.KEYCODE_X
        "z" -> KeyEvent.KEYCODE_Z
        else -> null
    }
}
