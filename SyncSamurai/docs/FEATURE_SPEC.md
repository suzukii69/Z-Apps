# SyncSamurai — Feature Spec (v0.1 draft)

Clean-room spec. It comes from **observing** the reference app (GoodSync 12.x) as it runs: its screens and menus, its installed file layout, and its published API description (`web-res/static/schema.json`).
No binaries were decompiled or disassembled. No code, artwork, icons or branding are reused.
SyncSamurai gets its own name, look, file formats and code.

---

## 1. What the reference app is (observed)

| Component (reference) | Role | SyncSamurai equivalent |
|---|---|---|
| Main GUI | Job list + compare/sync view | `SyncSamurai.exe` (WPF desktop app) |
| Background runner service | Runs scheduled/automatic jobs without the GUI open | `SyncSamurai.Service` (Windows Service) |
| Command-line sync tool | Run jobs from scripts/Task Scheduler | `ssync.exe` CLI |
| File explorer tool | Two-pane browser for any connected location | Phase 3 (optional) |
| Log viewer | Browse job logs | Built into the GUI (Logs tab) |
| Local web/API server (JSON-RPC on localhost) | Remote control of the runner | Phase 3 (optional, localhost only) |
| Portable mode (".2Go") | Run from USB stick | Phase 3: portable build flag |

---

## 2. Main window (observed layout)

- **Menu bar:** Job · All · View · Action · Tools · Help
- **Left pane — job list:**
  - one row per job, with a status icon (idle / running / OK / error)
  - "New Job" and "New Group" buttons
  - account-sync indicator and a global **AutoRun ON/OFF** toggle
  - "More >" expander; item count in the footer
- **Right pane — selected job:**
  - **Toolbar:** Analyze · Sync · Stop · Pause · Options · Auto
  - **Left/right folder headers:** path, "Change Folder", free/total/required space, and a direction arrow between them (→, ←, ⇄)
  - **View filter tabs:** All · Right · Changes · File To Sync · Views ▾ · File/Folder Ops ▾ · "Scroll to Current"
  - **Progress bar:** "14% Syncing: Completed 339 files, 11 folders", plus Elapsed / Remaining / Average MB/s / Current MB/s
  - **File tree grid columns:** Item · L Size · L Date · L · (action) · R · R Date · R Size · Status
    - a per-row action arrow (copy →, copy ←, delete, conflict, skip) that the user can click to change
    - missing side shows as "(not present)"
  - **Log panel** (bottom, toggleable): `HHMMSS > Copy New 'src' -> 'dst'` lines, one pair per operation
- **Window modes:** Full mode, Mini mode, Tray icon

### Menus (observed)

- **Job:**
  - Analyze (Alt+A, F5), Synchronize (Alt+S, F7), Analyze and Sync (Alt+Y, F9)
  - Stop (Alt+T), Pause (Alt+Z), Options… (Alt+O)
  - Logs on Left Side / Logs on Right Side
  - Groups ▸
  - New (Alt+N), Delete (Alt+D, Del), Rename (F2), Clone (Alt+C)
  - Advanced ▸, Exit (Alt+X)
- **All:** Analyze All (F6), Synchronize All (F8), Analyze and Sync All (F10), Stop All, AutoRun OFF/ON toggle (F4)
- **View:**
  - Full / Mini / Tray mode; Filters; Log
  - Tree filters, each with a live count: All, Changes (Alt+G), Included, Excluded, Create, Overwrite, Copy Left→Right, SameLength DiffTime, Countable Changes, File To Sync, All To Sync, All Live + Dead
- **Action:** context actions on the selected tree node (after Analyze)
- **Tools:**
  - Program Options (Alt+P)
  - Account Setup / Manage, Runner Service Setup, Advanced ▸
  - Account Sync Once / Auto
  - Export All Jobs, Export Selected Jobs, Import Job List, Import from another sync tool
- **Help:** Manual (F1), FAQ, license items, Contact Support, Check for Updates, About

---

## 3. Core concepts

- **Job:** a named pair of locations (Left, Right) plus options.
- **Direction:**
  - Two-way **Sync**
  - One-way **Backup**, Left→Right
  - One-way **Backup**, Right→Left
  - One-way plus **Move mode**: delete the source after copying, optionally remove empty folders
- **Analyze:** scan both sides and compare them against the saved **state** (the last-synced snapshot), then propose actions. Nothing is copied yet.
- **Sync:** carry out the proposed actions. Can run straight after Analyze, or after a configurable wait.
- **State file:**
  - Per-job snapshot of each file's size, modified time and optional checksum, kept on each side.
  - This is what lets two-way sync tell "deleted on A" apart from "new on B", and detect real conflicts.
- **Groups:**
  - Built-in groups: All Jobs, Sync (two-way), Backup (one-way)
  - User-defined groups
