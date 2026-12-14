package com.syncsamurai.agent

import android.content.ContentUris
import android.content.Context
import android.net.Uri
import android.os.Build
import android.provider.DocumentsContract
import android.provider.MediaStore
import org.json.JSONArray
import org.json.JSONObject
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** A file on the phone: its path as the PC will show it, and where to read it from. */
data class LocalFile(val path: String, val size: Long, val mtimeMs: Long, val uri: Uri)

data class Report(var checked: Int = 0, var sent: Int = 0, var bytes: Long = 0, var errors: Int = 0, var recycled: Int = 0, val warnings: MutableList<String> = mutableListOf()) {
    fun summary(): String = "$checked file(s) checked, $sent sent (${"%.1f".format(bytes / 1048576.0)} MB)" +
        (if (recycled > 0) ", $recycled removed on the PC (kept in Recycle)" else "") +
        (if (errors > 0) ", $errors could not be read" else "") +
        (if (warnings.isNotEmpty()) ". " + warnings.joinToString(" ") else "")
}

/** Counts what a running backup is doing and tells the PC about once a second. It must never get in the backup's way. */
private class Tracker(private val context: Context, private val api: Api, names: List<String>) {
    class Job(val name: String) {
        @Volatile var state = "waiting"
        @Volatile var files = 0
        @Volatile var bytes = 0L
        @Volatile var toSend = 0
        @Volatile var bytesToSend = 0L
        @Volatile var sent = 0
        @Volatile var bytesSent = 0L
        @Volatile var errors = 0
        @Volatile var started = 0L
        @Volatile var ended = 0L
        fun json(now: Long): JSONObject = JSONObject().put("name", name).put("state", state).put("files", files).put("bytes", bytes)
            .put("filesToSend", toSend).put("bytesToSend", bytesToSend).put("filesSent", sent).put("bytesSent", bytesSent).put("errors", errors)
            .put("durationMs", if (started == 0L) 0 else (if (ended > 0) ended else now) - started)
    }

    val jobs = names.map { Job(it) }
    @Volatile var current = ""
    @Volatile private var state = "running"
    @Volatile private var message = ""
    private val runId = java.util.UUID.randomUUID().toString().replace("-", "")
    private val started = System.currentTimeMillis()
    private var told = 0L   // how far the PC has heard about single files
    private val filesAReport = 1500
    private val sender = Thread {
        try { while (state == "running") { send(); Thread.sleep(1000) } } catch (e: InterruptedException) { }
    }.apply { name = "SyncSamuraiProgress"; isDaemon = true; start() }

    private fun fileJson(f: ActiveRun.Item): JSONObject = JSONObject().put("id", f.id).put("job", f.job)
        .put("path", if (f.folder.isEmpty()) f.name else "${f.folder}/${f.name}").put("size", f.size).put("mtimeMs", f.mtimeMs)
        .put("action", if (" → " in f.job) "copy" else "send")
        .put("state", when (f.state) { ActiveRun.COPYING -> "copying"; ActiveRun.DONE -> "done"; ActiveRun.FAILED -> "failed"; else -> "waiting" })
        .put("percent", f.percent.coerceIn(0, 100)).put("message", "")

    /** True when the report got through and there are more files to tell about. */
    @Synchronized private fun send(): Boolean {
        try {
            val now = System.currentTimeMillis()
            val (files, seq) = ActiveRun.changedSince(told, filesAReport)
            val answer = api.progress(JSONObject().put("runId", runId).put("state", state).put("startedUnixMs", started).put("durationMs", now - started)
                .put("currentFile", current).put("message", message).put("jobs", JSONArray(jobs.map { it.json(now) }))
                .put("files", JSONArray(files.map { fileJson(it) })))
            told = seq
            // A Stop pressed on the PC comes back on the report, so it doesn't wait for the next check-in.
            if (state == "running") PcCommands.take(context, answer.optJSONArray("commands"))
            return files.size == filesAReport
        } catch (e: Exception) { return false /* only the monitor misses out */ }
    }

    fun finish(how: String, text: String) {
        message = text
        current = ""
        for (j in jobs.filter { it.state == "scanning" || it.state == "sending" }) { j.state = "failed"; j.ended = System.currentTimeMillis() }
        state = how
        sender.interrupt()
        try { sender.join(3000) } catch (e: InterruptedException) { }
        var rounds = 0
        while (send() && ++rounds < 100) { }   // how it ended, and any files still to tell about
    }
}

