package com.nexus.android.calls

import android.os.Build
import android.telecom.Call
import android.telecom.CallScreeningService
import androidx.annotation.RequiresApi

/**
 * Optional, user-selected CallScreeningService used solely to surface incoming caller numbers
 * in RAM on Android 12+ (where TelephonyCallback.CallStateListener omits phone numbers).
 *
 * Never blocks, silences, rejects, or logs incoming calls, and always responds immediately
 * to stay well within Android's 5-second screening deadline.
 */
@RequiresApi(Build.VERSION_CODES.N)
class NexusCallScreeningService : CallScreeningService() {

    override fun onScreenCall(callDetails: Call.Details) {
        val isIncoming = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            callDetails.callDirection == Call.Details.DIRECTION_INCOMING
        } else {
            true
        }

        if (isIncoming) {
            val number = callDetails.handle?.schemeSpecificPart
                ?.trim()
                ?.takeIf { it.isNotEmpty() }
            if (number != null) {
                incomingNumberCallback?.invoke(number)
            }
        }

        respondToCall(callDetails, CallResponse.Builder().build())
    }

    companion object {
        @Volatile
        private var incomingNumberCallback: ((String) -> Unit)? = null

        fun setIncomingNumberCallback(callback: ((String) -> Unit)?) {
            incomingNumberCallback = callback
        }
    }
}
