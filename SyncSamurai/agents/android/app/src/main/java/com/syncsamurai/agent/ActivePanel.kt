package com.syncsamurai.agent

import android.graphics.Color
import android.graphics.Typeface
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.CheckBox
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView

/** The "Active Job panel": the running backup's files as a tree of jobs and folders that open and close. */
class ActivePanel(private val screen: MainActivity, private val cfg: Config, accent: Int) : LinearLayout(screen) {
    private var lines: List<ActiveRun.Line> = emptyList()
    private val closed = HashSet<String>()
    private var drawn = -1

    private val adapter = object : BaseAdapter() {
        override fun getCount() = lines.size
        override fun getItem(position: Int): Any = lines[position]
        override fun getItemId(position: Int) = position.toLong()
        override fun getView(position: Int, old: View?, parent: ViewGroup?): View =
            (old as? Row ?: Row()).also { it.show(lines[position]) }
    }

    /** One line: chevron, folder or page, name, then the mark and the size. The layout sync programs use. */
    private inner class Row : LinearLayout(screen) {
        private fun text(width: Int = -2, weight: Float = 0f) = TextView(screen).apply { textSize = 13f; setTextColor(screen.textColor) }
            .also { addView(it, LayoutParams(width, -2, weight)) }
        private val name: TextView
        private val spin: ChaseArrows
        private val mark: TextView
        private val size: TextView

        init {
            orientation = HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            name = text(0, 1f).apply { isSingleLine = true; ellipsize = TextUtils.TruncateAt.MIDDLE }
            spin = ChaseArrows(screen).also { addView(it, LayoutParams(dp(16), dp(16))) }
            mark = text(dp(48)).apply { gravity = Gravity.CENTER; setTypeface(null, Typeface.BOLD) }
            size = text(dp(78)).apply { gravity = Gravity.END; setBackgroundColor(Color.parseColor("#186E6EFF")); setPadding(0, dp(4), dp(6), dp(4)) }
        }

        fun show(line: ActiveRun.Line) {
            val file = line.file
            setPadding(dp(4 + line.depth * 12), 0, dp(4), 0)
            val chevron = if (file != null) "     " else if (line.open) "⌄ " else "› "
            val icon = if (file != null) "📄" else if (line.depth == 0) "🔄" else "📁"
            name.text = "$chevron$icon ${line.name}"
            name.setTypeface(null, if (file == null) Typeface.BOLD else Typeface.NORMAL)
            size.setTypeface(null, if (file == null) Typeface.BOLD else Typeface.NORMAL)
            size.text = bytes(file?.size ?: line.files.sumOf { it.size })
            val done = line.files.count { it.state == ActiveRun.DONE }
            val failed = line.files.count { it.state == ActiveRun.FAILED }
            val copying = file?.state == ActiveRun.COPYING
            mark.text = when {
                copying -> if (file!!.percent < 0) "" else "${file.percent}%"
                file != null -> when (file.state) { ActiveRun.DONE -> "="; ActiveRun.FAILED -> "!"; else -> "⇨" }
                failed > 0 -> "!"
                done == line.files.size -> "="
                else -> "$done/${line.files.size}"
            }
            mark.setTextColor(Color.parseColor(when {
                copying -> "#22C40A"
                failed > 0 || file?.state == ActiveRun.FAILED -> "#D13438"
                file?.state == ActiveRun.DONE || (file == null && done == line.files.size) -> "#2E9E3E"
                else -> "#8A8F96"
            }))
            spin.show(copying)
        }
    }

    private fun bytes(b: Long): String {
        var v = b.toDouble()
        var unit = 0
        while (v >= 1024 && unit < 4) { v /= 1024; unit++ }
        return if (unit == 0) "$b B" else "%.2f %s".format(v, listOf("B", "KB", "MB", "GB", "TB")[unit])
    }

    private val list = ListView(screen).apply {
        adapter = this@ActivePanel.adapter
        dividerHeight = 0
        // The list scrolls by itself inside the screen's own scrolling.
        setOnTouchListener { v, _ -> v.parent.requestDisallowInterceptTouchEvent(true); false }
        setOnItemClickListener { _, _, position, _ ->
            val line = lines.getOrNull(position) ?: return@setOnItemClickListener
            if (line.file != null) return@setOnItemClickListener
            if (!closed.remove(line.key)) closed.add(line.key)
            drawn = -1
            refresh()
        }
    }

    init {
        orientation = VERTICAL
        val top = LinearLayout(screen).apply { orientation = HORIZONTAL; gravity = Gravity.CENTER_VERTICAL; setPadding(0, dp(22), 0, dp(6)) }
        top.addView(TextView(screen).apply { text = "Active Job panel"; textSize = 16f; setTypeface(null, Typeface.BOLD); setTextColor(accent) },
            LayoutParams(0, -2, 1f))
        top.addView(CheckBox(screen).apply {
            text = "Keep current file in view"; textSize = 12f; isChecked = cfg.keepInView
            setOnCheckedChangeListener { _, on -> cfg.keepInView = on; drawn = -1; refresh() }
        })
        addView(top)
        addView(list, LayoutParams(-1, dp(320)))
        refresh()
    }

    /** Called about once a second while the screen is showing. */
    fun refresh() {
        visibility = if (ActiveRun.isEmpty()) View.GONE else View.VISIBLE
        val version = ActiveRun.version * 2 + if (Backup.running) 1 else 0
        if (version == drawn) return
        drawn = version
        lines = ActiveRun.lines(closed, cfg.keepInView, Backup.running)
        adapter.notifyDataSetChanged()
        if (cfg.keepInView && Backup.running) list.setSelection(0)
    }

    private fun dp(v: Int) = (v * resources.displayMetrics.density).toInt()
}
