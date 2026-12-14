package com.syncsamurai.agent

import org.json.JSONArray
import org.json.JSONObject
import java.io.InputStream
import java.io.OutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import java.security.MessageDigest
import java.security.cert.X509Certificate
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.X509TrustManager

class ServerException(message: String, val status: Int = 0) : Exception(message)

/**
 * The SyncSamurai device-backup protocol (see SyncSamurai.Protocol/Api.cs on the PC).
 * The PC's certificate is self-signed; it is trusted only if its SHA-256 matches [pinned].
 * With pinned = null (pairing handshake only) any certificate is accepted and its fingerprint is recorded in [seenFingerprint].
 */
class Api(server: String, private val pinned: String?, private val token: String? = null) {
    val base = "https://" + normalize(server)
    var seenFingerprint: String? = null
        private set

    private val trust = object : X509TrustManager {
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw java.security.cert.CertificateException()
        override fun checkServerTrusted(chain: Array<out X509Certificate>, authType: String?) {
            val fp = fingerprint(chain[0].encoded)
            seenFingerprint = fp
            if (pinned != null && !fp.equals(pinned, ignoreCase = true)) throw java.security.cert.CertificateException("fingerprint mismatch")
        }
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }
    private val ssl = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), null) }

    private fun open(path: String, method: String): HttpsURLConnection {
        val c = URL(base + path).openConnection() as HttpsURLConnection
        c.sslSocketFactory = ssl.socketFactory
        // The certificate itself is pinned above, so the host name it was issued for doesn't matter (PCs change IPs).
        c.hostnameVerifier = javax.net.ssl.HostnameVerifier { _, _ -> true }
        c.requestMethod = method
        c.connectTimeout = 10_000
        c.readTimeout = 120_000
        c.setRequestProperty("User-Agent", "SyncSamuraiPro-Agent-Android/${BuildConfigLite.VERSION}")
        token?.let { c.setRequestProperty("Authorization", "Bearer $it") }
        return c
    }

    private fun call(path: String, method: String, body: Any?): String {
        val c = open(path, method)
        try {
            if (body != null) {
                c.doOutput = true
                c.setRequestProperty("Content-Type", "application/json")
                val bytes = body.toString().toByteArray()
                c.setFixedLengthStreamingMode(bytes.size)
                c.outputStream.use { it.write(bytes) }
            }
            return read(c)
        } catch (e: SSLHandshakeException) {
            throw ServerException("The PC's certificate doesn't match the one this phone paired with. If SyncSamurai Pro was reinstalled on the PC, pair again.")
        } catch (e: java.io.IOException) {
            throw ServerException("Can't reach the SyncSamurai Pro PC: ${e.message}")
        } finally {
            c.disconnect()
        }
    }

    private fun read(c: HttpURLConnection): String {
        val code = c.responseCode
        if (code in 200..299) return c.inputStream.bufferedReader().use { it.readText() }
        val err = c.errorStream?.bufferedReader()?.use { it.readText() } ?: ""
        val msg = try { JSONObject(err).getString("error") } catch (e: Exception) { "HTTP $code" }
        throw ServerException(msg, code)
    }

    // ---------- endpoints ----------

    fun info(): JSONObject = JSONObject(call("/api/info", "GET", null))

    fun pair(code: String, deviceName: String, version: String): JSONObject =
        JSONObject(call("/api/pair", "POST", JSONObject().put("code", code).put("deviceName", deviceName).put("platform", "Android").put("agentVersion", version)))

    /** Tells the PC how this phone is doing. @return the PC's answer: "backupRequested" and any "commands". */
    fun checkIn(version: String, jobs: List<Pair<String, Boolean>>, watching: Boolean, running: Boolean, allowRequests: Boolean, lastBackupMs: Long,
                applied: List<String>, paused: Boolean): JSONObject {
        val body = JSONObject().put("agentVersion", version).put("platform", "Android")
            .put("jobs", JSONArray(jobs.map { JSONObject().put("name", it.first).put("changed", it.second) }))
            .put("watching", watching).put("running", running).put("allowRequests", allowRequests)
            .put("applied", JSONArray(applied)).put("paused", paused)
        if (lastBackupMs > 0) body.put("lastBackupUnixMs", lastBackupMs)
        return JSONObject(call("/api/v1/checkin", "POST", body))
    }

    /** What a running backup is doing, for the PC's Device Monitor. */
    fun progress(report: JSONObject): JSONObject = JSONObject(call("/api/v1/progress", "POST", report))

    fun hello(version: String, resources: List<String>) {
        call("/api/v1/hello", "POST", JSONObject().put("agentVersion", version).put("platform", "Android").put("resources", JSONArray(resources)))
    }

    /** @return session id and the paths the PC still needs. */
    fun manifest(resource: String, files: List<LocalFile>, complete: Boolean): Pair<String, List<String>> {
        val arr = JSONArray()
        for (f in files) arr.put(JSONObject().put("path", f.path).put("size", f.size).put("mtimeUnixMs", f.mtimeMs))
        val r = JSONObject(call("/api/v1/manifest", "POST", JSONObject().put("resource", resource).put("files", arr).put("complete", complete)))
        val needed = r.getJSONArray("needed")
        return r.getString("sessionId") to (0 until needed.length()).map { needed.getString(it) }
    }

    data class UploadState(val id: String, val offset: Long, val done: Boolean)

    private fun state(o: JSONObject) = UploadState(o.getString("uploadId"), o.getLong("offset"), o.getBoolean("done"))

    fun startUpload(session: String, resource: String, f: LocalFile, sha256: String): UploadState = state(JSONObject(call("/api/v1/upload", "POST",
        JSONObject().put("sessionId", session).put("resource", resource).put("path", f.path).put("size", f.size).put("mtimeUnixMs", f.mtimeMs).put("sha256", sha256))))

    fun sendChunk(id: String, offset: Long, data: ByteArray, length: Int): UploadState {
        val c = open("/api/v1/upload/$id?offset=$offset", "PUT")
        try {
            c.doOutput = true
            c.setRequestProperty("Content-Type", "application/octet-stream")
            c.setFixedLengthStreamingMode(length)
            c.outputStream.use { it.write(data, 0, length) }
            return state(JSONObject(read(c)))
        } catch (e: SSLHandshakeException) {
            throw ServerException("The PC's certificate changed; pair again.")
        } catch (e: java.io.IOException) {
            throw ServerException("Connection to the PC was lost: ${e.message}")
        } finally {
            c.disconnect()
        }
    }

    fun finish(session: String, mirrorDeletes: Boolean, errors: Int): JSONObject =
        JSONObject(call("/api/v1/finish", "POST", JSONObject().put("sessionId", session).put("mirrorDeletes", mirrorDeletes).put("errors", errors)))

    /** Free space where this backup is kept on the PC; null when an older PC app can't say. */
    fun pcFree(resource: String): Long? = try {
        JSONObject(call("/api/v1/space?resource=" + enc(resource), "GET", null)).let { if (it.isNull("free")) null else it.getLong("free") }
    } catch (e: ServerException) { if (e.status == 404) null else throw e }

    fun backupSet(resource: String, set: JSONObject) {
        try { call("/api/v1/backup-set?resource=" + enc(resource), "POST", set) } catch (e: ServerException) { if (e.status != 404) throw e }
    }

    fun resources(): List<String> { val a = JSONArray(call("/api/v1/resources", "GET", null)); return (0 until a.length()).map { a.getString(it) } }

    fun files(resource: String): JSONArray = JSONArray(call("/api/v1/files?resource=" + enc(resource), "GET", null))

    fun download(resource: String, path: String, out: OutputStream) {
        val c = open("/api/v1/file?resource=${enc(resource)}&path=${enc(path)}", "GET")
        try {
            if (c.responseCode != 200) read(c)
            c.inputStream.use { it.copyTo(out, 1 shl 16) }
        } finally {
            c.disconnect()
        }
    }

    companion object {
        const val DEFAULT_PORT = 47321
        const val CHUNK = 4 * 1024 * 1024

        fun normalize(server: String): String {
            var s = server.trim().removePrefix("https://").removePrefix("HTTPS://").trimEnd('/')
            if (!s.contains(':')) s += ":$DEFAULT_PORT"
            return s
        }

        fun fingerprint(der: ByteArray): String = MessageDigest.getInstance("SHA-256").digest(der).joinToString(":") { "%02X".format(it) }
        fun short(fp: String) = fp.split(':').take(8).joinToString(":")
        private fun enc(s: String) = URLEncoder.encode(s, "UTF-8").replace("+", "%20")

        /** Same rule as the PC: forward slashes, no "..", nothing absolute. */
        fun safePath(p: String): Boolean = p.isNotEmpty() && p.length <= 4096 && !p.startsWith("/") && !p.contains('\\') && !p.contains('\u0000') &&
            p.split('/').none { it.isEmpty() || it == "." || it == ".." }

        fun sha256(input: InputStream): String {
            val md = MessageDigest.getInstance("SHA-256")
            val buf = ByteArray(1 shl 16)
            input.use { while (true) { val n = it.read(buf); if (n < 0) break; md.update(buf, 0, n) } }
            return md.digest().joinToString("") { "%02X".format(it) }
        }
    }
}

/** Avoids enabling AGP's BuildConfig generation just for the version string. */
object BuildConfigLite {
    var VERSION = "1.0"
}
