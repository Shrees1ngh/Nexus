package com.nexus.android.service

import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.ComponentName
import android.content.Context
import com.nexus.android.NexusApplication

/**
 * OS-scheduled periodic safety-net job (every 15 minutes, persisted across reboots and process death).
 * Verifies companion wake-up health, association state, and restores LAN fallback when needed,
 * without keeping an in-process timer alive.
 */
class NexusSafetyNetJobService : JobService() {
    companion object {
        const val JOB_ID = 4101
        private const val INTERVAL_MS = 15L * 60L * 1000L

        fun schedule(context: Context): Boolean {
            val scheduler = context.getSystemService(JobScheduler::class.java) ?: return false
            val existing = scheduler.getPendingJob(JOB_ID)
            if (existing != null) return true

            val component = ComponentName(context, NexusSafetyNetJobService::class.java)
            val info = JobInfo.Builder(JOB_ID, component)
                .setPeriodic(INTERVAL_MS)
                .setPersisted(true)
                .setRequiredNetworkType(JobInfo.NETWORK_TYPE_NONE)
                .build()
            return scheduler.schedule(info) == JobScheduler.RESULT_SUCCESS
        }

        fun cancel(context: Context) {
            val scheduler = context.getSystemService(JobScheduler::class.java) ?: return
            scheduler.cancel(JOB_ID)
        }
    }

    override fun onStartJob(params: JobParameters?): Boolean {
        (application as? NexusApplication)?.container?.onSafetyNetJobTriggered()
        jobFinished(params, false)
        return false
    }

    override fun onStopJob(params: JobParameters?): Boolean = false
}
