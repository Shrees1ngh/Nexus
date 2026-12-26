package com.nexus.android.webcam

import android.app.KeyguardManager
import android.content.Intent
import android.graphics.Color as AndroidColor
import android.os.Build
import android.os.Bundle
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.dp
import com.nexus.android.MainActivity
import com.nexus.android.ui.theme.NexusTheme

/**
 * Full-width edge-to-edge lock-screen bottom sheet shown when a trusted PC
 * requests webcam access while the phone is locked or off.
 *
 * Security guarantee: tapping Accept invokes KeyguardManager.requestDismissKeyguard()
 * and starts the webcam ONLY after the user actually unlocks the device.
 */
class WebcamRequestActivity : ComponentActivity() {

    private var requestId: String = ""
    private var pcName: String = "Windows PC"

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(AndroidColor.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(AndroidColor.TRANSPARENT)
        )

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O_MR1) {
            setShowWhenLocked(true)
            setTurnScreenOn(true)
        } else {
            @Suppress("DEPRECATION")
            window.addFlags(
                WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or
                    WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON
            )
        }

        requestId = intent.getStringExtra(EXTRA_REQUEST_ID).orEmpty()
        pcName = intent.getStringExtra(EXTRA_PC_NAME).orEmpty().ifBlank { "Windows PC" }
        val autoAccept = intent.getBooleanExtra(EXTRA_AUTO_ACCEPT, false)

        if (autoAccept) {
            // User already tapped Accept on the notification — go straight to unlock (if locked)
            // and start the webcam without showing a second Accept prompt.
            handleAccept(closeOnCancel = true)
            return
        }

        val isLocked = getSystemService(KeyguardManager::class.java)?.isKeyguardLocked == true
        if (!isLocked) {
            WebcamForegroundService.dismissApprovalNotification(this)
        }

        setContent {
            NexusTheme {
                WebcamRequestBottomSheet(
                    pcName = pcName,
                    isLocked = isLocked,
                    onAccept = ::handleAccept,
                    onDecline = ::handleDecline
                )
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        requestId = intent.getStringExtra(EXTRA_REQUEST_ID).orEmpty()
        pcName = intent.getStringExtra(EXTRA_PC_NAME).orEmpty().ifBlank { "Windows PC" }
        if (intent.getBooleanExtra(EXTRA_AUTO_ACCEPT, false)) {
            handleAccept(closeOnCancel = true)
        }
    }

    private fun handleAccept(closeOnCancel: Boolean = false) {
        val km = getSystemService(KeyguardManager::class.java)
        if (km != null && km.isKeyguardLocked) {
            km.requestDismissKeyguard(
                this,
                object : KeyguardManager.KeyguardDismissCallback() {
                    override fun onDismissSucceeded() {
                        approveAndOpenWebcam()
                    }

                    override fun onDismissCancelled() {
                        if (closeOnCancel) finish()
                    }

                    override fun onDismissError() {
                        if (closeOnCancel) finish()
                    }
                }
            )
        } else {
            approveAndOpenWebcam()
        }
    }

    private fun approveAndOpenWebcam() {
        WebcamForegroundService.dismissApprovalNotification(applicationContext)
        val openIntent = Intent(applicationContext, MainActivity::class.java).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            putExtra("openWebcamApproval", true)
        }
        runCatching { startActivity(openIntent) }
        WebcamSessionController.getInstance(applicationContext).approvePendingStartRequest()
        finish()
    }

    private fun handleDecline() {
        WebcamForegroundService.dismissApprovalNotification(applicationContext)
        WebcamSessionController.getInstance(applicationContext).declineStartRequest(requestId)
        finish()
    }

    companion object {
        const val EXTRA_REQUEST_ID = "webcam_request_id"
        const val EXTRA_PC_NAME = "webcam_pc_name"
        const val EXTRA_AUTO_ACCEPT = "webcam_auto_accept"
    }
}

