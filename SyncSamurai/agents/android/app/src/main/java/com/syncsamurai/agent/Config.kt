package com.syncsamurai.agent

import android.content.Context
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** One thing to back up. kind = "images" | "video" | "audio" (MediaStore libraries) or "tree" (a folder picked by the user). */
data class Resource(val name: String, val kind: String, val uri: String = "", var enabled: Boolean = true, var mirrorDeletes: Boolean = true,
    /** Multi-target backup: folders on this phone that get a copy too (the PC is the first target). */
    val extraTargets: List<String> = emptyList(),
    /** Extra targets are never filled beyond this, in percent: 85 unless changed, 99.5 at most. */
    val maxFill: Double = Targets.DEFAULT_FILL) {
    fun toJson(): JSONObject = JSONObject().put("name", name).put("kind", kind).put("uri", uri).put("enabled", enabled).put("mirrorDeletes", mirrorDeletes).put("extraTargets", JSONArray(extraTargets)).put("maxFill", maxFill)

    companion object {
        fun fromJson(o: JSONObject) = Resource(o.getString("name"), o.getString("kind"), o.optString("uri"), o.optBoolean("enabled", true), o.optBoolean("mirrorDeletes", true),
            o.optJSONArray("extraTargets")?.let { a -> (0 until a.length()).map { a.getString(it) } } ?: emptyList(),
            o.optDouble("maxFill", Targets.DEFAULT_FILL).coerceIn(50.0, Targets.FILL_CEILING))
    }
}

/** Settings, kept in private SharedPreferences. The device token is encrypted with a key that never leaves the Android Keystore. */
class Config(context: Context) {
    private val prefs = context.getSharedPreferences("agent", Context.MODE_PRIVATE)

    var server: String
        get() = prefs.getString("server", "") ?: ""
        set(v) = prefs.edit().putString("server", v).apply()
    var serverName: String
        get() = prefs.getString("serverName", "") ?: ""
        set(v) = prefs.edit().putString("serverName", v).apply()
    var fingerprint: String
        get() = prefs.getString("fingerprint", "") ?: ""
        set(v) = prefs.edit().putString("fingerprint", v).apply()
    var deviceName: String
        get() = prefs.getString("deviceName", "${Build.MANUFACTURER} ${Build.MODEL}".trim()) ?: Build.MODEL
        set(v) = prefs.edit().putString("deviceName", v).apply()
    /** Hours between backups, as saved by versions before 7.0. */
    var everyHours: Int
        get() = prefs.getInt("everyHours", 12)
        set(v) = prefs.edit().putInt("everyHours", v).apply()
    /** "none", "minutes", "hours", "days", "weekly", "biweekly", "monthly" or "yearly". */
    var scheduleUnit: String
        get() = prefs.getString("scheduleUnit", null) ?: if (everyHours > 0) "hours" else "none"
        set(v) = prefs.edit().putString("scheduleUnit", v).apply()
    var scheduleEvery: Int
        get() = prefs.getInt("scheduleEvery", everyHours.coerceAtLeast(1))
        set(v) = prefs.edit().putInt("scheduleEvery", v).apply()

    /** Time between scheduled backups, or 0 when there is no schedule. Android allows nothing shorter than 15 minutes. */
    val intervalMs: Long
        get() {
            val hour = 3_600_000L
            val n = scheduleEvery.coerceIn(1, 10_000).toLong()
            return when (scheduleUnit) {
                "minutes" -> maxOf(15L, n) * 60_000L
                "hours" -> n * hour
                "days" -> n * 24 * hour
                "weekly" -> 7 * 24 * hour
                "biweekly" -> 14 * 24 * hour
                "monthly" -> 30 * 24 * hour
                "yearly" -> 365 * 24 * hour
                else -> 0L
            }
        }
    var wifiOnly: Boolean
        get() = prefs.getBoolean("wifiOnly", true)
        set(v) = prefs.edit().putBoolean("wifiOnly", v).apply()
    var chargingOnly: Boolean
        get() = prefs.getBoolean("chargingOnly", false)
        set(v) = prefs.edit().putBoolean("chargingOnly", v).apply()
    /** Settings: carry on backing up after the phone restarts (the schedule is put back at boot). */
    var startAtBoot: Boolean
        get() = prefs.getBoolean("startAtBoot", true)
        set(v) = prefs.edit().putBoolean("startAtBoot", v).apply()
    /** Settings: a short "SyncSamurai Pro - Sync Backup Agent is running" notice after the phone has started. */
    var bootTip: Boolean
        get() = prefs.getBoolean("bootTip", true)
        set(v) = prefs.edit().putBoolean("bootTip", v).apply()
    /** Sync shortly after photos, videos, music or picked folders change. */
    var watchChanges: Boolean
        get() = prefs.getBoolean("watchChanges", false)
        set(v) = prefs.edit().putBoolean("watchChanges", v).apply()
    /** Let the SyncSamurai PC ask this phone to back up. */
    var allowPcRequests: Boolean
        get() = prefs.getBoolean("allowPcRequests", true)
        set(v) = prefs.edit().putBoolean("allowPcRequests", v).apply()
    /** "Pause all": nothing starts by itself. "Back up now" and the PC's start still run. */
    /** The Active Job panel stays on the file being copied. */
    var keepInView: Boolean
        get() = prefs.getBoolean("keepInView", true)
        set(v) { prefs.edit().putBoolean("keepInView", v).apply() }

