package com.nexus.android.service

import android.companion.AssociationInfo
import android.companion.CompanionDeviceService
import android.companion.DevicePresenceEvent
import android.os.Build
import com.nexus.android.NexusApplication

/**
 * Optional Android CompanionDeviceService for OS-managed BLE presence observation.
 * Never trusts a device based on BLE alone; only triggers secure LAN discovery and
 * TLS-pinned ECDSA authentication when an associated trusted PC becomes nearby.
 */
class NexusCompanionService : CompanionDeviceService() {
    companion object {
        private const val DEDUPE_WINDOW_MS = 500L
    }

    private var lastEventKey: String? = null
    private var lastEventAtMs: Long = 0L

    private fun dispatchPresenceOnce(appeared: Boolean, associationId: Int? = null, macAddress: String? = null) {
        val now = System.currentTimeMillis()
        val key = "${associationId ?: macAddress ?: "unknown"}:$appeared"
        synchronized(this) {
            if (key == lastEventKey && (now - lastEventAtMs) in 0..DEDUPE_WINDOW_MS) {
                return
            }
            lastEventKey = key
            lastEventAtMs = now
        }
        (application as? NexusApplication)?.container?.onCompanionPresenceChanged(
            appeared = appeared,
            associationId = associationId,
            macAddress = macAddress
        )
    }

    @Suppress("OVERRIDE_DEPRECATION")
    override fun onDeviceAppeared(associationInfo: AssociationInfo) {
        super.onDeviceAppeared(associationInfo)
        if (Build.VERSION.SDK_INT >= 36) return
        val assocId = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) associationInfo.id else null
        val mac = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            associationInfo.deviceMacAddress?.toString()
        } else null
        dispatchPresenceOnce(appeared = true, associationId = assocId, macAddress = mac)
    }

    @Suppress("OVERRIDE_DEPRECATION")
    override fun onDeviceDisappeared(associationInfo: AssociationInfo) {
        super.onDeviceDisappeared(associationInfo)
        if (Build.VERSION.SDK_INT >= 36) return
        val assocId = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) associationInfo.id else null
        val mac = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            associationInfo.deviceMacAddress?.toString()
        } else null
        dispatchPresenceOnce(appeared = false, associationId = assocId, macAddress = mac)
    }

    override fun onDevicePresenceEvent(event: DevicePresenceEvent) {
        super.onDevicePresenceEvent(event)
        if (Build.VERSION.SDK_INT >= 36) {
            when (event.event) {
                DevicePresenceEvent.EVENT_BLE_APPEARED -> dispatchPresenceOnce(
                    appeared = true,
                    associationId = event.associationId
                )
                DevicePresenceEvent.EVENT_BLE_DISAPPEARED -> dispatchPresenceOnce(
                    appeared = false,
                    associationId = event.associationId
                )
            }
        }
    }
}