@Composable
private fun WebcamRequestBottomSheet(
    pcName: String,
    isLocked: Boolean,
    onAccept: () -> Unit,
    onDecline: () -> Unit
) {
    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color(0x66000000)),
        contentAlignment = Alignment.BottomCenter
    ) {
        Surface(
            shape = RoundedCornerShape(topStart = 28.dp, topEnd = 28.dp),
            color = Color(0xFF1F2325),
            border = BorderStroke(1.dp, Color(0x33FFFFFF)),
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .navigationBarsPadding()
                    .padding(start = 24.dp, end = 24.dp, top = 12.dp, bottom = 26.dp)
            ) {
                // Subtle sheet drag indicator
                Box(
                    modifier = Modifier
                        .align(Alignment.CenterHorizontally)
                        .width(40.dp)
                        .height(4.dp)
                        .background(Color(0x44FFFFFF), CircleShape)
                )

                Spacer(Modifier.height(22.dp))

                // Icon + header
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(14.dp)
                ) {
                    Surface(
                        shape = CircleShape,
                        color = Color(0x24D5DA95),
                        border = BorderStroke(1.dp, Color(0x55D5DA95)),
                        modifier = Modifier.size(48.dp)
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Canvas(modifier = Modifier.size(22.dp)) {
                                val w = size.width
                                val h = size.height
                                val stroke = Stroke(width = w * 0.085f, cap = StrokeCap.Round, join = StrokeJoin.Round)
                                drawRoundRect(
                                    color = Color(0xFFD5DA95),
                                    topLeft = Offset(w * 0.08f, h * 0.24f),
                                    size = Size(w * 0.56f, h * 0.52f),
                                    cornerRadius = CornerRadius(w * 0.12f, w * 0.12f),
                                    style = stroke
                                )
                                val lens = Path().apply {
                                    moveTo(w * 0.64f, h * 0.42f)
                                    lineTo(w * 0.92f, h * 0.26f)
                                    lineTo(w * 0.92f, h * 0.74f)
                                    lineTo(w * 0.64f, h * 0.58f)
                                    close()
                                }
                                drawPath(lens, color = Color(0xFFD5DA95), style = stroke)
                            }
                        }
                    }

                    Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        Text(
                            text = "Webcam request",
                            color = Color(0xFFF0F1E9),
                            style = MaterialTheme.typography.headlineSmall,
                            fontWeight = FontWeight.SemiBold
                        )
                        Text(
                            text = buildAnnotatedString {
                                append("Start webcam on ")
                                withStyle(SpanStyle(color = Color(0xFFF0F1E9), fontWeight = FontWeight.SemiBold)) {
                                    append(pcName)
                                }
                            },
                            color = Color(0xFFA5AEAE),
                            style = MaterialTheme.typography.bodyLarge
                        )
                    }
                }

                if (isLocked) {
                    Spacer(Modifier.height(10.dp))

                    Text(
                        text = "Unlock your phone to accept",
                        color = Color(0xFF879090),
                        style = MaterialTheme.typography.bodySmall,
                        modifier = Modifier.padding(start = 62.dp)
                    )
                }

                Spacer(Modifier.height(24.dp))

                Button(
                    onClick = onAccept,
                    shape = CircleShape,
                    colors = ButtonDefaults.buttonColors(
                        containerColor = Color(0xFF25D366),
                        contentColor = Color.White
                    ),
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(54.dp)
                ) {
                    Text(
                        text = "Accept",
                        style = MaterialTheme.typography.titleMedium,
                        fontWeight = FontWeight.SemiBold
                    )
                }

                Spacer(Modifier.height(10.dp))

                OutlinedButton(
                    onClick = onDecline,
                    shape = CircleShape,
                    border = BorderStroke(1.dp, Color(0xFF4A5354)),
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(54.dp)
                ) {
                    Text(
                        text = "Decline",
                        color = Color(0xFFF0F1E9),
                        style = MaterialTheme.typography.titleMedium,
                        fontWeight = FontWeight.Medium
                    )
                }
            }
        }
    }
}
