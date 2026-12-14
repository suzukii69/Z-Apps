package com.syncsamurai.agent

import android.content.Context
import android.net.Uri
import android.os.Build
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import android.system.Os
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.security.MessageDigest
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

/**
 * Multi-target backups: besides the SyncSamurai PC, a job can copy to folders this phone can write to (an SD card,
 * a USB stick, another folder). This works without the PC.
 */
object Targets {
    private const val INTERNAL = "_ssync"
    const val DEFAULT_FILL = 85.0
    const val FILL_CEILING = 99.5
    private const val SET_PREFIX = "SyncSamurai-backup-set."

    private data class Doc(val id: String, val size: Long)

    fun label(context: Context, uri: String): String {
        val id = DocumentsContract.getTreeDocumentId(Uri.parse(uri))
        val volume = id.substringBefore(':')
        val path = id.substringAfter(':', "")
        return (if (volume == "primary") "Phone" else "Drive $volume") + (if (path.isEmpty()) "" else ": $path")
    }

    /** Why this folder can't be a target of the job, or null. */
    fun problem(res: Resource, target: String): String? {
        val t = DocumentsContract.getTreeDocumentId(Uri.parse(target)).trimEnd('/') + "/"
        val others = res.extraTargets + if (res.kind == "tree") listOf(res.uri) else emptyList()
        for (o in others) {
            val id = DocumentsContract.getTreeDocumentId(Uri.parse(o)).trimEnd('/') + "/"
            if (t.startsWith(id) || id.startsWith(t) || (id.endsWith(":/") && t.startsWith(id.dropLast(1))) || (t.endsWith(":/") && id.startsWith(t.dropLast(1))))
                return "That folder overlaps the folder being backed up or another target. Each needs to be a folder of its own."
        }
        return null
    }

