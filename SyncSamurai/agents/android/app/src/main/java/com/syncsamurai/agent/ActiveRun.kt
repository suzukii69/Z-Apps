package com.syncsamurai.agent

/** The files of the backup that is running (or ran last), for the Active Job panel. Lives as long as the app's process. */
object ActiveRun {
    class Item(val job: String, val folder: String, val name: String, val size: Long = 0, val mtimeMs: Long = 0, val id: Int = 0) {
        @Volatile var state = WAITING
        @Volatile var percent = 0
        /** When it last changed, so only what is new is reported to the PC. */
        @Volatile var seq = 0L
    }

    const val COPYING = 0
    const val WAITING = 1
    const val DONE = 2
    const val FAILED = 3

    /** A line of the tree: a job or folder (with the [files] in it), or one file. */
    class Line(val key: String, val name: String, val depth: Int, val file: Item?, val files: List<Item>, val open: Boolean)

    private val items = ArrayList<Item>()
    @Volatile private var current: Item? = null
    private var changes = 0L   // never starts over, so a report's place in it stays good
    @Volatile var version = 0
        private set

    @Synchronized fun clear() {
        items.clear()
        current = null
        version++
    }

    /** Adds what one job is about to send; the returned entries are in the order of [paths]. */
    @Synchronized fun add(job: String, paths: List<String>, times: (String) -> Long = { 0L }, sizes: (String) -> Long): List<Item> {
        val start = items.size
        val added = paths.mapIndexed { i, it ->
            Item(job, it.substringBeforeLast('/', ""), it.substringAfterLast('/'), sizes(it), times(it), start + i).also { item -> item.seq = ++changes }
        }
        items.addAll(added)
        version++
        return added
    }

    @Synchronized fun mark(item: Item, state: Int, percent: Int = 0) {
        if (item.state == state && item.percent == percent) return
        item.seq = ++changes
        item.state = state
        item.percent = percent
        if (state == COPYING) current = item
        version++
    }

    /** Up to [max] files that changed after [since], oldest change first, and how far that goes. */
    @Synchronized fun changedSince(since: Long, max: Int): Pair<List<Item>, Long> {
        val changed = items.filter { it.seq > since }.sortedBy { it.seq }.take(max)
        return changed to (changed.lastOrNull()?.seq ?: since)
    }

    @Synchronized fun isEmpty() = items.isEmpty()

    @Synchronized fun lines(closed: Set<String>, keepInView: Boolean, running: Boolean): List<Line> =
        build(items, closed, if (keepInView && running) current else null)

    private fun rank(i: Item) = if (i.state == COPYING) 0 else if (i.state == WAITING) 1 else 2

    private class Folder(val key: String, val name: String) {
        val folders = LinkedHashMap<String, Folder>()
        val files = ArrayList<Item>()
        val all = ArrayList<Item>()
    }

    /**
     * Each job, then its folders inside one another as on the phone, listed with the files by name. With a [current] file,
     * the job and folders it is in come first, then those with files still to do, and in each folder the file being copied,
     * the waiting ones, then the finished ones.
     */
    fun build(files: List<Item>, closed: Set<String>, current: Item?): List<Line> {
        val jobs = LinkedHashMap<String, Folder>()
        for (f in files) {
            var at = jobs.getOrPut(f.job) { Folder(f.job, f.job) }
            at.all.add(f)
            var path = ""
            for (part in f.folder.split('/').filter { it.isNotEmpty() }) {
                path = if (path.isEmpty()) part else "$path/$part"
                val key = "${f.job}\n$path"
                at = at.folders.getOrPut(part) { Folder(key, part) }
                at.all.add(f)
            }
            at.files.add(f)
        }

        fun first(f: Folder) = if (current in f.all) -1 else f.all.minOf { rank(it) }
        val lines = ArrayList<Line>()
        fun add(node: Folder, depth: Int) {
            val open = node.key !in closed
            lines.add(Line(node.key, node.name, depth, null, node.all, open))
            if (!open) return
            var inside: List<Pair<String, Any>> = node.folders.values.map { it.name to (it as Any) } + node.files.map { it.name to (it as Any) }
            inside = inside.sortedWith(compareBy(String.CASE_INSENSITIVE_ORDER) { it.first })
            if (current != null) inside = inside.sortedBy { (_, e) -> if (e is Folder) first(e) else rank(e as Item) } // stable
            for ((_, e) in inside)
                if (e is Folder) add(e, depth + 1)
                else lines.add(Line("", (e as Item).name, depth + 1, e, emptyList(), true))
        }
        for (job in if (current == null) jobs.values.toList() else jobs.values.sortedBy { first(it) }) add(job, 0)
        return lines
    }
}
