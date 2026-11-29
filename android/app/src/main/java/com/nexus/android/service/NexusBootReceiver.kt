package com.nexus.android.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.nexus.android.NexusApplication

/**
 * Optional opt-in receiver for BOOT_COMPLETED and MY_PACKAGE_REPLACED.
 * Only attempts startup when the user explicitly enabled start-on-boot and
 * background connectivity, and never bypasses manual disconnect or force-stop.
 */
class NexusBootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val action = intent.action ?: return
        if (action != Intent.ACTION_BOOT_COMPLETED && action != Intent.ACTION_MY_PACKAGE_REPLACED) {
            return
        }
        val app = context.applicationContext as? NexusApplication ?: return
        app.container.onBootOrUpgradeEvent()
    }
}
