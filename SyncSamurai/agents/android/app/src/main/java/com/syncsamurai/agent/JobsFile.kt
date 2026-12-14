package com.syncsamurai.agent

import android.app.AlertDialog
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.provider.MediaStore

// The jobs file: what survives an uninstall, saving it, bringing it back, and uninstalling.

/**
 * Uninstalling erases this app's settings together with it. First offer to keep what the agent knows about its host
 * (the PC, its certificate, the folders, the schedule) as a small file in Downloads; the secret token is never copied.
 */
internal fun MainActivity.askUninstall() {
    val items = if (Build.VERSION.SDK_INT >= 29)
        arrayOf("Save a copy of the host information to Downloads, then uninstall", "Uninstall (the settings are erased with the app)")
    else arrayOf("Uninstall (the settings are erased with the app)")
    AlertDialog.Builder(this).setTitle("Uninstall SyncSamurai Pro - Sync Backup Agent?")
        .setMessage("Backups already on the PC are kept.")
        .setItems(items) { _, i ->
            if (Build.VERSION.SDK_INT >= 29 && i == 0 && !saveHostInfoCopy()) return@setItems
            startActivity(Intent(Intent.ACTION_DELETE, Uri.parse("package:$packageName")))
        }
        .setNegativeButton("Cancel", null).show()
}

/** The jobs and which PC they go to. The secret token is never part of it. */
internal fun MainActivity.jobsJson(): String = org.json.JSONObject()
    .put("app", "SyncSamurai Pro - Sync Backup Agent")
    .put("hostPc", cfg.serverName).put("hostAddress", cfg.server).put("hostCertificate", cfg.fingerprint)
    .put("deviceName", cfg.deviceName).put("everyHours", cfg.everyHours).put("scheduleUnit", cfg.scheduleUnit)
    .put("scheduleEvery", cfg.scheduleEvery).put("wifiOnly", cfg.wifiOnly)
    .put("chargingOnly", cfg.chargingOnly).put("watchChanges", cfg.watchChanges)
    .put("folders", org.json.JSONArray(cfg.resources.map { it.toJson() }))
    .toString(2)

internal fun MainActivity.saveHostInfoCopy(): Boolean = try {
    val values = android.content.ContentValues().apply {
        put(MediaStore.Downloads.DISPLAY_NAME, "SyncSamuraiPro-Agent-jobs-${System.currentTimeMillis() / 1000}.json")
        put(MediaStore.Downloads.MIME_TYPE, "application/json")
    }
    val uri = contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)!!
    contentResolver.openOutputStream(uri)!!.use { it.write(jobsJson().toByteArray()) }
    toast("Saved to Downloads (without the secret token)")
    true
} catch (e: Exception) {
    toast("The copy could not be saved, so nothing was uninstalled: ${e.message}")
    false
}

internal fun MainActivity.pickJobsFile() =
    startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*"), MainActivity.REQ_IMPORT)

internal fun MainActivity.importJobs(uri: Uri) {
    try {
        val text = contentResolver.openInputStream(uri)!!.use { it.readBytes() }
        require(text.size < 1_000_000) { "that file is too large to be a jobs file" }
        val json = org.json.JSONObject(String(text))
        val folders = json.getJSONArray("folders")
        val kinds = setOf("images", "video", "audio", "tree")
        // Anything this installation may not read yet stays switched off: an unreadable job must never look empty,
        // or "mirror deletes" would clear its copy on the PC.
        val jobs = (0 until folders.length()).map { Resource.fromJson(folders.getJSONObject(it)) }
            .filter { it.name.isNotBlank() && it.name.length <= 100 && '/' !in it.name && it.kind in kinds }
            .distinctBy { it.name }
            .map { it.copy(enabled = it.enabled && if (it.kind == "tree") canRead(it.uri) else hasMedia(it.kind)) }
        require(jobs.isNotEmpty()) { "there are no jobs in that file" }
        val apply = {
            cfg.resources = jobs
            cfg.everyHours = json.optInt("everyHours", cfg.everyHours).coerceIn(0, 8760)
            val unit = json.optString("scheduleUnit")
            cfg.scheduleUnit = if (unit in setOf("none", "minutes", "hours", "days", "weekly", "biweekly", "monthly", "yearly")) unit
                else if (cfg.everyHours > 0) "hours" else "none"
            cfg.scheduleEvery = json.optInt("scheduleEvery", cfg.everyHours).coerceIn(1, 10_000)
            cfg.wifiOnly = json.optBoolean("wifiOnly", cfg.wifiOnly)
            cfg.chargingOnly = json.optBoolean("chargingOnly", cfg.chargingOnly)
            cfg.watchChanges = json.optBoolean("watchChanges", cfg.watchChanges)
            if (!cfg.isPaired) {
                cfg.server = json.optString("hostAddress")
                json.optString("deviceName").takeIf { it.isNotBlank() }?.let { cfg.deviceName = it }
            }
            BackupJob.schedule(this)
            Backup.log(this, "Imported ${jobs.size} job(s)")
            toast("Imported ${jobs.size} job(s). Turn on or choose again any that are off.")
            build()
        }
        if (cfg.resources.isEmpty()) apply()
        else AlertDialog.Builder(this).setMessage("Replace the jobs set up now with the ${jobs.size} in this file?")
            .setPositiveButton("Replace") { _, _ -> apply() }.setNegativeButton("Cancel", null).show()
    } catch (e: Exception) {
        toast("Could not import: ${e.message}")
    }
}
