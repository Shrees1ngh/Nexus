package com.nexus.android

import android.app.Activity
import android.app.Application
import android.os.Bundle
import com.nexus.android.di.NexusAppContainer

class NexusApplication : Application() {
    lateinit var container: NexusAppContainer
        private set

    private var startedActivities = 0
    private var isAppInForeground = false

    override fun onCreate() {
        super.onCreate()
        com.nexus.android.sharing.ShareStaging.cleanAfterRestart(this)
        container = NexusAppContainer(applicationContext)

        registerActivityLifecycleCallbacks(object : ActivityLifecycleCallbacks {
            override fun onActivityCreated(activity: Activity, savedInstanceState: Bundle?) = Unit

            override fun onActivityStarted(activity: Activity) {
                startedActivities++
                if (!isAppInForeground) {
                    isAppInForeground = true
                    container.onAppForegroundChanged(true)
                }
            }

            override fun onActivityResumed(activity: Activity) = Unit
            override fun onActivityPaused(activity: Activity) = Unit

            override fun onActivityStopped(activity: Activity) {
                startedActivities = (startedActivities - 1).coerceAtLeast(0)
                if (startedActivities == 0 && !activity.isChangingConfigurations) {
                    isAppInForeground = false
                    container.onAppForegroundChanged(false)
                }
            }

            override fun onActivitySaveInstanceState(activity: Activity, outState: Bundle) = Unit
            override fun onActivityDestroyed(activity: Activity) = Unit
        })
    }
}
