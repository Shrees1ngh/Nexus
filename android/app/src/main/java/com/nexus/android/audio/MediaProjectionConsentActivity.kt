package com.nexus.android.audio

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.content.ContextCompat

class MediaProjectionConsentActivity : ComponentActivity() {
    private var sessionId: String? = null
    private var token: String? = null
    private var wsUrl: String? = null

    private val requestMicPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            launchProjectionPrompt()
        } else {
            sessionId?.let { AudioBridgeController.sendState(it, "denied", "Microphone/Audio capture permission denied.") }
            finish()
        }
    }

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        val sid = sessionId
        val tok = token
        val url = wsUrl
        val data = result.data
        if (result.resultCode == Activity.RESULT_OK && data != null && sid != null && tok != null && url != null) {
            val svcIntent = Intent(this, AudioBridgeService::class.java).apply {
                action = AudioBridgeService.ACTION_START_PHONE_TO_PC
                putExtra(AudioBridgeService.EXTRA_SESSION_ID, sid)
                putExtra(AudioBridgeService.EXTRA_TOKEN, tok)
                putExtra(AudioBridgeService.EXTRA_WS_URL, url)
                putExtra(AudioBridgeService.EXTRA_RESULT_CODE, result.resultCode)
                putExtra(AudioBridgeService.EXTRA_RESULT_DATA, data)
            }
            ContextCompat.startForegroundService(applicationContext, svcIntent)
        } else if (sid != null) {
            AudioBridgeController.sendState(sid, "denied", "Audio capture consent was cancelled.")
        }
        finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        sessionId = intent.getStringExtra(AudioBridgeService.EXTRA_SESSION_ID)
        token = intent.getStringExtra(AudioBridgeService.EXTRA_TOKEN)
        wsUrl = intent.getStringExtra(AudioBridgeService.EXTRA_WS_URL)

        if (sessionId.isNullOrBlank() || token.isNullOrBlank() || wsUrl.isNullOrBlank()) {
            finish()
            return
        }

        val hasAudioPerm = ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) ==
            PackageManager.PERMISSION_GRANTED
        if (!hasAudioPerm) {
            requestMicPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
        } else {
            launchProjectionPrompt()
        }
    }

    private fun launchProjectionPrompt() {
        val mgr = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        projectionLauncher.launch(mgr.createScreenCaptureIntent())
    }
}
