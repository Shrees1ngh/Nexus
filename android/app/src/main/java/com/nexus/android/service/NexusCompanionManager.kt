package com.nexus.android.service

import android.Manifest
import android.bluetooth.BluetoothManager
import android.bluetooth.le.ScanFilter
import android.companion.AssociationRequest
import android.companion.BluetoothLeDeviceFilter
import android.companion.CompanionDeviceManager
import android.content.Context
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import androidx.annotation.RequiresApi
import androidx.core.content.ContextCompat
import java.security.MessageDigest
import java.util.concurrent.Executors

data class CompanionOperationResult(
    val success: Boolean,
    val diagnostic: String,
    val associationId: Int? = null,
    val macAddress: String? = null
)

/**
 * Isolated wrapper for Android CompanionDeviceManager association and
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

    fun isBluetoothEnabled(): Boolean {
        val btManager = appContext.getSystemService(BluetoothManager::class.java) ?: return false
        return runCatching { btManager.adapter?.isEnabled == true }.getOrDefault(false)
    }

    fun hasBluetoothScanPermission(): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(appContext, Manifest.permission.BLUETOOTH_SCAN) ==
                PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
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

        val hasComputerProfilePermission = Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            appContext.checkSelfPermission("android.permission.REQUEST_COMPANION_PROFILE_COMPUTER") ==
            PackageManager.PERMISSION_GRANTED
        if (hasComputerProfilePermission) {
            requestBuilder.setDeviceProfile(AssociationRequest.DEVICE_PROFILE_COMPUTER)
        }

        val request = requestBuilder.build()
        try {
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
        } catch (ex: Exception) {
            onUnavailable("Companion association unavailable: ${ex.message ?: ex::class.java.simpleName}")
        }
    }

    fun hasAssociation(associationId: Int, macAddress: String?): Boolean {
        if (!isSupported()) return false
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java) ?: return false
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            cdm.myAssociations.any { info ->
                (associationId >= 0 && info.id == associationId) ||
                    (macAddress != null && info.deviceMacAddress?.toString().equals(macAddress, ignoreCase = true))
            }
        } else {
            @Suppress("DEPRECATION")
            macAddress != null && cdm.associations.any { it.equals(macAddress, ignoreCase = true) }
        }
    }

    fun latestAssociationInfo(): Pair<Int?, String?>? {
        if (!isSupported()) return null
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java) ?: return null
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val info = cdm.myAssociations.lastOrNull() ?: return null
            info.id to info.deviceMacAddress?.toString()
        } else {
            @Suppress("DEPRECATION")
            val mac = cdm.associations.lastOrNull() ?: return null
            null to mac
        }
    }

    fun startObservingPresence(associationId: Int, macAddress: String?): CompanionOperationResult {
        if (!isSupported()) {
            return CompanionOperationResult(false, "CompanionDeviceManager unsupported on this device.")
        }
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
            return CompanionOperationResult(false, "Presence observation requires Android 13 (API 33+); LAN fallback active.")
        }
        if (!isBluetoothEnabled()) {
            return CompanionOperationResult(false, "Bluetooth is disabled; LAN fallback active.")
        }
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java)
            ?: return CompanionOperationResult(false, "CompanionDeviceManager system service unavailable.")

        val match = cdm.myAssociations.firstOrNull { info ->
            (associationId >= 0 && info.id == associationId) ||
                (macAddress != null && info.deviceMacAddress?.toString().equals(macAddress, ignoreCase = true))
        } ?: return CompanionOperationResult(false, "No matching companion association found (id=$associationId).")

        val resolvedMac = match.deviceMacAddress?.toString()
            ?: return CompanionOperationResult(false, "Associated device has no MAC address for presence observation.")

        return try {
            @Suppress("DEPRECATION")
            cdm.startObservingDevicePresence(resolvedMac)
            CompanionOperationResult(
                success = true,
                diagnostic = "OS presence observation registered (assocId=${match.id}).",
                associationId = match.id,
                macAddress = resolvedMac
            )
        } catch (ex: Exception) {
            CompanionOperationResult(
                success = false,
                diagnostic = "startObservingDevicePresence failed (${ex.javaClass.simpleName}: ${ex.message ?: "unknown"})."
            )
        }
    }

    fun stopObservingPresence(associationId: Int, macAddress: String?): CompanionOperationResult {
        if (!isSupported() || Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
            return CompanionOperationResult(false, "Presence observation not active on this API level.")
        }
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java)
            ?: return CompanionOperationResult(false, "CompanionDeviceManager system service unavailable.")

        val match = cdm.myAssociations.firstOrNull { info ->
            (associationId >= 0 && info.id == associationId) ||
                (macAddress != null && info.deviceMacAddress?.toString().equals(macAddress, ignoreCase = true))
        } ?: return CompanionOperationResult(false, "No matching companion association to stop.")

        val resolvedMac = match.deviceMacAddress?.toString()
            ?: return CompanionOperationResult(false, "Associated device has no MAC address.")

        return try {
            @Suppress("DEPRECATION")
            cdm.stopObservingDevicePresence(resolvedMac)
            CompanionOperationResult(true, "Stopped OS presence observation (assocId=${match.id}).")
        } catch (ex: Exception) {
            CompanionOperationResult(false, "stopObservingDevicePresence failed (${ex.javaClass.simpleName}: ${ex.message ?: "unknown"}).")
        }
    }

    fun disassociate(associationId: Int, macAddress: String?) {
        if (!isSupported()) return
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java) ?: return
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val match = cdm.myAssociations.firstOrNull { info ->
                (associationId >= 0 && info.id == associationId) ||
                    (macAddress != null && info.deviceMacAddress?.toString().equals(macAddress, ignoreCase = true))
            } ?: return
            runCatching {
                @Suppress("DEPRECATION")
                match.deviceMacAddress?.toString()?.let { cdm.stopObservingDevicePresence(it) }
            }
            runCatching { cdm.disassociate(match.id) }
        } else if (macAddress != null) {
            @Suppress("DEPRECATION")
            runCatching { cdm.disassociate(macAddress) }
        }
    }

    fun disassociateAll() {
        if (!isSupported()) return
        val cdm = appContext.getSystemService(CompanionDeviceManager::class.java) ?: return
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            cdm.myAssociations.forEach { info ->
                runCatching {
                    @Suppress("DEPRECATION")
                    info.deviceMacAddress?.toString()?.let { cdm.stopObservingDevicePresence(it) }
                }
                runCatching { cdm.disassociate(info.id) }
            }
        } else {
            @Suppress("DEPRECATION")
            cdm.associations.forEach { mac ->
                @Suppress("DEPRECATION")
                runCatching { cdm.disassociate(mac) }
            }
        }
    }
}
