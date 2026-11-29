package com.nexus.android.service

import android.bluetooth.le.ScanFilter
import android.companion.AssociationRequest
import android.companion.BluetoothLeDeviceFilter
import android.companion.CompanionDeviceManager
import android.content.Context
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import androidx.annotation.RequiresApi
import java.security.MessageDigest
import java.util.concurrent.Executors

/**
 * Isolated feasibility wrapper for Android CompanionDeviceManager association and
 * BLE presence observation. Retains LAN foreground-service fallback when unavailable.
 */
class NexusCompanionManager(private val context: Context) {
    companion object {
        const val COMPANY_ID = 0xFFFF
        val MAGIC = byteArrayOf('N'.code.toByte(), 'X'.code.toByte(), 'U'.code.toByte(), 'S'.code.toByte(), 0x01)

        fun buildExpectedManufacturerPrefix(hostDeviceId: String): ByteArray {
            val hash = MessageDigest.getInstance("SHA-256").digest(hostDeviceId.toByteArray(Charsets.UTF_8))
            return MAGIC + hash.copyOfRange(0, 8)
        }
    }

    private val appContext = context.applicationContext

    fun isSupported(): Boolean {
        return Build.VERSION.SDK_INT >= Build.VERSION_CODES.O &&
            appContext.packageManager.hasSystemFeature(PackageManager.FEATURE_COMPANION_DEVICE_SETUP) &&
            appContext.getSystemService(CompanionDeviceManager::class.java) != null
    }

    fun hasActiveAssociation(): Boolean {
        if (!isSupported()) return false
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java) ?: return false
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            cdm.myAssociations.isNotEmpty()
        } else {
            @Suppress("DEPRECATION")
            cdm.associations.isNotEmpty()
        }
    }

    fun requestAssociation(
        hostDeviceId: String,
        onIntentSenderReady: (IntentSender) -> Unit,
        onUnavailable: (String) -> Unit
    ) {
        if (!isSupported()) {
            onUnavailable("CompanionDeviceManager is not supported on this device.")
            return
        }
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java)
        if (cdm == null) {
            onUnavailable("CompanionDeviceManager system service unavailable.")
            return
        }

        val payload = buildExpectedManufacturerPrefix(hostDeviceId)
        val mask = ByteArray(payload.size) { 0xFF.toByte() }
        val scanFilter = ScanFilter.Builder()
            .setManufacturerData(COMPANY_ID, payload, mask)
            .build()

        val leFilter = BluetoothLeDeviceFilter.Builder()
            .setScanFilter(scanFilter)
            .build()

        val requestBuilder = AssociationRequest.Builder()
            .addDeviceFilter(leFilter)
            .setSingleDevice(true)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            requestBuilder.setDeviceProfile(AssociationRequest.DEVICE_PROFILE_COMPUTER)
        }

        val request = requestBuilder.build()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            cdm.associate(
                request,
                Executors.newSingleThreadExecutor(),
                object : CompanionDeviceManager.Callback() {
                    override fun onAssociationPending(intentSender: IntentSender) {
                        onIntentSenderReady(intentSender)
                    }

                    override fun onFailure(error: CharSequence?) {
                        onUnavailable(error?.toString() ?: "Companion association failed.")
                    }
                }
            )
        } else {
            @Suppress("DEPRECATION")
            cdm.associate(
                request,
                object : CompanionDeviceManager.Callback() {
                    @Suppress("OVERRIDE_DEPRECATION")
                    override fun onDeviceFound(chooserLauncher: IntentSender) {
                        onIntentSenderReady(chooserLauncher)
                    }

                    override fun onFailure(error: CharSequence?) {
                        onUnavailable(error?.toString() ?: "Companion association failed.")
                    }
                },
                null
            )
        }
    }

    @RequiresApi(Build.VERSION_CODES.TIRAMISU)
    fun startObservingPresence(): Boolean {
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java) ?: return false
        val first = cdm.myAssociations.firstOrNull() ?: return false
        return runCatching {
            cdm.startObservingDevicePresence(first.deviceMacAddress?.toString() ?: return false)
            true
        }.getOrDefault(false)
    }
}