object Backup {
    @Volatile var running = false
        private set
    @Volatile var progress = ""
        private set

    @Volatile private var stopAll = false
    private val skip = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()

    /** Stops the running backup, or one job of it (now or when its turn comes). */
    fun stop(job: String) {
        if (!running) return
        if (job.isEmpty()) stopAll = true else skip.add(job)
    }

    private val log = ArrayDeque<String>()

    fun log(context: Context, line: String) {
        val stamped = SimpleDateFormat("MM-dd HH:mm:ss", Locale.US).format(Date()) + " " + line
        synchronized(log) { log.addLast(stamped); while (log.size > 200) log.removeFirst() }
        try { context.openFileOutput("agent.log", Context.MODE_APPEND).use { it.write((stamped + "\n").toByteArray()) } } catch (e: Exception) { }
    }

    fun recentLog(context: Context): List<String> = try {
        context.openFileInput("agent.log").bufferedReader().readLines().takeLast(60)
    } catch (e: Exception) { synchronized(log) { log.toList() } }

    /**
     * Backs up every enabled resource. Safe to stop at any point (Android may end a background job):
     * finished files are on the PC, and a half-sent file resumes where it stopped next time.
     */
    fun run(context: Context, only: Set<String> = emptySet(), shouldStop: () -> Boolean = { false }): Report {
        val cfg = Config(context)
        val token = cfg.token ?: throw ServerException("This phone isn't paired with a SyncSamurai Pro PC.")
        synchronized(this) { if (running) throw ServerException("A backup is already running."); stopAll = false; skip.clear(); running = true }
        fun halted(job: String) = shouldStop() || stopAll || job in skip
        val report = Report()
        var tracker: Tracker? = null
        try {
            BuildConfigLite.VERSION = context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "1.0"
            val resources = cfg.resources.filter { it.enabled && (only.isEmpty() || it.name in only) }
            // Extra targets first: they are on the phone's side, so they are copied even when the PC is away.
            val mirrored = HashSet<String>()
            ActiveRun.clear()
            for (res in resources.filter { it.extraTargets.isNotEmpty() }) {
                if (halted(res.name)) continue
                val (files, listErrors) = try { list(context, res) } catch (e: SecurityException) { continue }
                val m = Targets.run(context, res, files, listErrors == 0, { halted(res.name) }) { progress = it }
                report.sent += m.copied
                report.bytes += m.bytes
                report.recycled += m.removed
                report.errors += m.errors
                report.warnings += m.warnings
                log(context, "[${res.name}] extra targets: ${m.copied} copied, ${m.removed} removed, ${m.errors} problem(s)")
                mirrored.add(res.name)
            }
            val api = Discovery.connect(context, cfg, token)
            api.hello(BuildConfigLite.VERSION, resources.map { it.name })
            val changedBefore = cfg.changedKinds
            cfg.changedKinds = changedBefore - resources.map { it.kind }.toSet() // anything that changes from now on is marked again
            val counts = Tracker(context, api, resources.map { it.name })
            tracker = counts
            for ((index, res) in resources.withIndex()) {
                if (shouldStop() || stopAll) break
                val job = counts.jobs[index]
                if (res.name in skip) { job.state = "skipped"; continue }
                job.state = "scanning"
                job.started = System.currentTimeMillis()
                progress = "${res.name}: listing…"
                val (files, listErrors) = try { list(context, res) } catch (e: SecurityException) {
                    report.warnings += "No permission for '${res.name}' any more; open the app to allow it again."
                    log(context, "[${res.name}] permission lost: ${e.message}")
                    job.state = "skipped"
                    continue
                }
                report.checked += files.size
                report.errors += listErrors
                job.files = files.size
                job.bytes = files.sumOf { it.size }
                job.errors = listErrors
                val (session, needed) = api.manifest(res.name, files, complete = listErrors == 0)
                log(context, "[${res.name}] ${files.size} files, ${needed.size} to send")
                val byPath = files.associateBy { it.path }
                job.toSend = needed.size
                job.bytesToSend = needed.sumOf { byPath[it]?.size ?: 0L }
                job.state = "sending"
                val shown = ActiveRun.add(res.name, needed, { byPath[it]?.mtimeMs ?: 0L }) { byPath[it]?.size ?: 0L }
                var resErrors = listErrors
                for ((i, p) in needed.withIndex()) {
                    if (halted(res.name)) break
                    val f = byPath[p] ?: continue
                    progress = "${res.name}: ${i + 1}/${needed.size} ${f.path.substringAfterLast('/')}"
                    counts.current = f.path
                    val line = shown[i]
                    ActiveRun.mark(line, ActiveRun.COPYING)
                    val before = job.bytesSent
                    try {
                        report.bytes += upload(context, api, session, res.name, f, { halted(res.name) }) { done ->
                            job.bytesSent = before + done
                            ActiveRun.mark(line, ActiveRun.COPYING, (done * 100 / maxOf(1L, f.size)).toInt().coerceIn(0, 100))
                        }
                        report.sent++
                        if (!halted(res.name)) { job.sent++; job.bytesSent = before + f.size }
                        ActiveRun.mark(line, if (halted(res.name)) ActiveRun.WAITING else ActiveRun.DONE)
                    } catch (e: java.io.IOException) {
                        resErrors++; report.errors++; job.errors++
                        ActiveRun.mark(line, ActiveRun.FAILED)
                        log(context, "[${res.name}] couldn't send '${f.path}': ${e.message}")
                    } catch (e: ServerException) {
                        if (e.status != 422 && e.status != 404) throw e
                        resErrors++; report.errors++; job.errors++
                        ActiveRun.mark(line, ActiveRun.FAILED)
                        log(context, "[${res.name}] '${f.path}': ${e.message}")
                    }
                }
                // Deletions are mirrored only after a full, error-free pass.
                val stopped = halted(res.name)
                val fin = api.finish(session, res.mirrorDeletes && !stopped, if (stopped) 1 else resErrors)
                report.recycled += fin.optInt("recycled")
                if (res.name in mirrored) api.backupSet(res.name, Targets.setJson(context, res, 1))
                job.state = if (stopped) "failed" else "done"
                job.ended = System.currentTimeMillis()
                fin.optString("warning").takeIf { it.isNotEmpty() && it != "null" }?.let { report.warnings += it; log(context, "[${res.name}] PC says: $it") }
            }
            cfg.lastRun = System.currentTimeMillis()
            val byHand = stopAll || skip.isNotEmpty()
            val cut = shouldStop() || byHand
            if (byHand) cfg.stoppedAt = cfg.lastRun
            if (cut) cfg.changedKinds = cfg.changedKinds + changedBefore else if (only.isEmpty()) cfg.lastBackup = cfg.lastRun
            cfg.lastResult = (if (byHand) "Stopped. " else if (cut) "Paused by Android; continues next time. " else "") + report.summary()
            log(context, "Backup finished: " + report.summary())
            counts.finish(if (cut) "failed" else "done", cfg.lastResult)
            return report
        } catch (e: ServerException) {
            cfg.lastRun = System.currentTimeMillis()
            cfg.lastResult = "Failed: " + e.message
            log(context, "Backup failed: " + e.message)
            tracker?.finish("failed", e.message ?: "failed")
            throw e
        } catch (e: Exception) {
            tracker?.finish("failed", e.message ?: "failed")
            throw e
        } finally {
            progress = ""
            running = false
        }
    }

