package com.nexus.android.deviceinfo

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.BatteryManager
import android.os.Build
import android.os.Environment
import android.os.PowerManager
import android.os.StatFs
import androidx.core.content.ContextCompat
import com.nexus.android.protocol.DeviceBatteryHealthStates
import com.nexus.android.protocol.DeviceChargingStates
import com.nexus.android.protocol.DeviceInfoProtocolBounds
import com.nexus.android.protocol.DeviceNetworkTransports
import com.nexus.android.protocol.DevicePowerSources
import kotlin.math.roundToLong

/**
 * Snapshot of locally captured device identity, OS, battery, and coarse network state.
 * Device/OEM-dependent values (presence, percentage, temperature, power-save, transport)
 * are modeled explicitly as nullable or closed "unknown" strings.
 */
data class DeviceTelemetrySnapshot(
    val deviceName: String,
    val manufacturer: String?,
    val model: String?,
    val androidVersion: String,
    val sdkInt: Int,
    val batteryPresent: Boolean?,
    val batteryPercent: Int?,
    val chargingState: String,
    val powerSource: String,
    val batteryHealth: String,
    val batteryTemperatureCelsius: Double?,
    val powerSaveMode: Boolean?,
    val networkTransport: String?,
    val storageTotalBytes: Long? = null,
    val storageAvailableBytes: Long? = null
)

interface DeviceInfoProvider {
    fun captureSnapshot(): DeviceTelemetrySnapshot
}

interface DeviceTelemetryObservation {
    fun start(onChanged: () -> Unit)
    fun stop()
}

