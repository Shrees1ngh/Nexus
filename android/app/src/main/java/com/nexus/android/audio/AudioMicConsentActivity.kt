package com.nexus.android.audio

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.content.ContextCompat

/**
 * Lightweight permission prompt activity used only when streaming phone microphone
 * is initiated while RECORD_AUDIO has not been granted yet.
 */
class AudioMicConsentActivity : ComponentActivity() {
    private var sessionId: String? = null
    private var token: String? = null
    private var wsUrl: String? = null

    private val audioPermLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        val sid = sessionId
        val tok = token
        val url = wsUrl
        if (granted && sid != null && tok != null && url != null) {
            val svcIntent = Intent(this, AudioBridgeService::class.java).apply {
                action = AudioBridgeService.ACTION_START_MIC_TO_PC
                putExtra(AudioBridgeService.EXTRA_SESSION_ID, sid)
                putExtra(AudioBridgeService.EXTRA_TOKEN, tok)
                putExtra(AudioBridgeService.EXTRA_WS_URL, url)
            }
            ContextCompat.startForegroundService(this, svcIntent)
        } else if (sid != null) {
            AudioBridgeController.sendState(sid, "denied", "Microphone permission denied on phone.")
            AudioBridgeController.reportLocalError("Microphone permission denied on phone.")
        }
        finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        sessionId = intent.getStringExtra(AudioBridgeService.EXTRA_SESSION_ID)
        token = intent.getStringExtra(AudioBridgeService.EXTRA_TOKEN)
        wsUrl = intent.getStringExtra(AudioBridgeService.EXTRA_WS_URL)

        if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            val sid = sessionId
            val tok = token
            val url = wsUrl
            if (sid != null && tok != null && url != null) {
                val svcIntent = Intent(this, AudioBridgeService::class.java).apply {
                    action = AudioBridgeService.ACTION_START_MIC_TO_PC
                    putExtra(AudioBridgeService.EXTRA_SESSION_ID, sid)
                    putExtra(AudioBridgeService.EXTRA_TOKEN, tok)
                    putExtra(AudioBridgeService.EXTRA_WS_URL, url)
                }
                ContextCompat.startForegroundService(this, svcIntent)
            }
            setResult(Activity.RESULT_OK)
            finish()
            return
        }

        audioPermLauncher.launch(Manifest.permission.RECORD_AUDIO)
    }
}