    private fun upload(context: Context, api: Api, session: String, resource: String, f: LocalFile, shouldStop: () -> Boolean, progress: (Long) -> Unit): Long {
        val cr = context.contentResolver
        val sha = Api.sha256(cr.openInputStream(f.uri) ?: throw java.io.IOException("can't open"))
        var state = api.startUpload(session, resource, f, sha)
        var sent = 0L
        val buf = ByteArray(Api.CHUNK)
        cr.openInputStream(f.uri)?.use { input ->
            var pos = 0L
            while (!state.done) {
                if (shouldStop()) return sent
                // Skip to where the PC is (it may already have part of the file from an earlier, interrupted run).
                while (pos < state.offset) { val s = input.skip(state.offset - pos); if (s <= 0) throw java.io.IOException("file got shorter"); pos += s }
                if (pos > state.offset) throw java.io.IOException("resend needed")
                var n = 0
                while (n < buf.size) { val r = input.read(buf, n, buf.size - n); if (r < 0) break; n += r }
                if (n == 0) throw java.io.IOException("the file changed while backing up")
                state = api.sendChunk(state.id, state.offset, buf, n)
                pos += n
                sent += n
                progress(if (state.done) f.size else state.offset)
            }
        } ?: throw java.io.IOException("can't open")
        return sent
    }