    private fun root(tree: Uri): Uri = DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree))

    /** How full the drive would be, 0 to 100, after writing [need] more bytes. */
    fun fillAfter(space: Pair<Long, Long>, need: Long): Double =
        if (space.second <= 0) 0.0 else minOf(100.0, 100.0 * (space.second.toDouble() - space.first + need) / space.second)

    /** (free, total) where the folder is, found by writing an empty file there; null when it can't be told. */
    fun space(context: Context, target: String): Pair<Long, Long>? = try {
        val tree = Uri.parse(target)
        val probe = DocumentsContract.createDocument(context.contentResolver, root(tree), "application/octet-stream", "syncsamurai-space.tmp")!!
        try {
            context.contentResolver.openFileDescriptor(probe, "w")!!.use { val s = Os.fstatvfs(it.fileDescriptor); (s.f_bavail * s.f_frsize) to (s.f_blocks * s.f_frsize) }
        } finally { DocumentsContract.deleteDocument(context.contentResolver, probe) }
    } catch (e: Exception) { null }

    /** Everything in a target: files by their path, and the folders. */
    private fun walk(context: Context, tree: Uri): Pair<HashMap<String, Doc>, HashMap<String, String>> {
        val files = HashMap<String, Doc>()
        val dirs = hashMapOf("" to DocumentsContract.getTreeDocumentId(tree))
        val stack = ArrayDeque<String>()
        stack.addLast("")
        val cols = arrayOf(Document.COLUMN_DOCUMENT_ID, Document.COLUMN_DISPLAY_NAME, Document.COLUMN_MIME_TYPE, Document.COLUMN_SIZE)
        while (stack.isNotEmpty()) {
            val rel = stack.removeLast()
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(tree, dirs[rel])
            (context.contentResolver.query(children, cols, null, null, null) ?: throw java.io.IOException("can't read the folder")).use { c ->
                while (c.moveToNext()) {
                    val name = c.getString(1) ?: continue
                    val path = if (rel.isEmpty()) name else "$rel/$name"
                    if (c.getString(2) == Document.MIME_TYPE_DIR) { dirs[path] = c.getString(0); stack.addLast(path) }
                    else files[path] = Doc(c.getString(0), c.getLong(3))
                }
            }
        }
        return files to dirs
    }

    private fun ensureDir(context: Context, tree: Uri, dirs: HashMap<String, String>, path: String): Uri {
        dirs[path]?.let { return DocumentsContract.buildDocumentUriUsingTree(tree, it) }
        val parent = ensureDir(context, tree, dirs, path.substringBeforeLast('/', ""))
        val made = DocumentsContract.createDocument(context.contentResolver, parent, Document.MIME_TYPE_DIR, path.substringAfterLast('/'))
            ?: throw java.io.IOException("can't make the folder $path")
        dirs[path] = DocumentsContract.getDocumentId(made)
        return made
    }

    private fun write(context: Context, tree: Uri, dirs: HashMap<String, String>, path: String, from: Uri): Uri {
        val cr = context.contentResolver
        val dir = ensureDir(context, tree, dirs, path.substringBeforeLast('/', ""))
        val doc = DocumentsContract.createDocument(cr, dir, "application/octet-stream", path.substringAfterLast('/'))
            ?: throw java.io.IOException("can't create")
        try {
            (cr.openInputStream(from) ?: throw java.io.IOException("can't open")).use { input ->
                (cr.openOutputStream(doc) ?: throw java.io.IOException("can't write")).use { input.copyTo(it, 1 shl 16) }
            }
        } catch (e: Exception) {
            try { DocumentsContract.deleteDocument(cr, doc) } catch (x: Exception) { }
            throw e
        }
        return doc
    }

    private fun stateFile(context: Context, job: String, target: String) = File(context.filesDir,
        "mirror-" + MessageDigest.getInstance("SHA-256").digest("$job\n$target".toByteArray()).joinToString("") { "%02x".format(it) }.take(24) + ".json")

    /** Path -> "size:modified" of what was copied there. */
    private fun readState(f: File): HashMap<String, String> {
        val map = HashMap<String, String>()
        try { val o = JSONObject(f.readText()); for (k in o.keys()) map[k] = o.getString(k) } catch (e: Exception) { }
        return map
    }

    private fun stamp(f: LocalFile) = "${f.size}:${f.mtimeMs}"

    fun needed(context: Context, res: Resource, target: String, files: List<LocalFile>): List<LocalFile> {
        val had = readState(stateFile(context, res.name, target))
        val there = try { walk(context, Uri.parse(target)).first } catch (e: Exception) { HashMap<String, Doc>() }
        return files.filter { had[it.path] != stamp(it) || there[it.path]?.size != it.size }
    }

    data class Result(var copied: Int = 0, var bytes: Long = 0, var removed: Int = 0, var errors: Int = 0, val warnings: MutableList<String> = mutableListOf())

    /**
     * Brings every extra target of a job up to date. Only files this job copied are ever removed, and removed or
     * replaced files are first copied to the target's "_ssync/Recycle".
     */
    fun run(context: Context, res: Resource, files: List<LocalFile>, complete: Boolean, shouldStop: () -> Boolean, progress: (String) -> Unit): Result {
        val result = Result()
        val cr = context.contentResolver
        val source = files.filter { !it.path.startsWith("$INTERNAL/") && !(it.path.startsWith(SET_PREFIX) && '/' !in it.path) }
        for ((i, target) in res.extraTargets.withIndex()) {
            if (shouldStop()) break
            val label = "Target ${i + 2}"
            fun warn(why: String) { result.warnings.add("'${res.name}' $label: $why"); Backup.log(context, "[${res.name}] $label: $why") }
            val tree = Uri.parse(target)
            val (there, dirs) = try { walk(context, tree) } catch (e: Exception) { warn("not available; left for next time."); continue }
            val stateFile = stateFile(context, res.name, target)
            val state = readState(stateFile)
            val needed = source.filter { state[it.path] != stamp(it) || there[it.path]?.size != it.size }
            val need = needed.sumOf { it.size }
            val space = space(context, target)
            if (space != null && need > space.first) { warn("not enough space: needs ${size(need)}, ${size(space.first)} free."); continue }
            if (space != null && need > 0 && fillAfter(space, need) > res.maxFill) {
                warn("storage limit: the drive would be %.1f%% full, over this job's limit of %.1f%%.".format(fillAfter(space, need), res.maxFill))
                continue
            }

            val recycle = "$INTERNAL/Recycle/" + SimpleDateFormat("yyyy-MM-dd_HHmmss", Locale.US).format(Date())
            fun keep(path: String, doc: Doc) {
                val old = DocumentsContract.buildDocumentUriUsingTree(tree, doc.id)
                write(context, tree, dirs, "$recycle/$path", old)
                DocumentsContract.deleteDocument(cr, old)
            }

            try {
                // Keeps copied photos and music out of the phone's libraries, so they are not backed up again.
                if (".nomedia" !in there) DocumentsContract.createDocument(cr, root(tree), "application/octet-stream", ".nomedia")
                val sizes = needed.associate { it.path to it.size }
                val shown = ActiveRun.add("${res.name} → $label", needed.map { it.path }) { sizes[it] ?: 0L }
                for ((n, f) in needed.withIndex()) {
                    if (shouldStop()) break
                    ActiveRun.mark(shown[n], ActiveRun.COPYING, -1)
                    progress("${res.name} → $label: ${n + 1}/${needed.size} ${f.path.substringAfterLast('/')}")
                    try {
                        there[f.path]?.let { keep(f.path, it) }
                        write(context, tree, dirs, f.path, f.uri)
                        state[f.path] = stamp(f)
                        ActiveRun.mark(shown[n], ActiveRun.DONE)
                        result.copied++
                        result.bytes += f.size
                    } catch (e: Exception) {
                        state.remove(f.path)
                        ActiveRun.mark(shown[n], ActiveRun.FAILED)
                        result.errors++
                        Backup.log(context, "[${res.name}] $label: couldn't copy '${f.path}': ${e.message}")
                    }
                }
                if (res.mirrorDeletes && complete && source.isNotEmpty() && !shouldStop()) {
                    val present = source.map { it.path }.toHashSet()
                    val gone = state.keys.filter { it !in present }
                    if (state.size >= 20 && gone.size * 2 > state.size) warn("${gone.size} of ${state.size} files disappeared from the phone; the target kept them.")
                    else for (path in gone) {
                        try {
                            there[path]?.let { keep(path, it); result.removed++ }
                            state.remove(path)
                        } catch (e: Exception) { result.errors++ }
                    }
                }
                val name = setName(res)
                there[name]?.let { DocumentsContract.deleteDocument(cr, DocumentsContract.buildDocumentUriUsingTree(tree, it.id)) }
                val note = DocumentsContract.createDocument(cr, root(tree), "application/octet-stream", name)
                if (note != null) cr.openOutputStream(note)?.use { it.write(setJson(context, res, i + 1).toString(2).toByteArray()) }
            } catch (e: Exception) {
                warn(e.message ?: "failed"); result.errors++
            } finally {
                stateFile.writeText(JSONObject(state as Map<*, *>).toString())
            }
        }
        return result
    }

    /** The same for a job every time: it names the backup set file. */
    private fun jobId(res: Resource) = MessageDigest.getInstance("SHA-256")
        .digest("${Build.MANUFACTURER} ${Build.MODEL}\n${res.name}".toByteArray()).joinToString("") { "%02x".format(it) }.take(32)

    private fun setName(res: Resource) = SET_PREFIX + jobId(res).take(8) + ".json"

    /** The same file the PC app and the computer agents write. */
    fun setJson(context: Context, res: Resource, thisTarget: Int): JSONObject {
        val now = SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US).apply { timeZone = TimeZone.getTimeZone("UTC") }.format(Date())
        fun folder(path: String) = JSONObject().put("Path", path).put("VolumeLabel", "")
        val from = if (res.kind == "tree") label(context, res.uri) else res.name
        return JSONObject().put("JobName", res.name).put("JobId", jobId(res)).put("WrittenUtc", now).put("Computer", Config(context).deviceName)
            .put("Source", folder(from)).put("Targets", JSONArray(res.extraTargets.map { folder(label(context, it)) })).put("ThisTarget", thisTarget)
    }

    /** Copies a target back into a folder the user picked, using the note left in it. Files already there are kept. */
    fun restore(context: Context, from: Uri, to: Uri): Pair<Int, Int> {
        val (files, _) = walk(context, from)
        if (files.keys.none { it.startsWith(SET_PREFIX) && it.endsWith(".json") })
            throw ServerException("That folder has no SyncSamurai backup-set file, so it isn't a backup target.")
        val (there, dirs) = walk(context, to)
        var restored = 0
        var skipped = 0
        for ((path, doc) in files) {
            if (path == ".nomedia" || path.startsWith("$INTERNAL/") || (path.startsWith(SET_PREFIX) && '/' !in path)) continue
            if (path in there) { skipped++; continue }
            write(context, to, dirs, path, DocumentsContract.buildDocumentUriUsingTree(from, doc.id))
            restored++
        }
        Backup.log(context, "Restored $restored file(s) from a target" + if (skipped > 0) ", $skipped already there" else "")
        return restored to skipped
    }

    fun size(b: Long): String = if (b >= 1L shl 30) "%.2f GB".format(b / (1L shl 30).toDouble()) else "%.1f MB".format(b / 1048576.0)

    /** Per target: what the job needs there and what is free; the whole is also checked per drive. */
    fun spaceReport(context: Context, res: Resource, pcFree: Long?): String {
        val files = Backup.list(context, res).first
        val all = files.sumOf { it.size }
        val lines = StringBuilder()
        var total = all
        val short = mutableListOf<String>()
        val drives = HashMap<String, Pair<Long, Long>>() // drive -> need, free
        val full = mutableListOf<String>()
        fun line(name: String, need: Long, free: Long?) {
            val fits = free == null || need <= free
            if (!fits) short.add(name)
            lines.append(if (fits) "✔  " else "✖  ").append("$name: needs ${size(need)}, ")
                .append(if (free == null) "free space unknown" else "${size(free)} free" + if (fits) "" else " — NOT ENOUGH").append('\n')
        }
        line("Target 1 (the PC)", all, pcFree)
        for ((i, t) in res.extraTargets.withIndex()) {
            val need = needed(context, res, t, files).sumOf { it.size }
            val space = space(context, t)
            val free = space?.first
            total += need
            line("Target ${i + 2} (${label(context, t)})", need, free)
            if (space != null && need <= space.first && fillAfter(space, need) > DEFAULT_FILL)
                full.add("Target ${i + 2} (%.1f%% full)".format(fillAfter(space, need)))
            if (free != null) {
                val drive = DocumentsContract.getTreeDocumentId(Uri.parse(t)).substringBefore(':')
                drives[drive] = ((drives[drive]?.first ?: 0L) + need) to free
            }
        }
        val crowded = drives.filter { it.value.first > it.value.second }.keys
        lines.append("All ${res.extraTargets.size + 1} targets together need ${size(total)}.")
        lines.append(when {
            short.isNotEmpty() -> " NOT ENOUGH SPACE on: ${short.joinToString()}."
            crowded.isNotEmpty() -> " NOT ENOUGH SPACE: each target fits alone, but not all those on one drive together."
            else -> " There is enough space where it could be checked."
        })
        if (full.isNotEmpty()) lines.append("\nSTORAGE WARNING: more than 85% full after this job: ${full.joinToString()}. " +
            "Full drives get slower and a run can fail part way. This job's limit is %.1f%%; a target over it is not copied to.".format(res.maxFill))
        return lines.toString()
    }
}