- **Conflicts:**
  - A conflict is a file changed on both sides since the last sync.
  - Auto-resolve policy: newer wins, left wins, right wins, or ask.
  - Optionally rename the losing copy instead of overwriting it.

---

## 4. Job options (from the published option schema, renamed for SyncSamurai)

### General

- Direction: two-way / L→R / R→L
- Propagate deletions
- Detect moves and renames, so a moved file isn't copied again
- Copy locked/in-use files: via Volume Shadow Copy, or wait N minutes for the lock to clear
- Compare using checksums. Default comparison is size + modified time.
- Ignore changes on the destination side (pure mirror)
- Limit changes: abort if more than N changes are found (protects against mass deletion)
- Estimate required space before syncing
- Parallel worker threads (N)
- Bandwidth limit (KB/s)
- Fast stop; auto-reconnect after N seconds

### Copy fidelity

- Copy creation time, attributes, extended attributes, owner, ACLs
- Symbolic links: follow, copy as link, or skip
- Write to a temp file first, then rename (safe copy)

### Safety / versioning

- Save deleted/replaced files to a **Recycle folder** (`_ssync/Recycle`) and keep them for N days
- Save older versions to a **History folder** (`_ssync/History`) and keep them for N days
- Auto-cleanup of both folders

### Filters

- Exclude hidden, system, temporary files, and empty folders
- Include / Exclude pattern lists (wildcards and folder paths)
- A global filter that applies to every job

### Automation (triggers)

- On program start
- Every N hours/minutes
- On a schedule (cron-like: days + time)
- On file change, using a real-time watcher with a debounce delay
- When the drive/folder connects (e.g. a USB drive is plugged in)
- On logout / shutdown
- Unattended mode: no prompts; auto-resolve or skip conflicts
- Delay before auto start
- Max run time; shut down the PC after the run

### Hooks / notifications

- Program to run before Analyze
- Program or email after Analyze / after Sync
- Tray balloon notifications: always, on error, or never
- Email over SMTP (stored in program options)

### Per-side options

- Store checksums on this side
- Compare attributes / owner / ACL
- Don't use lock files
- Trust the state file (skip the full listing of this side for speed)
- **Encryption / compression of the destination** (ZIP-style container or encrypted filenames, AES-256). Phase 3.

### Program options (global)

- Log level (critical → debug), log folder, keep logs for N days
- Max parallel automatic jobs; scheduler interval
- External compare (diff) program, using %1 / %2
- SMTP settings

### 4a. Reference app's job Options dialog (observed 2026-12-08, look only, closed with Cancel)

The dialog has 11 pages. The values listed are the user's real job (D: ROMs → NAS, 1-way). Gap: ✓ SyncSamurai has it · ◐ partly · ✗ missing.