class AndroidDeviceInfoProvider(
    private val context: Context,
    private val localDeviceNameProvider: () -> String = { Build.MODEL ?: "Android" }
) : DeviceInfoProvider {

    companion object {
        private const val BATTERY_PLUGGED_DOCK = 8

        internal fun sanitizeLabel(raw: String?, maxLength: Int, fallback: String? = null): String? {
            if (raw.isNullOrBlank()) return fallback
            val cleaned = buildString(raw.length) {
                for (ch in raw) {
                    append(if (ch.isISOControl()) ' ' else ch)
                }
            }.trim().take(maxLength).trim()
            return cleaned.ifEmpty { fallback }
        }

        /**
         * Pure JVM-testable mapper translating raw Android battery/power/connectivity values into a
         * bounded, honest [DeviceTelemetrySnapshot] without fabricating unavailable OEM metrics.
         */
        fun mapRawBatteryMetrics(
            deviceName: String,
            manufacturer: String?,
            model: String?,
            androidVersion: String,
            sdkInt: Int,
            hasBatteryIntent: Boolean,
            batteryPresentExtra: Boolean?,
            level: Int,
            scale: Int,
            status: Int,
            plugged: Int,
            health: Int,
            hasTemperature: Boolean,
            rawTempTenthsCelsius: Int,
            powerSaveMode: Boolean?,
            networkTransport: String?
        ): DeviceTelemetrySnapshot {
            val safeName = sanitizeLabel(deviceName, DeviceInfoProtocolBounds.MAX_DEVICE_NAME_LENGTH, "Android")!!
            val safeManufacturer = sanitizeLabel(manufacturer, DeviceInfoProtocolBounds.MAX_MANUFACTURER_LENGTH)
            val safeModel = sanitizeLabel(model, DeviceInfoProtocolBounds.MAX_MODEL_LENGTH)
            val safeAndroidVersion = sanitizeLabel(androidVersion, DeviceInfoProtocolBounds.MAX_ANDROID_VERSION_LENGTH, "8")!!
            val safeSdk = sdkInt.coerceIn(DeviceInfoProtocolBounds.MIN_SUPPORTED_SDK_INT, DeviceInfoProtocolBounds.MAX_SUPPORTED_SDK_INT)

            if (!hasBatteryIntent) {
                return DeviceTelemetrySnapshot(
                    deviceName = safeName,
                    manufacturer = safeManufacturer,
                    model = safeModel,
                    androidVersion = safeAndroidVersion,
                    sdkInt = safeSdk,
                    batteryPresent = null,
                    batteryPercent = null,
                    chargingState = DeviceChargingStates.UNKNOWN,
                    powerSource = DevicePowerSources.UNKNOWN,
                    batteryHealth = DeviceBatteryHealthStates.UNKNOWN,
                    batteryTemperatureCelsius = null,
                    powerSaveMode = powerSaveMode,
                    networkTransport = networkTransport
                )
            }

            if (batteryPresentExtra == false) {
                return DeviceTelemetrySnapshot(
                    deviceName = safeName,
                    manufacturer = safeManufacturer,
                    model = safeModel,
                    androidVersion = safeAndroidVersion,
                    sdkInt = safeSdk,
                    batteryPresent = false,
                    batteryPercent = null,
                    chargingState = DeviceChargingStates.UNKNOWN,
                    powerSource = mapPowerSource(plugged),
                    batteryHealth = mapBatteryHealth(health),
                    batteryTemperatureCelsius = null,
                    powerSaveMode = powerSaveMode,
                    networkTransport = networkTransport
                )
            }

            val percent = if (level >= 0 && scale > 0) {
                ((level.toDouble() * 100.0) / scale.toDouble()).toInt().coerceIn(0, 100)
            } else {
                null
            }

            val tempCelsius = if (hasTemperature && rawTempTenthsCelsius in -400..1200) {
                (rawTempTenthsCelsius.toDouble()).roundToLong() / 10.0
            } else {
                null
            }

            return DeviceTelemetrySnapshot(
                deviceName = safeName,
                manufacturer = safeManufacturer,
                model = safeModel,
                androidVersion = safeAndroidVersion,
                sdkInt = safeSdk,
                batteryPresent = batteryPresentExtra,
                batteryPercent = percent,
                chargingState = mapChargingState(status),
                powerSource = mapPowerSource(plugged),
                batteryHealth = mapBatteryHealth(health),
                batteryTemperatureCelsius = tempCelsius,
                powerSaveMode = powerSaveMode,
                networkTransport = networkTransport
            )
        }

        internal fun sanitizeStorageMetrics(
            totalBytes: Long?,
            availableBytes: Long?
        ): Pair<Long?, Long?> {
            if (totalBytes == null || totalBytes <= 0L) return null to null
            if (availableBytes == null) return totalBytes to null
            val safeAvail = availableBytes.coerceIn(0L, totalBytes)
            return totalBytes to safeAvail
        }

        private fun mapChargingState(status: Int): String = when (status) {
            BatteryManager.BATTERY_STATUS_CHARGING -> DeviceChargingStates.CHARGING
            BatteryManager.BATTERY_STATUS_DISCHARGING -> DeviceChargingStates.DISCHARGING
            BatteryManager.BATTERY_STATUS_FULL -> DeviceChargingStates.FULL
            BatteryManager.BATTERY_STATUS_NOT_CHARGING -> DeviceChargingStates.NOT_CHARGING
            else -> DeviceChargingStates.UNKNOWN
        }

        private fun mapPowerSource(plugged: Int): String = when {
            plugged <= 0 -> DevicePowerSources.NONE
            (plugged and BatteryManager.BATTERY_PLUGGED_AC) != 0 -> DevicePowerSources.AC
            (plugged and BatteryManager.BATTERY_PLUGGED_USB) != 0 -> DevicePowerSources.USB
            (plugged and BatteryManager.BATTERY_PLUGGED_WIRELESS) != 0 -> DevicePowerSources.WIRELESS
            (plugged and BATTERY_PLUGGED_DOCK) != 0 -> DevicePowerSources.DOCK
            else -> DevicePowerSources.UNKNOWN
        }

        private fun mapBatteryHealth(health: Int): String = when (health) {
            BatteryManager.BATTERY_HEALTH_GOOD -> DeviceBatteryHealthStates.GOOD
            BatteryManager.BATTERY_HEALTH_OVERHEAT -> DeviceBatteryHealthStates.OVERHEAT
            BatteryManager.BATTERY_HEALTH_DEAD -> DeviceBatteryHealthStates.DEAD
            BatteryManager.BATTERY_HEALTH_OVER_VOLTAGE -> DeviceBatteryHealthStates.OVER_VOLTAGE
            BatteryManager.BATTERY_HEALTH_UNSPECIFIED_FAILURE -> DeviceBatteryHealthStates.UNSPECIFIED_FAILURE
            BatteryManager.BATTERY_HEALTH_COLD -> DeviceBatteryHealthStates.COLD
            else -> DeviceBatteryHealthStates.UNKNOWN
        }
    }

    override fun captureSnapshot(): DeviceTelemetrySnapshot {
        val batteryIntent = runCatching {
            ContextCompat.registerReceiver(
                context,
                null,
                IntentFilter(Intent.ACTION_BATTERY_CHANGED),
                ContextCompat.RECEIVER_NOT_EXPORTED
            )
        }.getOrNull()

        val hasBatteryIntent = batteryIntent != null
        val presentExtra = if (batteryIntent != null && batteryIntent.hasExtra(BatteryManager.EXTRA_PRESENT)) {
            batteryIntent.getBooleanExtra(BatteryManager.EXTRA_PRESENT, true)
        } else {
            null
        }
        val level = batteryIntent?.getIntExtra(BatteryManager.EXTRA_LEVEL, -1) ?: -1
        val scale = batteryIntent?.getIntExtra(BatteryManager.EXTRA_SCALE, -1) ?: -1
        val status = batteryIntent?.getIntExtra(BatteryManager.EXTRA_STATUS, BatteryManager.BATTERY_STATUS_UNKNOWN)
            ?: BatteryManager.BATTERY_STATUS_UNKNOWN
        val plugged = batteryIntent?.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) ?: 0
        val health = batteryIntent?.getIntExtra(BatteryManager.EXTRA_HEALTH, BatteryManager.BATTERY_HEALTH_UNKNOWN)
            ?: BatteryManager.BATTERY_HEALTH_UNKNOWN
        val hasTemp = batteryIntent?.hasExtra(BatteryManager.EXTRA_TEMPERATURE) == true
        val rawTemp = if (hasTemp) batteryIntent!!.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, Int.MIN_VALUE) else Int.MIN_VALUE

        val powerSave = runCatching {
            val pm = context.getSystemService(Context.POWER_SERVICE) as? PowerManager
            pm?.isPowerSaveMode
        }.getOrNull()

        val transport = resolveCoarseNetworkTransport()
        val (storageTotal, storageAvailable) = resolveInternalStorageMetrics()

        return mapRawBatteryMetrics(
            deviceName = localDeviceNameProvider(),
            manufacturer = Build.MANUFACTURER,
            model = Build.MODEL,
            androidVersion = Build.VERSION.RELEASE ?: Build.VERSION.SDK_INT.toString(),
            sdkInt = Build.VERSION.SDK_INT,
            hasBatteryIntent = hasBatteryIntent,
            batteryPresentExtra = presentExtra,
            level = level,
            scale = scale,
            status = status,
            plugged = plugged,
            health = health,
            hasTemperature = hasTemp,
            rawTempTenthsCelsius = rawTemp,
            powerSaveMode = powerSave,
            networkTransport = transport
        ).copy(
            storageTotalBytes = storageTotal,
            storageAvailableBytes = storageAvailable
        )
    }

    private fun resolveInternalStorageMetrics(): Pair<Long?, Long?> = runCatching {
        val stat = StatFs(Environment.getDataDirectory().path)
        sanitizeStorageMetrics(stat.totalBytes, stat.availableBytes)
    }.getOrElse { null to null }

    private fun resolveCoarseNetworkTransport(): String? = runCatching {
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return@runCatching null
        val active = cm.activeNetwork
        val activeCaps = active?.let { cm.getNetworkCapabilities(it) }

        if (activeCaps?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true) {
            return@runCatching DeviceNetworkTransports.ETHERNET
        }
        if (activeCaps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true) {
            return@runCatching DeviceNetworkTransports.WIFI
        }

        // Check all connected networks so USB-Ethernet or local LAN Wi-Fi isn't masked by active Mobile Data.
        @Suppress("DEPRECATION")
        val allCaps = cm.allNetworks.mapNotNull { net -> cm.getNetworkCapabilities(net) }
        if (allCaps.any { it.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) }) {
            return@runCatching DeviceNetworkTransports.ETHERNET
        }
        val wifiEnabled = runCatching {
            val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? android.net.wifi.WifiManager
            wm?.isWifiEnabled == true
        }.getOrDefault(false)
        if (wifiEnabled && allCaps.any { it.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) }) {
            return@runCatching DeviceNetworkTransports.WIFI
        }

        when {
            activeCaps == null -> DeviceNetworkTransports.NONE
            activeCaps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> DeviceNetworkTransports.CELLULAR
            activeCaps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) -> DeviceNetworkTransports.OTHER
            else -> DeviceNetworkTransports.NONE
        }
    }.getOrNull()
}

