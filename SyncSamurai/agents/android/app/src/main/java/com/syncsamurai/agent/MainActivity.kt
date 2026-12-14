package com.syncsamurai.agent

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.Typeface
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.text.InputType
import android.view.Gravity
import android.view.View
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Spinner
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast

/** The agent's one screen: connect to the PC, choose what to back up, schedule, restore. */
class MainActivity : Activity() {
    internal lateinit var cfg: Config
    private lateinit var root: LinearLayout
    private val ui = Handler(Looper.getMainLooper())
    private var status: TextView? = null
    private var logView: TextView? = null
    private var active: ActivePanel? = null
    internal val textColor by lazy { TextView(this).currentTextColor }
    private var pendingMedia: String? = null
    private var restoreResource: String? = null
    private var repickName: String? = null
    private var targetJob: String? = null

    private val accent = Color.parseColor("#E0555C")

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        cfg = Config(this)
        root = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(18), dp(18), dp(18), dp(40)) }
        setContentView(ScrollView(this).apply { addView(root); fitsSystemWindows = true })
        build()
    }

    override fun onResume() {
        super.onResume()
        ui.post(ticker)
    }

    override fun onPause() {
        super.onPause()
        ui.removeCallbacks(ticker)
    }

    private val ticker = object : Runnable {
        override fun run() {
            status?.text = statusText()
            active?.refresh()
            logView?.text = Backup.recentLog(this@MainActivity).takeLast(25).joinToString("\n")
            ui.postDelayed(this, 1500)
        }
    }

    private fun statusText(): String {
        val last = if (cfg.lastRun > 0) java.text.DateFormat.getDateTimeInstance(java.text.DateFormat.SHORT, java.text.DateFormat.SHORT).format(cfg.lastRun) + " — " + cfg.lastResult else "not yet"
        return "Backing up to ${cfg.serverName} (${cfg.server})\nLast backup: $last" + (if (cfg.paused) "\nAll automatic backups are paused" else "") + if (Backup.running) "\nBacking up… ${Backup.progress}" else ""
    }

    // ---------- layout ----------

    internal fun build() {
        root.removeAllViews()
        root.addView(TextView(this).apply {
            text = "SyncSamurai Pro - Sync Backup Agent"; textSize = 24f; setTypeface(null, Typeface.BOLD); setTextColor(accent)
        })
        val version = try { packageManager.getPackageInfo(packageName, 0).versionName } catch (e: Exception) { null } ?: BuildConfigLite.VERSION
        root.addView(TextView(this).apply { text = "v$version"; textSize = 13f; setTextColor(Color.GRAY) })
        if (!cfg.isPaired) buildPairing() else buildPaired()
    }

    private fun section(title: String) {
        root.addView(TextView(this).apply {
            text = title; textSize = 16f; setTypeface(null, Typeface.BOLD); setTextColor(accent); setPadding(0, dp(22), 0, dp(6))
        })
    }

    /** A framed group, so what is being backed up can't be mistaken for what could be added. */
    private fun box(color: Int, dashed: Boolean): LinearLayout = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(dp(12), dp(10), dp(12), dp(10))
        background = android.graphics.drawable.GradientDrawable().apply {
            cornerRadius = dp(10).toFloat()
            if (dashed) setStroke(dp(2), color, dp(6).toFloat(), dp(4).toFloat())
            else { setStroke(dp(2), color); setColor(Color.argb(28, Color.red(color), Color.green(color), Color.blue(color))) }
        }
    }.also { root.addView(it, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(10) }) }

    private fun heading(box: LinearLayout, title: String, color: Int) {
        box.addView(TextView(this).apply { text = title; textSize = 15f; setTypeface(null, Typeface.BOLD); setTextColor(color) })
    }

    private fun note(text: String) = TextView(this).apply { this.text = text; alpha = 0.75f; setPadding(0, dp(2), 0, dp(6)) }.also { root.addView(it) }

    private fun field(hint: String, value: String = "", type: Int = InputType.TYPE_CLASS_TEXT) =
        EditText(this).apply { this.hint = hint; setText(value); inputType = type; isSingleLine = true }.also { root.addView(it) }

    private fun button(text: String, primary: Boolean = false, onClick: () -> Unit) = Button(this).apply {
        this.text = text; isAllCaps = false
        if (primary) { setBackgroundColor(accent); setTextColor(Color.WHITE) }
        setOnClickListener { onClick() }
    }.also { root.addView(it, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(8) }) }

    private fun buildPairing() {
        if (cfg.resources.isEmpty()) {
            section("Installed this app before?")
            note("If you saved your jobs (or a copy when you uninstalled, in Downloads), bring them back here, then connect below.")
            button("Import saved jobs…") { pickJobsFile() }
        } else {
            note("${cfg.resources.size} job(s) are set up. Connect to your PC to start backing them up.")
        }

        section("Connect to your SyncSamurai Pro PC")
        note("1. On the PC, open SyncSamurai Pro → Preferences → Mobile & Remote Devices… → Pair a device…. It shows a 6-digit code.\n2. Below, tap Find my PC on Wi-Fi, type the code, then tap Connect. Phone and PC must be on the same Wi-Fi; no cable is needed.\n3. The phone then shows a short security code; it must match the one on the PC. After that, choose what to back up.")

        val server = field("PC address, e.g. MYPC or 192.168.1.20", cfg.server)
        button("Find my PC on Wi-Fi") {
            toast("Looking on this network…")
            background({ Discovery.find() }) { pcs ->
                when (pcs.size) {
                    0 -> toast("No PC answered. Check that device backups are on and both are on the same Wi-Fi, or type the address the PC shows.")
                    1 -> { server.setText(pcs[0].address); toast("Found ${pcs[0].name}. Now type the pairing code.") }
                    else -> AlertDialog.Builder(this).setTitle("Which PC?")
                        .setItems(pcs.map { "${it.name}  (${it.address})" }.toTypedArray()) { _, i -> server.setText(pcs[i].address) }
                        .show()
                }
            }
        }
        val name = field("Name for this phone", cfg.deviceName)
        val code = field("Pairing code", "", InputType.TYPE_CLASS_NUMBER)
        button("Connect…", primary = true) {
            val s = server.text.toString().trim(); val c = code.text.toString().replace(" ", "")
            if (s.isEmpty() || c.length != 6) { toast("Enter the PC's address and the 6-digit code"); return@button }
            background({
                val probe = Api(s, null)
                val info = probe.info()
                Triple(info.optString("serverName"), probe.seenFingerprint ?: "", s)
            }) { (pcName, fp, addr) ->
                AlertDialog.Builder(this)
                    .setTitle("Is this your PC?")
                    .setMessage("Found \"$pcName\".\n\nCheck that the PC shows this certificate:\n\n${Api.short(fp)}\n\nDo they match?")
                    .setPositiveButton("They match") { _, _ -> pair(addr, c, name.text.toString().trim(), fp) }
                    .setNegativeButton("Cancel", null)
                    .show()
            }
        }
    }

    private fun pair(server: String, code: String, name: String, fp: String) {
        background({
            val api = Api(server, fp)
            val r = api.pair(code, name.ifEmpty { cfg.deviceName }, BuildConfigLite.VERSION)
            r
        }) { r ->
            cfg.server = Api.normalize(server)
            cfg.fingerprint = fp
            cfg.serverName = r.optString("serverName")
            if (name.isNotEmpty()) cfg.deviceName = name
            cfg.token = r.getString("token")
            Backup.log(this, "Paired with ${cfg.serverName}")
            toast("Connected to ${cfg.serverName}")
            BackupJob.schedule(this)
            build()
        }
    }

    private fun buildPaired() {
        status = note(statusText())
        button("Back up now", primary = true) {
            if (cfg.resources.none { it.enabled }) { toast("Choose something to back up first"); return@button }
            BackupJob.runNow(this); toast("Backup started")
        }
        active = ActivePanel(this, cfg, accent).also { root.addView(it) }

        section("What to back up")
        chosenJobs()
        availableToAdd()
        section("When")
        schedule()
        runOptions()
        restoreSection()
        section("Activity")
        logView = TextView(this).apply { typeface = Typeface.MONOSPACE; textSize = 11f; alpha = 0.8f }.also { root.addView(it) }
        settingsSection()
        thisPhone()
    }

    /** The box of what is being backed up now. */
    private fun chosenJobs() {
        note("Only what this phone lets the app see is offered. Files you delete on the phone are moved to the PC's Recycle folder (kept for a while) if “mirror deletes” is on.")
        val chosen = box(Color.parseColor("#2E9E68"), dashed = false)
        heading(chosen, "✔ Being backed up (${cfg.resources.count { it.enabled }})", Color.parseColor("#2E9E68"))
        if (cfg.resources.isEmpty()) chosen.addView(TextView(this).apply { text = "Nothing yet. Add something from the box below."; alpha = 0.75f })
        for (res in cfg.resources) {
            val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL }
            val library = res.kind != "tree"
            val allowed = if (library) hasMedia(res.kind) else canRead(res.uri)
            row.addView(Switch(this).apply {
                text = (if (library) res.name else "Folder: ${res.name}") + (if (allowed) "" else "  (needs permission)")
                isChecked = res.enabled && allowed
                setOnCheckedChangeListener { _, on ->
                    if (on && !allowed) {
                        isChecked = false
                        if (library) askMedia(res.kind)
                        else { repickName = res.name; startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQ_REPICK) }
                        return@setOnCheckedChangeListener
                    }
                    upsert(res.copy(enabled = on))
                    BackupJob.schedule(this@MainActivity)
                    build()
                }
            }, LinearLayout.LayoutParams(0, -2, 1f))
            // A multi-target job is marked with the fan-out icon and the number of places it goes to.
            if (res.extraTargets.isNotEmpty())
                (row.getChildAt(0) as Switch).apply { setCompoundDrawablesWithIntrinsicBounds(R.drawable.ic_fanout, 0, 0, 0); compoundDrawablePadding = dp(8) }
            row.addView(Button(this).apply {
                text = if (res.extraTargets.isEmpty()) "Targets" else "×${res.extraTargets.size + 1}"; isAllCaps = false
                setOnClickListener { showTargets(res) }
            }, LinearLayout.LayoutParams(-2, -2))
            row.addView(Button(this).apply {
                text = "Delete"; isAllCaps = false
                setOnClickListener { deleteJob(res) }
            })
            chosen.addView(row)
        }
    }

    /** What could be added, and the choices about the list as a whole. */
    private fun availableToAdd() {
        val libraries = listOf("images" to "Photos", "video" to "Videos", "audio" to "Music & recordings")
        val available = box(Color.GRAY, dashed = true)
        heading(available, "＋ Available to add", Color.GRAY)
        available.addView(TextView(this).apply { text = "Not being backed up yet. Tap one to add it."; alpha = 0.75f })
        for ((kind, label) in libraries.filter { (kind, _) -> cfg.resources.none { it.kind == kind } }) {
            available.addView(Button(this).apply {
                text = "＋  $label"; isAllCaps = false
                setOnClickListener {
                    if (!hasMedia(kind)) askMedia(kind)
                    else { upsert(Resource(label, kind, enabled = true)); BackupJob.schedule(this@MainActivity); build() }
                }
            })
        }
        available.addView(Button(this).apply {
            text = "＋  A folder…"; isAllCaps = false
            setOnClickListener { startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQ_TREE) }
        })
        root.addView(CheckBox(this).apply {
            text = "Mirror deletes (move files deleted here to the PC's Recycle)"
            isChecked = cfg.resources.all { it.mirrorDeletes }
            setOnCheckedChangeListener { _, on -> cfg.resources = cfg.resources.map { it.copy(mirrorDeletes = on) } }
        })
        if (Build.VERSION.SDK_INT >= 29 && checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) != PackageManager.PERMISSION_GRANTED)
            button("Keep photo locations in the backup…") { requestPermissions(arrayOf(Manifest.permission.ACCESS_MEDIA_LOCATION), REQ_LOCATION) }
    }

    /** How often. */
    private fun schedule() {
        val units = listOf("none" to "only when I tap", "minutes" to "every … minutes", "hours" to "every … hours", "days" to "every … days",
            "weekly" to "weekly", "biweekly" to "every two weeks", "monthly" to "monthly", "yearly" to "yearly")
        val counted = setOf("minutes", "hours", "days")
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL }
        row.addView(TextView(this).apply { text = "Back up: " })
        val count = EditText(this).apply {
            inputType = InputType.TYPE_CLASS_NUMBER; isSingleLine = true; setText(cfg.scheduleEvery.toString())
            visibility = if (cfg.scheduleUnit in counted) View.VISIBLE else View.GONE
        }
        row.addView(Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item, units.map { it.second })
            setSelection(units.indexOfFirst { it.first == cfg.scheduleUnit }.coerceAtLeast(0))
            onItemSelectedListener = object : android.widget.AdapterView.OnItemSelectedListener {
                override fun onItemSelected(p: android.widget.AdapterView<*>?, v: View?, pos: Int, id: Long) {
                    val unit = units[pos].first
                    if (cfg.scheduleUnit == unit) return
                    cfg.scheduleUnit = unit
                    cfg.scheduleEvery = when (unit) { "minutes" -> 30; "hours" -> 12; else -> 1 }
                    count.setText(cfg.scheduleEvery.toString())
                    count.visibility = if (unit in counted) View.VISIBLE else View.GONE
                    BackupJob.schedule(this@MainActivity)
                }
                override fun onNothingSelected(p: android.widget.AdapterView<*>?) {}
            }
        })
        row.addView(count, LinearLayout.LayoutParams(dp(80), -2))
        root.addView(row)
        count.addTextChangedListener(object : android.text.TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, c: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, c: Int) {}
            override fun afterTextChanged(s: android.text.Editable?) {
                val n = s?.toString()?.toIntOrNull()?.coerceIn(1, 10_000) ?: return
                if (n != cfg.scheduleEvery) { cfg.scheduleEvery = n; BackupJob.schedule(this@MainActivity) }
            }
        })
        note("Android runs background work no more often than every 15 minutes (so there is no “seconds” choice here) and picks the exact moment.")
    }

    /** When a run may start, and who may start it. */
    private fun runOptions() {
        root.addView(CheckBox(this).apply {
            text = "Pause all automatic backups"; isChecked = cfg.paused
            setOnCheckedChangeListener { _, on -> cfg.paused = on; status?.text = statusText() }
        })
        root.addView(CheckBox(this).apply {
            text = "Only on Wi-Fi"; isChecked = cfg.wifiOnly
            setOnCheckedChangeListener { _, on -> cfg.wifiOnly = on; BackupJob.schedule(this@MainActivity) }
        })
        root.addView(CheckBox(this).apply {
            text = "Only while charging"; isChecked = cfg.chargingOnly
            setOnCheckedChangeListener { _, on -> cfg.chargingOnly = on; BackupJob.schedule(this@MainActivity) }
        })
        root.addView(CheckBox(this).apply {
            text = "Also sync when photos or files change"; isChecked = cfg.watchChanges
            setOnCheckedChangeListener { _, on -> cfg.watchChanges = on; BackupJob.schedule(this@MainActivity); if (on) BackupJob.runNow(this@MainActivity) }
        })
        note("Photos, videos and music sync a little after they change; folders you picked are looked at every 15 minutes. Android decides the exact moment.")
        root.addView(CheckBox(this).apply {
            text = "Let the SyncSamurai Pro PC start and stop backups on this phone"; isChecked = cfg.allowPcRequests
            setOnCheckedChangeListener { _, on -> cfg.allowPcRequests = on }
        })
    }

    private fun restoreSection() {
        section("Restore")
        note("Copy a backup from the PC back to a folder on this phone. Files already there are left alone.")
        button("Restore from the PC…") {
            background({ Discovery.connect(this, cfg, cfg.token ?: throw ServerException("Pair this phone again")).resources() }) { list ->
                if (list.isEmpty()) { toast("Nothing on the PC yet"); return@background }
                AlertDialog.Builder(this).setTitle("Restore which?").setItems(list.toTypedArray()) { _, i ->
                    restoreResource = list[i]
                    toast("Now choose where to put it")
                    startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQ_RESTORE)
                }.show()
            }
        }

        button("Restore from a target folder…") {
            toast("Choose the target folder to restore from")
            startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQ_FROM_TARGET)
        }
    }

    private fun settingsSection() {
        section("Settings")
        root.addView(CheckBox(this).apply {
            text = "Start backing up again after the phone restarts"; isChecked = cfg.startAtBoot
            setOnCheckedChangeListener { _, on -> cfg.startAtBoot = on; BackupJob.schedule(this@MainActivity) }
        })
        root.addView(CheckBox(this).apply {
            text = "Show a short notice when the agent starts after a restart"; isChecked = cfg.bootTip
            setOnCheckedChangeListener { _, on -> cfg.bootTip = on }
        })
        note("Only one copy of this app ever runs, and one backup at a time. Android does not let apps shut down or restart the phone.")
        button("Save my jobs to a file…") {
            startActivityForResult(Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("application/json")
                .putExtra(Intent.EXTRA_TITLE, "SyncSamuraiPro-Agent-jobs-${java.text.SimpleDateFormat("yyyyMMdd-HHmm", java.util.Locale.US).format(java.util.Date())}.json"), REQ_EXPORT)
        }
        button("Import saved jobs…") { pickJobsFile() }
        button("Uninstall this app…") { askUninstall() }
    }

    private fun thisPhone() {
        section("This phone")
        val name = field("Name shown on the PC", cfg.deviceName)
        button("Save name") { cfg.deviceName = name.text.toString().trim().ifEmpty { cfg.deviceName }; toast("Saved (the PC shows it after the next backup)") }
        button("Disconnect from this PC") {
            AlertDialog.Builder(this).setMessage("Stop backing up to ${cfg.serverName}? The backup on the PC is kept.")
                .setPositiveButton("Disconnect") { _, _ -> cfg.unpair(); BackupJob.schedule(this); build() }
                .setNegativeButton("Cancel", null).show()
        }
    }

    internal fun canRead(uri: String) = contentResolver.persistedUriPermissions.any { it.isReadPermission && it.uri.toString() == uri }

    private fun deleteJob(res: Resource) {
        AlertDialog.Builder(this)
            .setMessage("Delete the job “${res.name}”? This phone stops backing it up. The files on the phone and the copy on the PC are not touched.")
            .setPositiveButton("Delete") { _, _ ->
                if (res.kind == "tree") {
                    try { contentResolver.releasePersistableUriPermission(Uri.parse(res.uri), Intent.FLAG_GRANT_READ_URI_PERMISSION) } catch (e: Exception) { }
                }
                cfg.resources = cfg.resources.filterNot { it.kind == res.kind && it.name == res.name }
                BackupJob.schedule(this)
                build()
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun upsert(r: Resource) {
        cfg.resources = cfg.resources.filterNot { it.kind == r.kind && (r.kind != "tree" || it.name == r.name) } + r
    }

    // ---------- multi-target ----------

    private var restoreFrom: Uri? = null

    private fun showTargets(res: Resource) {
        val text = StringBuilder("Target 1 is ${cfg.serverName}. Extra folders on this phone (SD card, USB stick) each get their own copy, also when the PC is away.\n\n")
        res.extraTargets.forEachIndexed { i, t -> text.append("Target ${i + 2}: ${Targets.label(this, t)}\n") }
        val body = TextView(this).apply { this.text = text.toString(); setPadding(dp(20), dp(10), dp(20), 0) }
        var open: AlertDialog? = null
        val limit = Button(this).apply {
            this.text = "Storage limit: ${"%.1f".format(res.maxFill)}%"; isAllCaps = false
            setOnClickListener { open?.dismiss(); chooseLimit(res) }
        }
        val content = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; addView(body); addView(limit) }
        val dialog = AlertDialog.Builder(this).setTitle("Targets of “${res.name}”").setView(ScrollView(this).apply { addView(content) })
            .setPositiveButton("Add target…") { _, _ -> targetJob = res.name; startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQ_TARGET) }
            .setNegativeButton("Close", null)
        if (res.extraTargets.isNotEmpty()) dialog.setNeutralButton("Remove one…") { _, _ ->
            AlertDialog.Builder(this).setTitle("Remove which target?").setItems(res.extraTargets.map { Targets.label(this, it) }.toTypedArray()) { _, i ->
                upsert(res.copy(extraTargets = res.extraTargets.filterIndexed { n, _ -> n != i })); build()
            }.show()
        }
        open = dialog.show()
        if (res.extraTargets.isNotEmpty()) {
            body.append("\nChecking the space…")
            background({
                val pc = try { Discovery.connect(this, cfg, cfg.token ?: "").pcFree(res.name) } catch (e: Exception) { null }
                Targets.spaceReport(this, res, pc)
            }) { report -> body.text = text.toString() + "\n" + report }
        }
    }

    /** How full this job may leave its extra targets' drives. 85% is recommended; nothing above 99.5% is offered. */
    private fun chooseLimit(res: Resource) {
        val values = doubleArrayOf(70.0, 80.0, 85.0, 90.0, 95.0, 98.0, Targets.FILL_CEILING)
        val names = values.map { "${"%.1f".format(it)}%" + if (it == Targets.DEFAULT_FILL) " (recommended)" else "" }.toTypedArray()
        AlertDialog.Builder(this).setTitle("Never fill the targets' drives beyond")
            .setSingleChoiceItems(names, values.indexOfFirst { it == res.maxFill }) { d, i ->
                d.dismiss()
                val changed = res.copy(maxFill = values[i])
                upsert(changed); build(); showTargets(changed)
            }
            .setNegativeButton("Cancel", null).show()
    }

    // ---------- permissions & pickers ----------

    internal fun hasMedia(kind: String) = Backup.hasMedia(this, kind)

    private fun askMedia(kind: String) {
        pendingMedia = kind
        requestPermissions(arrayOf(Backup.mediaPermission(kind)), REQ_MEDIA)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        if (requestCode == REQ_MEDIA) {
            val kind = pendingMedia ?: return
            if (hasMedia(kind)) {
                val label = mapOf("images" to "Photos", "video" to "Videos", "audio" to "Music & recordings")[kind]!!
                upsert(Resource(label, kind, enabled = true))
            } else toast("Without full access, SyncSamurai Pro can't back these up (Settings → Apps → SyncSamurai Pro - Sync Backup Agent → Permissions → Allow all)")
        }
        build()
    }

    @Deprecated("Platform API without AndroidX")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        val uri = data?.data ?: return
        if (resultCode != RESULT_OK) return
        when (requestCode) {
            REQ_IMPORT -> importJobs(uri)
            REQ_EXPORT -> try {
                contentResolver.openOutputStream(uri, "wt")!!.use { it.write(jobsJson().toByteArray()) }
                toast("Jobs saved (without the secret token)")
            } catch (e: Exception) { toast("Could not save: ${e.message}") }
            REQ_REPICK -> {
                val name = repickName ?: return
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                cfg.resources = cfg.resources.map { if (it.kind == "tree" && it.name == name) it.copy(uri = uri.toString(), enabled = true) else it }
                build()
            }
            REQ_TREE -> {
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                val docId = DocumentsContract.getTreeDocumentId(uri)
                var name = docId.substringAfterLast(':').substringAfterLast('/').ifEmpty { "Phone storage" }
                val taken = cfg.resources.map { it.name }.toSet()
                var n = 2; val base = name
                while (name in taken || name in setOf("Photos", "Videos", "Music & recordings")) name = "$base (${n++})"
                cfg.resources = cfg.resources + Resource(name, "tree", uri.toString())
                build()
            }
            REQ_TARGET -> {
                val res = cfg.resources.firstOrNull { it.name == targetJob } ?: return
                val problem = Targets.problem(res, uri.toString())
                if (problem != null) { toast(problem); return }
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
                val changed = res.copy(extraTargets = res.extraTargets + uri.toString())
                upsert(changed)
                build()
                showTargets(changed)
            }
            REQ_FROM_TARGET -> {
                restoreFrom = uri
                toast("Now choose where to put the files")
                startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQ_TO_FOLDER)
            }
            REQ_TO_FOLDER -> {
                val from = restoreFrom ?: return
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
                toast("Restoring…")
                background({ Targets.restore(this, from, uri) }) { (restored, skipped) ->
                    toast("Restored $restored file(s)" + if (skipped > 0) ", $skipped left alone" else "")
                }
            }
            REQ_RESTORE -> {
                val res = restoreResource ?: return
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
                toast("Restoring $res…")
                background({ Backup.restore(this, res, uri) }) { (restored, skipped) ->
                    toast("Restored $restored file(s)" + if (skipped > 0) ", $skipped left alone" else "")
                }
            }
        }
    }

    // ---------- helpers ----------

    private fun <T> background(work: () -> T, done: (T) -> Unit) {
        Thread {
            try { val r = work(); ui.post { done(r) } }
            catch (e: Exception) { ui.post { toast(e.message ?: e.toString()) } }
        }.start()
    }

    internal fun toast(s: String) = Toast.makeText(this, s, Toast.LENGTH_LONG).show()
    private fun dp(v: Int) = (v * resources.displayMetrics.density).toInt()

    companion object {
        private const val REQ_TREE = 10
        private const val REQ_RESTORE = 11
        private const val REQ_MEDIA = 12
        private const val REQ_LOCATION = 13
        internal const val REQ_IMPORT = 14
        private const val REQ_EXPORT = 15
        private const val REQ_REPICK = 16
        private const val REQ_TARGET = 17
        private const val REQ_FROM_TARGET = 18
        private const val REQ_TO_FOLDER = 19
    }
}