    var paused: Boolean
        get() = prefs.getBoolean("paused", false)
        set(v) = prefs.edit().putBoolean("paused", v).apply()
    /** Jobs asked for by hand and waiting to run; "" means all of them. */
    var askedJobs: Set<String>
        get() = prefs.getStringSet("askedJobs", emptySet())?.toSet() ?: emptySet()
        set(v) = prefs.edit().putStringSet("askedJobs", v).apply()
    /** When a backup was last stopped by hand, so the schedule doesn't start it straight again. */
    var stoppedAt: Long
        get() = prefs.getLong("stoppedAt", 0)
        set(v) = prefs.edit().putLong("stoppedAt", v).apply()
    /** Ids of the PC's starts and stops already acted on, newest last. */
    var doneCommands: List<String>
        get() = (prefs.getString("doneCommands", "") ?: "").split(',').filter { it.isNotEmpty() }
        set(v) = prefs.edit().putString("doneCommands", v.takeLast(50).joinToString(",")).apply()
    /** Libraries ("images", "video", "audio") that changed since the last backup. */
    var changedKinds: Set<String>
        get() = prefs.getStringSet("changedKinds", emptySet())?.toSet() ?: emptySet()
        set(v) = prefs.edit().putStringSet("changedKinds", v).apply()
    /** When the last backup that ran to the end did so. */
    var lastBackup: Long
        get() = prefs.getLong("lastBackup", 0)
        set(v) = prefs.edit().putLong("lastBackup", v).apply()
    var lastRun: Long
        get() = prefs.getLong("lastRun", 0)
        set(v) = prefs.edit().putLong("lastRun", v).apply()
    var lastResult: String
        get() = prefs.getString("lastResult", "") ?: ""
        set(v) = prefs.edit().putString("lastResult", v).apply()

    var resources: List<Resource>
        get() {
            val arr = JSONArray(prefs.getString("resources", "[]"))
            return (0 until arr.length()).map { Resource.fromJson(arr.getJSONObject(it)) }
        }
        set(v) = prefs.edit().putString("resources", JSONArray(v.map { it.toJson() }).toString()).apply()

    val isPaired: Boolean get() = server.isNotEmpty() && fingerprint.isNotEmpty() && prefs.contains("token")

    var token: String?
        get() = prefs.getString("token", null)?.let { decrypt(it) }
        set(v) {
            if (v == null) prefs.edit().remove("token").apply() else prefs.edit().putString("token", encrypt(v)).apply()
        }

    fun unpair() {
        prefs.edit().remove("token").remove("server").remove("fingerprint").remove("serverName").apply()
    }

    // ---------- Keystore ----------

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(
            KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .build()
        )
        return gen.generateKey()
    }

    private fun encrypt(plain: String): String {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, key())
        val out = c.iv + c.doFinal(plain.toByteArray())
        return Base64.encodeToString(out, Base64.NO_WRAP)
    }

    private fun decrypt(stored: String): String? = try {
        val all = Base64.decode(stored, Base64.NO_WRAP)
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, all, 0, 12))
        String(c.doFinal(all, 12, all.size - 12))
    } catch (e: Exception) {
        null // key lost (e.g. restored to a new phone): pair again
    }

    companion object {
        private const val KEY_ALIAS = "syncsamurai-agent-token"
    }
}
