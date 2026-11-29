package com.nexus.android.storage

import android.content.Context
import android.content.SharedPreferences

enum class ThemeMode(val storageValue: String) {
    SYSTEM("system"),
    DARK("dark"),
    LIGHT("light");

    companion object {
        fun fromStorage(value: String?): ThemeMode =
            entries.firstOrNull { it.storageValue == value } ?: SYSTEM
    }
}

/**
 * Persists user auto-connect preferences, preferred host selection, explicit
 * manual-disconnect suppression, and UI theme preference across app restarts.
 */
class AutoConnectPrefs(context: Context) {
    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    companion object {
        private const val PREFS_NAME = "nexus_auto_connect_prefs"
        private const val KEY_AUTO_CONNECT_ENABLED = "auto_connect_enabled"
        private const val KEY_PREFERRED_HOST_ID = "preferred_host_device_id"
        private const val KEY_MANUAL_DISCONNECT = "manual_disconnect_active"
        private const val KEY_THEME_MODE = "ui_theme_mode"
        private const val KEY_BACKGROUND_CONNECTIVITY = "background_connectivity_enabled"
        private const val KEY_START_ON_BOOT = "start_on_boot_enabled"
        private const val KEY_COMPANION_PRESENCE = "companion_presence_enabled"
    }

    var isStartOnBootEnabled: Boolean
        get() = prefs.getBoolean(KEY_START_ON_BOOT, false)
        set(value) {
            prefs.edit().putBoolean(KEY_START_ON_BOOT, value).apply()
        }

    var isCompanionPresenceEnabled: Boolean
        get() = prefs.getBoolean(KEY_COMPANION_PRESENCE, false)
        set(value) {
            prefs.edit().putBoolean(KEY_COMPANION_PRESENCE, value).apply()
        }

    var isBackgroundConnectivityEnabled: Boolean
        get() = prefs.getBoolean(KEY_BACKGROUND_CONNECTIVITY, false)
        set(value) {
            prefs.edit().putBoolean(KEY_BACKGROUND_CONNECTIVITY, value).apply()
        }

    var themeMode: ThemeMode
        get() = ThemeMode.fromStorage(prefs.getString(KEY_THEME_MODE, ThemeMode.SYSTEM.storageValue))
        set(value) {
            prefs.edit().putString(KEY_THEME_MODE, value.storageValue).apply()
        }

    var isAutoConnectEnabled: Boolean
        get() = prefs.getBoolean(KEY_AUTO_CONNECT_ENABLED, false)
        set(value) {
            prefs.edit().putBoolean(KEY_AUTO_CONNECT_ENABLED, value).apply()
        }

    var preferredHostDeviceId: String?
        get() = prefs.getString(KEY_PREFERRED_HOST_ID, null)
        set(value) {
            prefs.edit().putString(KEY_PREFERRED_HOST_ID, value).apply()
        }

    var isManualDisconnectActive: Boolean
        get() = prefs.getBoolean(KEY_MANUAL_DISCONNECT, false)
        set(value) {
            // Commit synchronously so explicit disconnect survives immediate process kill/restart.
            prefs.edit().putBoolean(KEY_MANUAL_DISCONNECT, value).commit()
        }

    fun clearForHost(hostDeviceId: String) {
        val editor = prefs.edit()
        if (preferredHostDeviceId == hostDeviceId) {
            editor.remove(KEY_PREFERRED_HOST_ID)
        }
        editor.putBoolean(KEY_MANUAL_DISCONNECT, false)
        editor.apply()
    }
}
