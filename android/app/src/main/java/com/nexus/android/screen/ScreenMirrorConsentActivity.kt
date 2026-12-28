package com.nexus.android.screen

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.media.projection.MediaProjectionConfig
import com.nexus.android.NexusApplication
import com.nexus.android.crosscontrol.CrossControlAccessibilityService
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.content.ContextCompat

class ScreenMirrorConsentActivity : ComponentActivity() {
    private var sessionId: String? = null
    private var token: String? = null
    private var wsUrl: String? = null
    private var generation: Long = 1L
    private var maxLongEdge: Int = 1280
    private var targetFps: Int = 30
    private var bitrateBps: Int = 4_000_000
    private var includeAudio: Boolean = true

    private val audioPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { _ ->
        // Always continue to screen projection even if microphone permission is declined (video-only fallback).
        launchMediaProjection()
    }

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        val sid = sessionId
        val tok = token
        val url = wsUrl
        val data = result.data
        if (result.resultCode == Activity.RESULT_OK && data != null && sid != null && tok != null && url != null) {
            val canRecordAudio = includeAudio &&
                Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q &&
                ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
            val svcIntent = Intent(this, ScreenMirrorService::class.java).apply {
                action = ScreenMirrorService.ACTION_START
                putExtra(ScreenMirrorService.EXTRA_SESSION_ID, sid)
                putExtra(ScreenMirrorService.EXTRA_TOKEN, tok)
                putExtra(ScreenMirrorService.EXTRA_WS_URL, url)
                putExtra(ScreenMirrorService.EXTRA_GENERATION, generation)
                putExtra(ScreenMirrorService.EXTRA_MAX_LONG_EDGE, maxLongEdge)
                putExtra(ScreenMirrorService.EXTRA_TARGET_FPS, targetFps)
                putExtra(ScreenMirrorService.EXTRA_BITRATE_BPS, bitrateBps)
                putExtra(ScreenMirrorService.EXTRA_INCLUDE_AUDIO, canRecordAudio)
                putExtra(ScreenMirrorService.EXTRA_RESULT_CODE, result.resultCode)
                putExtra(ScreenMirrorService.EXTRA_RESULT_DATA, data)
            }
            ContextCompat.startForegroundService(applicationContext, svcIntent)
        } else if (sid != null) {
            ScreenMirrorController.sendReject(sid, "cancelled", "Screen capture permission was cancelled.", applicationContext)
        }
        finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        sessionId = intent.getStringExtra(ScreenMirrorService.EXTRA_SESSION_ID)
        token = intent.getStringExtra(ScreenMirrorService.EXTRA_TOKEN)
        wsUrl = intent.getStringExtra(ScreenMirrorService.EXTRA_WS_URL)
        generation = intent.getLongExtra(ScreenMirrorService.EXTRA_GENERATION, 1L)
        maxLongEdge = intent.getIntExtra(ScreenMirrorService.EXTRA_MAX_LONG_EDGE, 1280)
        targetFps = intent.getIntExtra(ScreenMirrorService.EXTRA_TARGET_FPS, 30)
        bitrateBps = intent.getIntExtra(ScreenMirrorService.EXTRA_BITRATE_BPS, 4_000_000)
        includeAudio = intent.getBooleanExtra(ScreenMirrorService.EXTRA_INCLUDE_AUDIO, true)

        if (sessionId.isNullOrBlank() || token.isNullOrBlank() || wsUrl.isNullOrBlank()) {
            finish()
            return
        }

        val needsAudioPermission = includeAudio &&
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED
        if (needsAudioPermission) {
            audioPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
        } else {
            launchMediaProjection()
        }
    }

    private fun launchMediaProjection() {
        val mgr = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val container = (application as NexusApplication).container
        val peer = container.activeCrossControlPeer()
        if (peer == null || !container.isCrossControlAuthorized(peer.id) || !CrossControlAccessibilityService.available()) {
            projectionLauncher.launch(mgr.createScreenCaptureIntent())
            return
        }
        AlertDialog.Builder(this)
            .setTitle("Allow control while mirroring?")
            .setMessage("Allow ${container.crossControlHostName() ?: "this PC"} to tap, swipe and type on your entire screen during this mirror session. Use STOP on your phone to end control.")
            .setNegativeButton("View only") { _, _ -> projectionLauncher.launch(mgr.createScreenCaptureIntent()) }
            .setPositiveButton("Allow control") { _, _ ->
                ScreenMirrorController.allowControl(requireNotNull(sessionId), peer)
                val capture = if (Build.VERSION.SDK_INT >= 34) {
                    mgr.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
                } else mgr.createScreenCaptureIntent()
                projectionLauncher.launch(capture)
            }
            .setOnCancelListener {
                sessionId?.let { id -> ScreenMirrorController.sendReject(id, "cancelled", "Cancelled on phone.", applicationContext) }
                finish()
            }
            .show()
    }
}
