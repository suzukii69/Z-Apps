package com.syncsamurai.agent

import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.provider.MediaStore

/**
 * Runs backups in the background through Android's JobScheduler, which picks a moment that suits the battery
 * (and only on Wi-Fi / while charging if the user chose that). If Android stops the job early, the backup
 * carries on from where it stopped the next time.
 */
class BackupJob : JobService() {
    @Volatile private var stop = false
    private var worker: Thread? = null

    override fun onStartJob(params: JobParameters): Boolean {
        stop = false
        if (params.jobId == CHECKIN_ID) { checkIn(params); return true }
        if (params.jobId == CHANGED_ID && !onChanged(params)) return false
        // The periodic job wakes more often than long schedules need: only back up when one is due.
        if (params.jobId == PERIODIC_ID && (Config(applicationContext).paused || !isDue(Config(applicationContext)))) return false
        // What was asked for by hand; nothing left means it was stopped again before it could start.
        val asked = if (params.jobId == NOW_ID) Config(applicationContext).askedJobs else emptySet()
        if (params.jobId == NOW_ID && asked.isEmpty()) return false
        worker = Thread {
            var reschedule = false
            try {
                Backup.run(applicationContext, if ("" in asked) emptySet() else asked) { stop }
                reschedule = stop
                if (!reschedule) Config(applicationContext).let { it.askedJobs = it.askedJobs - asked }
            } catch (e: ServerException) {
                reschedule = params.jobId == NOW_ID // "Back up now" that couldn't reach the PC: let JobScheduler retry
            } catch (e: Exception) {
                Backup.log(applicationContext, "Backup error: ${e.message}")
            }
            jobFinished(params, reschedule)
            // A "something changed" job fires once; put it back to hear about the next change.
            if (params.jobId == CHANGED_ID && !reschedule) watchLibraries(applicationContext)
        }.apply { name = "SyncSamuraiBackup"; start() }
        return true
    }

    private fun isDue(cfg: Config): Boolean {
        // Stopped by hand a short while ago: leave it for the next turn.
        if (System.currentTimeMillis() - cfg.stoppedAt < maxOf(cfg.intervalMs, 3_600_000L) * 9 / 10) return false
        if (looksAtFolders(cfg)) return true
        val every = cfg.intervalMs
        // Android may run the job a little early; don't push the backup a whole period later for that.
        return every > 0 && System.currentTimeMillis() - cfg.lastBackup >= every - every / 10
    }

    /** Notes which libraries changed. @return true if they should be backed up now. */
    private fun onChanged(params: JobParameters): Boolean {
        val cfg = Config(applicationContext)
        val uris = params.triggeredContentUris?.map { it.toString() } ?: emptyList()
        val kinds = listOf("images", "video", "audio").filter { k -> uris.isEmpty() || uris.any { it.contains("/$k/") || it.endsWith("/$k") } }
        cfg.changedKinds = cfg.changedKinds + kinds.filter { k -> cfg.resources.any { it.enabled && it.kind == k } }
        if (!cfg.paused && cfg.watchChanges && cfg.changedKinds.isNotEmpty()) return true
        jobFinished(params, false)
        watchLibraries(applicationContext)
        return false
    }

    private fun checkIn(params: JobParameters) {
        Thread {
            try {
                val context = applicationContext
                val cfg = Config(context)
                val token = cfg.token
                if (token != null) {
                    val version = context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "1.0"
                    val changed = cfg.changedKinds
                    val answer = Discovery.connect(context, cfg, token).checkIn(version,
                        cfg.resources.filter { it.enabled }.map { it.name to (it.kind in changed) },
                        cfg.watchChanges, Backup.running, cfg.allowPcRequests, cfg.lastBackup, cfg.doneCommands, cfg.paused)
                    PcCommands.take(context, answer.optJSONArray("commands"))
                    if (answer.optBoolean("backupRequested") && cfg.allowPcRequests) {
                        Backup.log(context, "The PC asked for a backup.")
                        runNow(context)
                    }
                }
            } catch (e: Exception) { /* PC off, away from home, or an older SyncSamurai: next time */ }
            jobFinished(params, false)
        }.apply { name = "SyncSamuraiCheckIn"; start() }
    }

    override fun onStopJob(params: JobParameters): Boolean {
        stop = true
        return true // run again later; the backup resumes
    }