| Page | Option seen | SyncSamurai | Gap |
|---|---|---|---|
| General | Job type 2-way / 1-way | Direction | ✓ |
| | Propagate deletions | PropagateDeletes | ✓ |
| | Create left/right folders if not found (on) | Refuses a missing root unless "create missing folders" is on, and then only when the parent (the drive or share) is present | ✓ |
| | Fast 1-way (no state file) | always keeps state | ◐ |
| | Ignore changes on destination side | IgnoreDestinationChanges (backup direction) | ✓ |
| | Move mode: delete source after copy | Move mode (backup direction) | ✓ |
| | Copy locked files using VSS snapshots (on) | Locked files: plain copy, then VSS snapshot copy (service / admin); option to skip | ✓ |
| | Snapshot sync folder before sync | — | ✗ |
| Filters | Include / exclude lists | ✓ | ✓ |
| | Exclude empty folders; hidden; system; temporary (on) | hidden, system, temp, empty folders | ✓ |
| Auto | On file change + delay (20 s) | ✓ | ✓ |
| | On folders connect | ✓ | ✓ |
| | On app start + delay (180 s); in the exported jobs all 13 "(AUTO)" jobs have "on folder connect", and the 9 NAS ones also "on start" (160–480 s delays), run by the GoodSync Server service at boot, before sign-in | at start + delay; from the SyncSamurai service = at Windows start, before sign-in; waits for offline targets | ✓ |
| | Drive given by volume label (`/=MYDRIVE:`) so a changed drive letter doesn't matter | `[MYDRIVE]:\folder` | ✓ |
| | Periodically (h/min) | ✓ | ✓ |
| | On logoff | On sign-out / shutdown (Windows waits for the run) | ✓ |
| | On schedule | daily times + days | ✓ |
| | Run unattended (runner service) | SyncSamuraiService (user's account, delayed auto start) | ✓ |
| | Do not sync if changed files > N% | MaxChangePercent + ChangeLimit + MaxDeletePercent | ✓ |
| | Wait for locks to clear (minutes) | WaitForLocksMinutes | ✓ |
| Analyze | Symlinks: ignore / copy as is (selected) / drill down | Links: skip / copy as link / follow (loop-safe) | ✓ |
| | Detect moves and renames | ✓ (+ letter-case renames) | ✓ |
| | Estimate disk space needed for sync | Free-space check before copying; refuses when the target would run out | ✓ |
| | Compare checksums of all files | ✓ | ✓ |
| Sync | Copy creation time (on); attributes; owner; ACL | creation time, attributes, ACL (CopyPermissions) | ✓ |
| | Don't sync files changed between Analyze and Sync | always re-checks each file | ✓ (stricter) |
| | Wait between Analyze and Sync; shutdown PC after job | Wait before sync; shut down when done (with a 120 s cancel countdown) | ✓ |
| Recycled/History | Recycle (last version, cleanup 5 days); History (multi-version, 30 days) | Recycle + History with keep days | ✓ |
| Speed/Limits | Parallel threads (user: 1) | ParallelCopies | ✓ |
| | Seconds for reconnect attempts (120) | ReconnectSeconds: pauses and resumes when a NAS drops out mid-sync | ✓ |
| | Speed limit KB/s; max run time | SpeedLimitKBps; MaxRunMinutes | ✓ |
| Errors/Conflicts | Balloons: on conflicts and errors | per-job notify choice (app default / always / problems / never) | ✓ |
| | Auto-resolve weak conflicts; strong: newer wins; rename loser | Conflict policy + RenameConflictLoser | ✓ |
| Scripts | Pre-analyze / analyze-only / post-sync program or e-mail, with %JOBNAME% %RESULT% %ERRORS% … variables | Before / after commands with %JOBNAME% %RESULT% %ERRORS% … variables (sanitized), e-mail report | ✓ |
| Left/Right side | Compare checksums when needed; attributes; owner; ACL; safe copy via temp files | checksums, attributes, ACL, always safe copy | ✓ |
| | Folder options: encryption, compression | Vault: AES-256-GCM encryption and compression (backup direction), restore with ssync | ✓ |

---

## 5. Location types

| Phase | Location types |
|---|---|
| **Phase 1** | Local drives & folders, removable/USB drives, network shares (UNC `\\server\share`, mapped drives — NAS) |
| **Phase 2** | SFTP / FTP(S), WebDAV |
| **Phase 3** | Cloud (OneDrive, Google Drive, Dropbox, S3). Each needs its own OAuth/API work. |

---

## 6. Job status model (observed)

- **States:** not analyzed → not connected → waiting to run → analyzing → analyzed → syncing → synced (+ error)
- **Counters:** items synced OK, changes synced, items changed, errors, conflicts, % complete
- **Messages:** current left-side and right-side message, free disk space per side

---

## 7. Proposed tech stack

- **C# / .NET 8, WPF**: a native Windows UI with a real virtualized tree grid. It handles 1M+ rows; the reference showed 1,346K items.
- **Sync engine:** a separate class library, shared by the GUI, the Windows Service and the CLI.
- **Storage:**
  - Jobs and options in JSON (`%ProgramData%\SyncSamurai\jobs\*.json`), for easy import/export
  - Per-job state in SQLite
  - Logs in rolling text files
- **Communication:** the GUI talks to the service over a local named pipe.
- **Installer:** Inno Setup (already installed on this PC).

---

## 8. Build phases (proposal)

1. **Engine + CLI:**
   - jobs, Analyze, Sync for local/UNC; one-way and two-way with state
   - filters, recycle/history folders, logging
   - tested only in `Temp_Test\`
2. **GUI:**
   - job list, compare tree with filters and per-row action override
   - progress, log panel, options dialog, groups, import/export
3. **Automation:**
   - Windows Service runner, scheduler, file-change watcher, run on drive connect
   - tray icon, notifications, email
4. **Extras:** SFTP/FTP/WebDAV, Volume Shadow Copy for locked files, encryption/compression destinations, portable mode, mini mode

---

## 9. Test plan

- All tests run under `E:\Temp\Windows Apps\SyncSamurai\Temp_Test\` only.
- Scripts generate fixture trees there: new/changed/deleted/renamed files, conflicts, locked files, long paths, unicode names.
- The real GoodSync install, its jobs and its config are never touched.

## Moving jobs over from GoodSync (v1.1)

| GoodSync | SyncSamurai | Status |
|---|---|---|
| Tools → Export All Jobs / Export Selected Jobs (`.tix`) | Import → pick the `.tix` (preview, tick jobs, notes per job); `ssync job import-goodsync` | ✓ |
| Sides: local drive, `=LABEL:` drive, `smb://` / `smbd://` share | `E:\`, `[LABEL]:\`, `\HOST\share\...` | ✓ |
| Sides: MTP phone, cloud/FTP accounts | not imported (phones → Android agent) | — |
| Options, filters, global filters, triggers | mapped; automatic runs imported switched off | ✓ |
| Saved passwords | never imported | by design |
