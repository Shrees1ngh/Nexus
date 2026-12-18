package com.nexus.android.storage

import android.content.Context
import android.content.SharedPreferences
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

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
class AutoConnectPrefs internal constructor(
    private val prefs: SharedPreferences
) {
    constructor(context: Context) : this(
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    )

    companion object {
        private const val PREFS_NAME = "nexus_auto_connect_prefs"
        private const val KEY_PREFS_VERSION = "prefs_version"
        private const val CURRENT_PREFS_VERSION = 2
        private const val KEY_AUTO_CONNECT_ENABLED = "auto_connect_enabled"
        private const val KEY_PREFERRED_HOST_ID = "preferred_host_device_id"
        private const val KEY_MANUAL_DISCONNECT = "manual_disconnect_active"
        private const val KEY_THEME_MODE = "ui_theme_mode"
        private const val KEY_BACKGROUND_CONNECTIVITY = "background_connectivity_enabled"
        private const val KEY_START_ON_BOOT = "start_on_boot_enabled"
        private const val KEY_COMPANION_PRESENCE = "companion_presence_enabled"
        private const val KEY_COMPANION_ASSOC_HOST_ID = "companion_assoc_host_id"
        private const val KEY_COMPANION_ASSOC_ID = "companion_assoc_id"
        private const val KEY_COMPANION_ASSOC_MAC = "companion_assoc_mac"
        private const val KEY_COMPANION_WAKEUP_VERIFIED = "companion_wakeup_verified"
        private const val KEY_COMPANION_VERIFIED_AT_MS = "companion_verified_at_ms"
        private const val KEY_COMPANION_LAST_PRESENCE_AT_MS = "companion_last_presence_at_ms"
        private const val KEY_COMPANION_LAST_DISAPPEARED_AT_MS = "companion_last_disappeared_at_ms"
        private const val KEY_USER_CLEARED_PREFERRED_HOST = "user_cleared_preferred_host"
        private const val KEY_ONBOARDING_DISMISSED = "onboarding_dismissed"
        private const val KEY_AUTO_ACCEPT_TRUSTED_FILES = "auto_accept_trusted_files"
        private const val KEY_AUTO_ACCEPT_HOST_IDS = "auto_accept_host_ids"
        const val DEFAULT_COMPANION_WAKEUP_TTL_MS = 24L * 60L * 60L * 1000L

        fun shouldInvalidateVerificationOnLanConnect(
            isVerified: Boolean,
            lastDisappearedAtMs: Long,
            lastAppearedAtMs: Long
        ): Boolean {
            if (!isVerified) return false
            // Only invalidate on concrete evidence BLE missed a transition:
            // a BLE disappeared event occurred and LAN reconnected with no subsequent BLE appeared event.
            return lastDisappearedAtMs > 0L && lastDisappearedAtMs > lastAppearedAtMs
        }

        fun isCompanionWakeupWindowValid(
            isVerified: Boolean,
            verifiedAtMs: Long,
            nowMs: Long,
            ttlMs: Long = DEFAULT_COMPANION_WAKEUP_TTL_MS
        ): Boolean {
            if (!isVerified || verifiedAtMs <= 0L) return false
            val age = nowMs - verifiedAtMs
            return age in 0..ttlMs
        }
    }

    init {
        migrateIfNeeded()
    }

    private fun migrateIfNeeded() {
        if (prefs.contains(KEY_PREFS_VERSION)) return
        val editor = prefs.edit().putInt(KEY_PREFS_VERSION, CURRENT_PREFS_VERSION)
        // Enable automatic connection by default on fresh installs, while preserving
        // any explicit choice made by existing users prior to v2.
        if (!prefs.contains(KEY_AUTO_CONNECT_ENABLED)) {
            editor.putBoolean(KEY_AUTO_CONNECT_ENABLED, true)
        }
        editor.apply()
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
        get() = prefs.getBoolean(KEY_AUTO_CONNECT_ENABLED, true)
        set(value) {
            prefs.edit().putBoolean(KEY_AUTO_CONNECT_ENABLED, value).apply()
        }

    var preferredHostDeviceId: String?
        get() = prefs.getString(KEY_PREFERRED_HOST_ID, null)
        set(value) {
            prefs.edit().putString(KEY_PREFERRED_HOST_ID, value).apply()
        }

    private val _manualDisconnectFlow = MutableStateFlow(prefs.getBoolean(KEY_MANUAL_DISCONNECT, false))
    val manualDisconnectFlow: StateFlow<Boolean> = _manualDisconnectFlow.asStateFlow()

    private val prefsListener = SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
        if (key == KEY_MANUAL_DISCONNECT || key == null) {
            _manualDisconnectFlow.value = prefs.getBoolean(KEY_MANUAL_DISCONNECT, false)
        }
    }

    init {
        prefs.registerOnSharedPreferenceChangeListener(prefsListener)
    }

    var isManualDisconnectActive: Boolean
        get() = prefs.getBoolean(KEY_MANUAL_DISCONNECT, false)
        set(value) {
            // Commit synchronously so explicit disconnect survives immediate process kill/restart.
            prefs.edit().putBoolean(KEY_MANUAL_DISCONNECT, value).commit()
            _manualDisconnectFlow.value = value
        }

    var userClearedPreferredHost: Boolean
        get() = prefs.getBoolean(KEY_USER_CLEARED_PREFERRED_HOST, false)
        set(value) {
            prefs.edit().putBoolean(KEY_USER_CLEARED_PREFERRED_HOST, value).apply()
        }

    var isOnboardingDismissed: Boolean
        get() = prefs.getBoolean(KEY_ONBOARDING_DISMISSED, false)
        set(value) {
            prefs.edit().putBoolean(KEY_ONBOARDING_DISMISSED, value).commit()
        }

    var autoAcceptTrustedFiles: Boolean
        get() = prefs.getBoolean(KEY_AUTO_ACCEPT_TRUSTED_FILES, false)
        set(value) {
            prefs.edit().putBoolean(KEY_AUTO_ACCEPT_TRUSTED_FILES, value).apply()
        }

    fun isAutoAcceptEnabledForHost(hostDeviceId: String): Boolean {
        val set = prefs.getStringSet(KEY_AUTO_ACCEPT_HOST_IDS, emptySet()) ?: emptySet()
        return set.contains(hostDeviceId)
    }

    fun setAutoAcceptForHost(hostDeviceId: String, enabled: Boolean) {
        val current = (prefs.getStringSet(KEY_AUTO_ACCEPT_HOST_IDS, emptySet()) ?: emptySet()).toMutableSet()
        if (enabled) current.add(hostDeviceId) else current.remove(hostDeviceId)
        prefs.edit().putStringSet(KEY_AUTO_ACCEPT_HOST_IDS, current).apply()
    }

    var companionLastDisappearedAtMs: Long
        get() = prefs.getLong(KEY_COMPANION_LAST_DISAPPEARED_AT_MS, 0L)
        set(value) {
            prefs.edit().putLong(KEY_COMPANION_LAST_DISAPPEARED_AT_MS, value).apply()
        }

    var companionAssociatedHostId: String?
        get() = prefs.getString(KEY_COMPANION_ASSOC_HOST_ID, null)
        set(value) {
            prefs.edit().putString(KEY_COMPANION_ASSOC_HOST_ID, value).apply()
        }

    var companionAssociationId: Int
        get() = prefs.getInt(KEY_COMPANION_ASSOC_ID, -1)
        set(value) {
            prefs.edit().putInt(KEY_COMPANION_ASSOC_ID, value).apply()
        }

    var companionAssociatedMac: String?
        get() = prefs.getString(KEY_COMPANION_ASSOC_MAC, null)
        set(value) {
            prefs.edit().putString(KEY_COMPANION_ASSOC_MAC, value).apply()
        }

    var isCompanionWakeupVerified: Boolean
        get() = prefs.getBoolean(KEY_COMPANION_WAKEUP_VERIFIED, false)
        set(value) {
            prefs.edit().putBoolean(KEY_COMPANION_WAKEUP_VERIFIED, value).apply()
        }

    var companionVerifiedAtMs: Long
        get() = prefs.getLong(KEY_COMPANION_VERIFIED_AT_MS, 0L)
        set(value) {
            prefs.edit().putLong(KEY_COMPANION_VERIFIED_AT_MS, value).apply()
        }

    var companionLastPresenceAtMs: Long
        get() = prefs.getLong(KEY_COMPANION_LAST_PRESENCE_AT_MS, 0L)
        set(value) {
            prefs.edit().putLong(KEY_COMPANION_LAST_PRESENCE_AT_MS, value).apply()
        }

    fun markCompanionWakeupVerified(nowMs: Long = System.currentTimeMillis()) {
        prefs.edit()
            .putBoolean(KEY_COMPANION_WAKEUP_VERIFIED, true)
            .putLong(KEY_COMPANION_VERIFIED_AT_MS, nowMs)
            .putLong(KEY_COMPANION_LAST_PRESENCE_AT_MS, nowMs)
            .apply()
    }

    fun invalidateCompanionWakeupVerification() {
        prefs.edit()
            .putBoolean(KEY_COMPANION_WAKEUP_VERIFIED, false)
            .remove(KEY_COMPANION_VERIFIED_AT_MS)
            .apply()
    }

    fun isCompanionWakeupValid(
        nowMs: Long = System.currentTimeMillis(),
        ttlMs: Long = DEFAULT_COMPANION_WAKEUP_TTL_MS
    ): Boolean = isCompanionWakeupWindowValid(
        isVerified = isCompanionWakeupVerified,
        verifiedAtMs = companionVerifiedAtMs,
        nowMs = nowMs,
        ttlMs = ttlMs
    )

    fun clearCompanionAssociation() {
        prefs.edit()
            .remove(KEY_COMPANION_ASSOC_HOST_ID)
            .remove(KEY_COMPANION_ASSOC_ID)
            .remove(KEY_COMPANION_ASSOC_MAC)
            .remove(KEY_COMPANION_WAKEUP_VERIFIED)
            .remove(KEY_COMPANION_VERIFIED_AT_MS)
            .remove(KEY_COMPANION_LAST_PRESENCE_AT_MS)
            .remove(KEY_COMPANION_LAST_DISAPPEARED_AT_MS)
            .apply()
    }

    fun clearForHost(hostDeviceId: String) {
        val editor = prefs.edit()
        if (preferredHostDeviceId == hostDeviceId) {
            editor.remove(KEY_PREFERRED_HOST_ID)
            editor.remove(KEY_USER_CLEARED_PREFERRED_HOST)
        }
        if (companionAssociatedHostId == hostDeviceId) {
            editor.remove(KEY_COMPANION_ASSOC_HOST_ID)
            editor.remove(KEY_COMPANION_ASSOC_ID)
            editor.remove(KEY_COMPANION_ASSOC_MAC)
            editor.remove(KEY_COMPANION_WAKEUP_VERIFIED)
            editor.remove(KEY_COMPANION_VERIFIED_AT_MS)
            editor.remove(KEY_COMPANION_LAST_PRESENCE_AT_MS)
            editor.remove(KEY_COMPANION_LAST_DISAPPEARED_AT_MS)
            editor.putBoolean(KEY_COMPANION_PRESENCE, false)
        }
        editor.putBoolean(KEY_MANUAL_DISCONNECT, false)
        editor.remove("notif_mirror_$hostDeviceId")
        editor.remove("notif_allow_$hostDeviceId")
        editor.remove("notif_block_$hostDeviceId")
        editor.remove("notif_filter_mode_$hostDeviceId")
        editor.remove("device_telemetry_$hostDeviceId")
        editor.remove("media_controls_$hostDeviceId")
        editor.remove("device_controls_$hostDeviceId")
        editor.remove("find_phone_$hostDeviceId")
        editor.commit()
        _manualDisconnectFlow.value = false
    }

    fun isClipboardSyncEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("clipboard_sync_$hostDeviceId", false)

    fun setClipboardSyncForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("clipboard_sync_$hostDeviceId", enabled).apply()
    }

    fun isClipboardAutoSendEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("clipboard_autosend_$hostDeviceId", false)

    fun setClipboardAutoSendForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("clipboard_autosend_$hostDeviceId", enabled).apply()
    }

    fun isClipboardAutoReceiveEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("clipboard_autoreceive_$hostDeviceId", false)

    fun setClipboardAutoReceiveForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("clipboard_autoreceive_$hostDeviceId", enabled).apply()
    }

    var isClipboardHistoryEnabled: Boolean
        get() = prefs.getBoolean("clipboard_history_enabled", false)
        set(value) { prefs.edit().putBoolean("clipboard_history_enabled", value).apply() }

    fun isNotificationMirrorEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("notif_mirror_$hostDeviceId", false)

    fun setNotificationMirrorForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("notif_mirror_$hostDeviceId", enabled).apply()
    }

    var isNotificationMirrorPaused: Boolean
        get() = prefs.getBoolean("notif_mirror_paused", false)
        set(value) { prefs.edit().putBoolean("notif_mirror_paused", value).apply() }

    var isNotificationHideContent: Boolean
        get() = prefs.getBoolean("notif_hide_content", false)
        set(value) { prefs.edit().putBoolean("notif_hide_content", value).apply() }

    fun getNotificationAllowedPackages(hostDeviceId: String): Set<String> =
        prefs.getStringSet("notif_allow_$hostDeviceId", emptySet())?.toSet() ?: emptySet()

    fun setNotificationAllowedPackages(hostDeviceId: String, packages: Set<String>) {
        prefs.edit().putStringSet("notif_allow_$hostDeviceId", packages.toSet()).apply()
    }

    fun getNotificationBlockedPackages(hostDeviceId: String): Set<String> =
        prefs.getStringSet("notif_block_$hostDeviceId", emptySet())?.toSet() ?: emptySet()

    fun setNotificationBlockedPackages(hostDeviceId: String, packages: Set<String>) {
        prefs.edit().putStringSet("notif_block_$hostDeviceId", packages.toSet()).apply()
    }

    fun isNotificationAllowlistMode(hostDeviceId: String): Boolean {
        val explicit = prefs.getString("notif_filter_mode_$hostDeviceId", null)
        return when (explicit) {
            "allowlist" -> true
            "blocklist" -> false
            else -> getNotificationAllowedPackages(hostDeviceId).isNotEmpty()
        }
    }

    fun setNotificationAllowlistMode(hostDeviceId: String, allowlist: Boolean) {
        prefs.edit().putString("notif_filter_mode_$hostDeviceId", if (allowlist) "allowlist" else "blocklist").apply()
    }

    fun isDeviceTelemetryEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("device_telemetry_$hostDeviceId", true)

    fun setDeviceTelemetryEnabledForHost(hostDeviceId: String, enabled: Boolean) {
        // Commit synchronously so privacy opt-in/opt-out survives immediate process kills/restarts.
        prefs.edit().putBoolean("device_telemetry_$hostDeviceId", enabled).commit()
    }

    fun isMediaControlsEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("media_controls_$hostDeviceId", false)

    fun setMediaControlsEnabledForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("media_controls_$hostDeviceId", enabled).commit()
    }

    var isMediaSharingPaused: Boolean
        get() = prefs.getBoolean("media_controls_paused", false)
        set(value) { prefs.edit().putBoolean("media_controls_paused", value).commit() }

    var isMediaHideMetadata: Boolean
        get() = prefs.getBoolean("media_hide_metadata", false)
        set(value) { prefs.edit().putBoolean("media_hide_metadata", value).commit() }

    fun isDeviceControlsEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("device_controls_$hostDeviceId", false)

    fun setDeviceControlsEnabledForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("device_controls_$hostDeviceId", enabled).commit()
    }

    fun isFindPhoneEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("find_phone_$hostDeviceId", true)

    fun setFindPhoneEnabledForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("find_phone_$hostDeviceId", enabled).commit()
    }

    fun isCallsEnabledForHost(hostDeviceId: String): Boolean =
        prefs.getBoolean("calls_enabled_$hostDeviceId", false)

    fun setCallsEnabledForHost(hostDeviceId: String, enabled: Boolean) {
        prefs.edit().putBoolean("calls_enabled_$hostDeviceId", enabled).commit()
    }

    var isDoodlePatternEnabled: Boolean
        get() = prefs.getBoolean("ui_doodle_pattern_enabled", true)
        set(value) { prefs.edit().putBoolean("ui_doodle_pattern_enabled", value).apply() }

    var isDoodleInteractiveEnabled: Boolean
        get() = prefs.getBoolean("ui_doodle_interactive_enabled", true)
        set(value) { prefs.edit().putBoolean("ui_doodle_interactive_enabled", value).apply() }

    var isReducedMotionEnabled: Boolean
        get() = prefs.getBoolean("ui_reduced_motion_enabled", false)
        set(value) { prefs.edit().putBoolean("ui_reduced_motion_enabled", value).apply() }
}