    // ---------- listing ----------

    fun mediaPermission(kind: String): String = when {
        Build.VERSION.SDK_INT < 33 -> android.Manifest.permission.READ_EXTERNAL_STORAGE
        kind == "images" -> android.Manifest.permission.READ_MEDIA_IMAGES
        kind == "video" -> android.Manifest.permission.READ_MEDIA_VIDEO
        else -> android.Manifest.permission.READ_MEDIA_AUDIO
    }

    /** Full access only: with "selected photos only", the app can't tell deleted photos from hidden ones. */
    fun hasMedia(context: Context, kind: String) =
        context.checkSelfPermission(mediaPermission(kind)) == android.content.pm.PackageManager.PERMISSION_GRANTED

    fun list(context: Context, res: Resource): Pair<List<LocalFile>, Int> = when (res.kind) {
        "images" -> media(context, MediaStore.Images.Media.EXTERNAL_CONTENT_URI) to 0
        "video" -> media(context, MediaStore.Video.Media.EXTERNAL_CONTENT_URI) to 0
        "audio" -> media(context, MediaStore.Audio.Media.EXTERNAL_CONTENT_URI) to 0
        "tree" -> tree(context, Uri.parse(res.uri))
        else -> emptyList<LocalFile>() to 0
    }

    private fun media(context: Context, collection: Uri): List<LocalFile> {
        // A partial list must never pass for a complete one: the PC would treat the rest as deleted.
        val kind = when (collection) {
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI -> "images"
            MediaStore.Video.Media.EXTERNAL_CONTENT_URI -> "video"
            else -> "audio"
        }
        if (!hasMedia(context, kind)) throw SecurityException("no full access to the media library")
        val out = ArrayList<LocalFile>()
        val cols = mutableListOf(MediaStore.MediaColumns._ID, MediaStore.MediaColumns.DISPLAY_NAME, MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DATE_MODIFIED)
        if (Build.VERSION.SDK_INT >= 29) cols += MediaStore.MediaColumns.RELATIVE_PATH else cols += MediaStore.MediaColumns.DATA
        val selection = if (Build.VERSION.SDK_INT >= 29) "${MediaStore.MediaColumns.IS_PENDING}=0" else null
        val seen = HashSet<String>()
        val keepLocation = context.checkSelfPermission(android.Manifest.permission.ACCESS_MEDIA_LOCATION) == android.content.pm.PackageManager.PERMISSION_GRANTED
        val cursor = context.contentResolver.query(collection, cols.toTypedArray(), selection, null, null)
            ?: throw SecurityException("the media library can't be read")
        cursor.use { c ->
            while (c.moveToNext()) {
                val id = c.getLong(0)
                val name = c.getString(1) ?: continue
                val size = c.getLong(2)
                val mtime = c.getLong(3) * 1000
                val folder = if (Build.VERSION.SDK_INT >= 29) (c.getString(4) ?: "").trim('/')
                             else (c.getString(4) ?: "").substringBeforeLast('/').substringAfter("/emulated/0/", "").trim('/')
                var path = if (folder.isEmpty()) name else "$folder/$name"
                if (!Api.safePath(path)) continue
                if (!seen.add(path)) path = "$folder/${id}_$name".trim('/')
                var uri = ContentUris.withAppendedId(collection, id)
                // With "Allow photo location", keep GPS data in the copy (Android removes it otherwise).
                if (Build.VERSION.SDK_INT >= 29 && collection != MediaStore.Audio.Media.EXTERNAL_CONTENT_URI && keepLocation) {
                    try { uri = MediaStore.setRequireOriginal(uri) } catch (e: Exception) { }
                }
                out += LocalFile(path, size, mtime, uri)
            }
        }
        return out
    }