/**
 * Dynamically registers battery, power-saver, and coarse network callbacks ONLY while
 * actively paired, negotiated, and opted-in—never using manifest receivers or polling timers.
 */
class AndroidDeviceTelemetryObservation(context: Context) : DeviceTelemetryObservation {
    private val appContext = context.applicationContext
    private var receiver: BroadcastReceiver? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private var registered = false

    @Synchronized
    override fun start(onChanged: () -> Unit) {
        if (registered) return
        registered = true

        val br = object : BroadcastReceiver() {
            override fun onReceive(ctx: Context?, intent: Intent?) {
                onChanged()
            }
        }
        val filter = IntentFilter().apply {
            addAction(Intent.ACTION_BATTERY_CHANGED)
            addAction(PowerManager.ACTION_POWER_SAVE_MODE_CHANGED)
        }
        runCatching {
            ContextCompat.registerReceiver(appContext, br, filter, ContextCompat.RECEIVER_NOT_EXPORTED)
            receiver = br
        }

        val cm = appContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
        if (cm != null) {
            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) = onChanged()
                override fun onLost(network: Network) = onChanged()
                override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) = onChanged()
            }
            runCatching {
                cm.registerDefaultNetworkCallback(cb)
                networkCallback = cb
            }
        }
    }

    @Synchronized
    override fun stop() {
        if (!registered) return
        registered = false

        receiver?.let { br ->
            runCatching { appContext.unregisterReceiver(br) }
        }
        receiver = null

        val cm = appContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
        networkCallback?.let { cb ->
            runCatching { cm?.unregisterNetworkCallback(cb) }
        }
        networkCallback = null
    }
}