    companion object {
        private const val PERIODIC_ID = 1
        private const val NOW_ID = 2
        private const val CHANGED_ID = 3
        private const val CHECKIN_ID = 4
        private const val MINUTES_15 = 15 * 60_000L

        private const val HOURS_12 = 12 * 3_600_000L

        private fun looksAtFolders(cfg: Config) = cfg.watchChanges && cfg.resources.any { it.enabled && it.kind == "tree" }

        fun cancelAutomatic(context: Context) {
            val js = context.getSystemService(JobScheduler::class.java)
            listOf(PERIODIC_ID, CHANGED_ID, CHECKIN_ID).forEach { js.cancel(it) }
        }

        fun schedule(context: Context) {
            val cfg = Config(context)
            val js = context.getSystemService(JobScheduler::class.java)
            if (!cfg.isPaired) { cancelAutomatic(context); return }
            js.schedule(JobInfo.Builder(CHECKIN_ID, ComponentName(context, BackupJob::class.java))
                .setPeriodic(MINUTES_15)
                .setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY)
                .setPersisted(true)
                .build())
            watchLibraries(context)
            // Android can't announce changes in picked folders, so with syncing on they are looked at every 15 minutes.
            val lookAtFolders = looksAtFolders(cfg)
            if (!lookAtFolders && cfg.intervalMs <= 0) { js.cancel(PERIODIC_ID); return }
            val job = JobInfo.Builder(PERIODIC_ID, ComponentName(context, BackupJob::class.java))
                .setPeriodic(if (lookAtFolders) MINUTES_15 else minOf(cfg.intervalMs, HOURS_12))
                .setRequiredNetworkType(if (cfg.wifiOnly) JobInfo.NETWORK_TYPE_UNMETERED else JobInfo.NETWORK_TYPE_ANY)
                .setRequiresCharging(cfg.chargingOnly)
                .setPersisted(true)
                .build()
            js.schedule(job)
        }

        /** Wakes the app when photos, videos or music change (even when it isn't open). */
        fun watchLibraries(context: Context) {
            val cfg = Config(context)
            val js = context.getSystemService(JobScheduler::class.java)
            val libraries = cfg.resources.filter { it.enabled }.mapNotNull {
                when (it.kind) {
                    "images" -> MediaStore.Images.Media.EXTERNAL_CONTENT_URI
                    "video" -> MediaStore.Video.Media.EXTERNAL_CONTENT_URI
                    "audio" -> MediaStore.Audio.Media.EXTERNAL_CONTENT_URI
                    else -> null
                }
            }
            if (!cfg.isPaired || libraries.isEmpty()) { js.cancel(CHANGED_ID); return }
            if (Backup.running && js.getPendingJob(CHANGED_ID) != null) return // replacing it would stop that backup
            val job = JobInfo.Builder(CHANGED_ID, ComponentName(context, BackupJob::class.java))
                .setTriggerContentUpdateDelay(30_000)
                .setTriggerContentMaxDelay(5 * 60_000)
            libraries.forEach { job.addTriggerContentUri(JobInfo.TriggerContentUri(it, JobInfo.TriggerContentUri.FLAG_NOTIFY_FOR_DESCENDANTS)) }
            if (cfg.watchChanges) {
                job.setRequiredNetworkType(if (cfg.wifiOnly) JobInfo.NETWORK_TYPE_UNMETERED else JobInfo.NETWORK_TYPE_ANY)
                    .setRequiresCharging(cfg.chargingOnly)
            }
            js.schedule(job.build())
        }

        fun runNow(context: Context, job: String = "") {
            val cfg = Config(context)
            cfg.askedJobs = cfg.askedJobs + job
            val js = context.getSystemService(JobScheduler::class.java)
            js.schedule(JobInfo.Builder(NOW_ID, ComponentName(context, BackupJob::class.java))
                .setRequiredNetworkType(if (cfg.wifiOnly) JobInfo.NETWORK_TYPE_UNMETERED else JobInfo.NETWORK_TYPE_ANY)
                .setBackoffCriteria(60_000, JobInfo.BACKOFF_POLICY_EXPONENTIAL)
                .build())
        }
    }
}

/** Starts and stops asked for on the PC, taken only while this phone lets the PC ask. */
object PcCommands {
    @Synchronized
    fun take(context: Context, commands: org.json.JSONArray?) {
        if (commands == null) return
        val cfg = Config(context)
        for (i in 0 until minOf(commands.length(), 50)) {
            val c = commands.optJSONObject(i) ?: continue
            val id = c.optString("id")
            if (id.isEmpty() || id.length > 64 || id.contains(',') || id in cfg.doneCommands) continue
            cfg.doneCommands = cfg.doneCommands + id
            val job = c.optString("job")
            if (!cfg.allowPcRequests || (job.isNotEmpty() && cfg.resources.none { it.enabled && it.name == job })) continue
            when (c.optString("action")) {
                "start" -> { Backup.log(context, "The PC asked to start ${job.ifEmpty { "a backup" }}."); BackupJob.runNow(context, job) }
                "stop" -> {
                    Backup.log(context, "The PC asked to stop ${job.ifEmpty { "the backup" }}.")
                    cfg.askedJobs = if (job.isEmpty()) emptySet() else cfg.askedJobs - job
                    Backup.stop(job)
                }
            }
        }
    }
}

/** Jobs are persisted across reboots by JobScheduler; this just makes sure the schedule matches the settings. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED) return
        val cfg = Config(context)
        if (!cfg.startAtBoot) {
            // The user turned "Start after the phone restarts" off: no automatic backups until the app is opened again.
            BackupJob.cancelAutomatic(context)
            return
        }
        BackupJob.schedule(context)
        // A short notice (a toast lasts a few seconds, well under 10) that the agent is loaded.
        if (cfg.bootTip && cfg.isPaired) {
            android.widget.Toast.makeText(context, "SyncSamurai Pro - Sync Backup Agent is running: backing up to ${cfg.serverName}", android.widget.Toast.LENGTH_LONG).show()
        }
    }
}
