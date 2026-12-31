package com.nexus.android.service

import android.companion.AssociationInfo
import android.companion.CompanionDeviceService
import android.companion.DevicePresenceEvent
import android.os.Build
import androidx.annotation.RequiresApi
import com.nexus.android.NexusApplication

/**
 * Optional Android CompanionDeviceService for OS-managed BLE presence observation (API 31+).
 * Enabled strictly on API 31+ via @bool/enable_companion_service (values-v31/bools.xml).
 * Never trusts a device based on BLE alone; only triggers secure LAN discovery and
 * TLS-pinned ECDSA authentication when an associated trusted PC becomes nearby.
 */
@RequiresApi(Build.VERSION_CODES.S)
class NexusCompanionService : CompanionDeviceService() {
    private fun dispatchPresence(appeared: Boolean, associationId: Int? = null, macAddress: String? = null) {
        (application as? NexusApplication)?.container?.onCompanionPresenceChanged(
            appeared = appeared,
            associationId = associationId,
            macAddress = macAddress
        )
    }

    @Suppress("OVERRIDE_DEPRECATION")
    override fun onDeviceAppeared(associationInfo: AssociationInfo) {
        super.onDeviceAppeared(associationInfo)
        val assocId = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) associationInfo.id else null
        val mac = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            associationInfo.deviceMacAddress?.toString()
        } else null
        dispatchPresence(appeared = true, associationId = assocId, macAddress = mac)
    }

    @Suppress("OVERRIDE_DEPRECATION")
    override fun onDeviceDisappeared(associationInfo: AssociationInfo) {
        super.onDeviceDisappeared(associationInfo)
        val assocId = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) associationInfo.id else null
        val mac = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            associationInfo.deviceMacAddress?.toString()
        } else null
        dispatchPresence(appeared = false, associationId = assocId, macAddress = mac)
    }

    override fun onDevicePresenceEvent(event: DevicePresenceEvent) {
        super.onDevicePresenceEvent(event)
        if (Build.VERSION.SDK_INT >= 36) {
            when (event.event) {
                DevicePresenceEvent.EVENT_BLE_APPEARED -> dispatchPresence(
                    appeared = true,
                    associationId = event.associationId
                )
                DevicePresenceEvent.EVENT_BLE_DISAPPEARED -> dispatchPresence(
                    appeared = false,
                    associationId = event.associationId
                )
            }
        }
    }
}
