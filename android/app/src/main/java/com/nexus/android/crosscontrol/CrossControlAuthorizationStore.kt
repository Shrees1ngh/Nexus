package com.nexus.android.crosscontrol

import android.content.Context

/** Persistent, revocable per-device Cross Control authorization. */
class CrossControlAuthorizationStore(context: Context) {
    private val prefs = context.getSharedPreferences("nexus_cross_control", Context.MODE_PRIVATE)

    fun isAuthorized(hostDeviceId: String): Boolean =
        prefs.getBoolean(key(hostDeviceId), false)

    fun setAuthorized(hostDeviceId: String, authorized: Boolean) {
        prefs.edit().putBoolean(key(hostDeviceId), authorized).apply()
    }

    fun revoke(hostDeviceId: String) {
        prefs.edit().remove(key(hostDeviceId)).apply()
    }

    fun pruneToTrusted(trustedIds: Set<String>) {
        val all = prefs.all.keys.toList()
        val editor = prefs.edit()
        var changed = false
        for (k in all) {
            if (k.startsWith(PREFIX)) {
                val id = k.removePrefix(PREFIX)
                if (id !in trustedIds) {
                    editor.remove(k)
                    changed = true
                }
            }
        }
        if (changed) editor.apply()
    }

    private fun key(hostDeviceId: String) = "$PREFIX$hostDeviceId"

    companion object {
        private const val PREFIX = "auth_"
    }
}