    /** Walks a folder the user picked in the system file picker. */
    private fun tree(context: Context, treeUri: Uri): Pair<List<LocalFile>, Int> {
        val out = ArrayList<LocalFile>()
        var errors = 0
        val rootId = DocumentsContract.getTreeDocumentId(treeUri)
        val stack = ArrayDeque<Pair<String, String>>() // documentId to relative path
        stack.addLast(rootId to "")
        val cols = arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID, DocumentsContract.Document.COLUMN_DISPLAY_NAME,
            DocumentsContract.Document.COLUMN_MIME_TYPE, DocumentsContract.Document.COLUMN_SIZE, DocumentsContract.Document.COLUMN_LAST_MODIFIED)
        while (stack.isNotEmpty()) {
            val (docId, rel) = stack.removeLast()
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(treeUri, docId)
            val cursor = try { context.contentResolver.query(children, cols, null, null, null) } catch (e: Exception) { null }
            if (cursor == null) { errors++; continue }
            cursor.use { c ->
                while (c.moveToNext()) {
                    val id = c.getString(0)
                    val name = c.getString(1) ?: continue
                    val path = if (rel.isEmpty()) name else "$rel/$name"
                    if (c.getString(2) == DocumentsContract.Document.MIME_TYPE_DIR) { stack.addLast(id to path); continue }
                    if (!Api.safePath(path) || name.endsWith(".tmp")) continue
                    out += LocalFile(path, c.getLong(3), c.getLong(4), DocumentsContract.buildDocumentUriUsingTree(treeUri, id))
                }
            }
        }
        return out to errors
    }

    // ---------- restore ----------

    /** Copies a resource from the PC into a folder the user picked. Files already there are left alone. */
    fun restore(context: Context, resource: String, targetTree: Uri): Pair<Int, Int> {
        val cfg = Config(context)
        val api = Discovery.connect(context, cfg, cfg.token ?: throw ServerException("Not paired"))
        val files = api.files(resource)
        var restored = 0
        var skipped = 0
        val cr = context.contentResolver
        val rootDoc = DocumentsContract.buildDocumentUriUsingTree(targetTree, DocumentsContract.getTreeDocumentId(targetTree))
        val dirCache = HashMap<String, Uri>()
        dirCache[""] = rootDoc
        for (i in 0 until files.length()) {
            val f = files.getJSONObject(i)
            val path = f.getString("path")
            if (!Api.safePath(path)) { skipped++; continue }
            val dirPath = path.substringBeforeLast('/', "")
            val name = path.substringAfterLast('/')
            val dir = ensureDir(context, dirCache, dirPath) ?: run { skipped++; null } ?: continue
            if (findChild(context, dir, name) != null) { skipped++; continue }
            progress = "Restoring ${i + 1}/${files.length()} $name"
            val doc = DocumentsContract.createDocument(cr, dir, "application/octet-stream", name) ?: run { skipped++; null } ?: continue
            cr.openOutputStream(doc)?.use { api.download(resource, path, it) }
            restored++
        }
        progress = ""
        log(context, "Restored $restored file(s) of '$resource'" + if (skipped > 0) ", $skipped already there or skipped" else "")
        return restored to skipped
    }

    private fun ensureDir(context: Context, cache: HashMap<String, Uri>, path: String): Uri? {
        cache[path]?.let { return it }
        val parent = ensureDir(context, cache, path.substringBeforeLast('/', "")) ?: return null
        val name = path.substringAfterLast('/')
        val existing = findChild(context, parent, name)
        val dir = existing ?: DocumentsContract.createDocument(context.contentResolver, parent, DocumentsContract.Document.MIME_TYPE_DIR, name)
        if (dir != null) cache[path] = dir
        return dir
    }

    private fun findChild(context: Context, dirDoc: Uri, name: String): Uri? {
        val children = DocumentsContract.buildChildDocumentsUriUsingTree(dirDoc, DocumentsContract.getDocumentId(dirDoc))
        context.contentResolver.query(children, arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID, DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)?.use { c ->
            while (c.moveToNext()) if (c.getString(1) == name) return DocumentsContract.buildDocumentUriUsingTree(dirDoc, c.getString(0))
        }
        return null
    }
}
