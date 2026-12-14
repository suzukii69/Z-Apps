# SyncSamurai: developer guide

(The project overview is in the top-level README.md. This file is the detailed developer and feature guide.)

A drive and folder sync/backup tool for Windows. It is a clean-room design: see [docs/FEATURE_SPEC.md](docs/FEATURE_SPEC.md).

## Status: v1.4, with installers, the Windows service and device backup agents

| Folder | What it is |
|---|---|
| `src/SyncSamurai.App` | `SyncSamurai.exe` desktop app: job list, compare grid with per-file Use Left / Use Right / Skip, progress, pause/stop, live log, job options, import/export (including GoodSync job lists), settings, **Mobile & Remote Devices**. Light, dark or "Match System Style" look. Runs in the tray. Options: `--data-dir <folder>` uses a separate settings folder; `--minimized` starts in the tray |
| `src/SyncSamurai.Core` | Sync engine: scanning, filters, saved state (SQLite), planning, and safe copy/move/delete, plus vaults (encrypted/compressed backups), locked-file copies (VSS) and the scheduler |
| `src/SyncSamurai.Cli` | `ssync.exe` command-line tool, including `ssync serve` and `ssync devices` |
| `src/SyncSamurai.Service` | `SyncSamuraiService.exe`: optional Windows service that runs automatic jobs and receives device backups before anyone signs in |
| `src/SyncSamurai.Protocol`, `src/SyncSamurai.Receiver` | The device backup protocol and the receiver the PC runs (HTTPS, pinned certificate, pairing codes) |
| `src/SyncSamurai.Agent` | `ssagent`: the device backup agent for Windows, macOS and Linux |
| `agents/android`, `agents/ios` | The phone and tablet agents (Kotlin; Swift/SwiftUI) |
| `packaging/` | The setup script (Inno Setup) and the agents' install scripts |
| `tests/SyncSamurai.Tests` | Automated tests. They only write inside `Temp_Test\_unit\` |
| `tools/` | Helper scripts: `Build-Dist.ps1`, `Bump-Version.ps1`, `Test-Target.ps1`, `Test-DeviceBackup.ps1` |

Versions are shown as v1.0 and go 1.0 … 1.5, then 2.0 (and so on). `tools\Bump-Version.ps1` moves the PC app and all
agents to the next version together; run it before each new build that is handed out.

## Build & test

```powershell
dotnet build
dotnet test
.\tools\Test-DeviceBackup.ps1                 # PC receiver + desktop agent, end to end (local only)
agents\android\tools\build.bat                # Android agent -> agents\android\dist (run in a terminal)
.\tools\Build-Dist.ps1                        # everything that ships -> dist\SyncSamurai-Pro
```

`dist\SyncSamurai-Pro` then holds `SyncSamuraiPro-Setup_v<ver>.exe` (installs for the current user, no admin needed) and the
**SyncSamurai Device Backup Agents** folder (also installed next to the app; **Mobile & Remote Devices → Get the agents…** opens it).

To test against a real NAS share or USB drive (it only writes into a new `run_<time>` subfolder):

```powershell
.\tools\Test-Target.ps1 -TargetRoot \\NAS\share\Temp_Sync -Label nas -TargetSideDeletes
.\tools\Test-Target.ps1 -TargetRoot D:\Temp_Sync_USB -Label usb
```

## Quick start

```powershell
ssync job add "Photos Backup" --left D:\Photos --right \\NAS\Backups\Photos --direction backup --exclude "*.tmp"
ssync analyze "Photos Backup"      # preview only, changes nothing
ssync sync "Photos Backup"
ssync help
```

## Moving over from GoodSync

In GoodSync, use **Tools → Export All Jobs** (or Export Selected Jobs) to save a `.tix` file. In SyncSamurai, press
**Import** and pick that file (or run `ssync job import-goodsync <file.tix> --dry-run` to preview). You see every job, what
it becomes and anything that couldn't be carried over, and you tick the ones to import.

- Folders, USB drives found by volume label (`[LABEL]:\`), and network shares (`\\NAS\share`) are converted.
  Phones connected over USB (MTP) and cloud accounts are not; phones use the Android agent instead.
- Direction, deletions, Recycle Bin / saved versions, filters (plus GoodSync's global filters), conflicts, threads,
  reconnect, locked files, links, "shut down after run" and the automatic triggers (on start + delay, on folder
  connect, on file change, on log off, schedule) are carried over.
- Automatic runs are copied but left **off**, so GoodSync and SyncSamurai never run the same job at once. Turn them on
  in Job Options once GoodSync's copy is off. Passwords are never imported.

## Changing a job quickly

**Change folder** on the job's Left and Right cards (the top of the main screen) changes that side of the selected job
right there, like GoodSync's "Change Folder": browse for a folder, or type or paste a path such as `\\NAS\Share\Folder`
or `[LABEL]:\Folder`. The usual checks apply, and the next Analyze compares both folders afresh. The right-click menu has
the same choices under **Change folders**.

Right-click a job in the job list for all its options: Analyze, Sync, Job Options…, and submenus for Direction,
Run automatically, Deletions & versions, Conflicts, Copying, Filters and Notifications (with the same checks as Job
Options), plus Open Left/Right folder, Open logs, **Rename… (F2)**, **Clone… (Alt+C)** and Delete. Rename is saved
at once (the job keeps its settings, history and any unapplied changes) and the job is shown straight away. Things that need typing
(folders, times, filter patterns) open Job Options. **Clone** asks for the new job's name first; a new, cloned or
renamed job is selected and scrolled into view straight away.

### Apply Changes

Changes made with **Change folder** or the right-click menu aren't saved straight away. The job shows them at once and is
marked **● changes not applied** in the job list, and a bar under the Left/Right cards lists them with **Apply Changes**
(saves them) and **Discard** (goes back to the saved job). Changing the same option twice keeps only the latest change,
and changing it back to how it's saved clears it. Analyze and Sync use the saved job: if it has unapplied changes, you're
asked to apply them first, run with the saved settings, or cancel. Job Options opens with the unapplied changes in it, and
saving there applies them. Exiting SyncSamurai with unapplied changes asks to apply them, exit without them, or stay.

### Keyboard shortcuts

F5 Analyze · F7 Sync · F2 Rename the selected job · Alt+C Clone it · Ctrl+N New job · Ctrl+E Job Options

### Pinning to the taskbar

Windows doesn't let installers or apps pin themselves, so Setup ends with a suggestion: start SyncSamurai, right-click its
taskbar icon and choose **Pin to taskbar**. The same steps are in the Start menu (**How to pin SyncSamurai to the taskbar**)
and in **Settings → Pin App to Taskbar**.

### Shut down the PC when a job is done

Each job has its own **Shut down PC when this job is done** setting. It's a checkbox on the main screen under the sync
direction, the third item of the job's right-click menu, and in Job Options ("Shut Down the PC when this Job Finishes
Automatically"). Turning it on for one job doesn't affect the
others. When that job's sync finishes, whether you ran it or it ran automatically (and wasn't stopped), a 60-second
countdown appears with **Cancel shutdown**. If another job is still running, the PC stays on. With the background
service, Windows' own 2-minute shutdown notice is used instead (cancel with `shutdown /a`).

## Preferences and About the Developer

**Preferences** (top right) drops down to Settings…, Mobile & Remote Devices… and the light / dark / match-Windows look.
Uninstall and About the Developer are in **Settings** only. In Settings, Appearance is shown directly and each group with several options (Windows
Startup, Background service, Email, Notifications and Logs) is a section that opens and closes; About the
Developer is the last item there too. Each section shows "not saved" and its own Save button once something in it is
changed; **Save all** is only available while something is unsaved, and closing Settings with unsaved changes asks
whether to save them first or close without saving. About the Developer has a **Buy Me A Coffee?** button that opens the
"Buy Me A Coffee/Donations?" section, which lists the donation addresses with Copy buttons (XRP explains its required
memo first). The addresses are built into the program when it is compiled and can't be edited. On every 3rd start an
"About the Developer" button also appears under the job list, and on every 6th start it glows now and then until the
donation screen has been opened once.

Buttons have a 3D glass look that pushes in when clicked. Setup is dark, and the developer's message scrolls slowly in
it while files are installed (Slower / Pause / Faster).

## Updating

Run the new `SyncSamuraiPro-Setup_v<ver>.exe`. The first thing Setup does is check whether SyncSamurai is running (the
app, a job, the command line, the service); if it is, Setup says what is running and, with your OK, stops the jobs and
closes SyncSamurai before showing anything else. Then it carries on as usual, uninstalls the old version and installs
the new one. Jobs, settings and logs are kept.

## Uninstalling

**Settings → Uninstall SyncSamurai…** (near the bottom of Settings, above About the Developer) stops any running
jobs, closes SyncSamurai and opens its uninstaller; Windows Settings → Apps → Installed apps works too. The uninstaller
removes the program (and the background service, if it was set up) and then asks whether to keep or delete your jobs,
settings and logs (kept by default, so a reinstall picks up where you left off). Your own files are never deleted: not
the folders your jobs sync, not their `_ssync` backups and saved versions, and not the device backups folder.

## Automatic syncing

In **Job Options → Run automatically**, a job can run:

- every N seconds, minutes or hours
- at set times on chosen days. If the PC was asleep or the drive was offline at that time, it catches up afterwards
- when files change, after a quiet period
- when both folders become reachable, such as a USB drive being plugged in or a NAS coming back online
- when SyncSamurai starts, after a delay you choose (lets drives and the network come up)
- when you sign out or shut down (Windows waits for the run)

Things to know:

- Without the service, automatic runs only happen while SyncSamurai is running. Closing the window keeps it in the tray.
- **Before anyone signs in:** install the service in **Settings → Service** (Windows asks for permission once, and for
  your Windows password so the service can reach your NAS shares as you). It starts with Windows, runs all automatic
  jobs, and the app hands automation over to it while it runs. A job set to run "when SyncSamurai starts, after 160
  seconds" then runs 160 seconds after Windows starts, like GoodSync's "(AUTO)" jobs. If a NAS or USB drive isn't
  there yet, the job waits for it. Add "shut down when done" for jobs that should turn the PC off afterwards.
- **USB drives that change letter:** give the folder as `[LABEL]:\folder`, e.g. `[MYDRIVE]:\Backups`, and the job uses
  whichever drive has that volume label.
- Automatic runs never override a safety stop, and they leave conflicts for you to decide.
- **Auto On/Off** in the toolbar, or the tray menu, pauses all automation.
- **Settings** controls start-with-Windows, close-to-tray, how many jobs run at once, notifications, and how long logs are kept.
- On the command line: `ssync job edit "Photos Backup" --auto --daily 02:00 --days mon,wed,fri --on-connect`.

## How it keeps your data safe

- **Analyze first.** Nothing is touched until a plan exists, and you can review it with `analyze` or `sync --dry-run`.
- **Unplugged drive or offline NAS:** the run stops before doing anything. A missing side is never read as "everything was deleted".
- **Unreadable folders:** everything under them is left alone.
- **Safety stop:** the run refuses to delete more than 50% of the synced files, or more than a set change limit, unless you pass `--force`.
- **Nothing is destroyed outright:**
  - deleted files go to `_ssync\Recycle\<time>\` on that side
  - overwritten files go to `_ssync\History\<time>\`
  - both are kept for 30 days by default
- **Re-check before every action:** if a file changed after Analyze, that step is skipped rather than overwriting it.
- **Safe copies:** each copy goes to a temp file first and is then swapped in, so a power cut never leaves a half-written file. `--verify` adds a full checksum check of every copy.
- **Conflicts:** a change always wins over a delete. With an auto-resolve policy, the losing file is kept under a "(conflict …)" name.
- **Moves and renames are detected,** so a renamed 30 GB file is renamed on the backup instead of copied again.

## Backing up other devices

**Mobile & Remote Devices** in the app lets phones, tablets, other PCs, Macs and Linux machines back up to this PC over your own
network. Install the matching agent from the **SyncSamurai Device Backup Agents** folder on each device (its
README.txt has the steps), then pair it with the 6-digit code the PC shows.

| Agent | What it can back up |
|---|---|
| Windows, macOS, Linux (`ssagent`) | any folders or drives the user can read; settings page in the browser; runs in the background |
| Android (APK) | photos, videos, music, and folders picked in the file picker; background backups (Wi-Fi / charging options) |
| iPhone / iPad (source, build with Xcode on a Mac) | the photo library (originals, Live Photos), and folders picked in Files |

Each device gets its own folder under the backup folder (default `%USERPROFILE%\SyncSamurai Device Backups`).
A device only ever talks to the PC whose certificate it pinned at pairing, a stolen pairing code expires after 10
minutes or 5 wrong tries, and files deleted on a device go to that device's `_ssync\Recycle` folder rather than
being removed. A sudden mass deletion (more than half the files) is refused.

### Testing the Android agent

`tools\Start-PhoneSim.ps1 -Device S23U` (or `S25U`, or `LGV20`) boots a phone simulator (Android emulator), waits for it and installs the
newest APK from `agentsndroid\dist`: S23U and S25U are Android 17 with the screen and density of the Galaxy S23 Ultra / S25 Ultra, and
LGV20 is Android 8.0 (the oldest the agent supports, as on the LG V20) at 1440x2720. Each has its own adb port (`emulator-5570` / `5572` /
`5574`) and reaches a receiver on this PC as `10.0.2.2:<port>`. `-Stop` shuts it down. A real phone with USB
debugging can use `adb reverse tcp:<port> tcp:<port>` and the address `127.0.0.1:<port>` against a loopback receiver
(`ssync serve` with `SYNCSAMURAI_RECEIVER_LOOPBACK=1`), so no firewall change is needed.

## Data locations

- Jobs: `%LOCALAPPDATA%\SyncSamurai\jobs\*.json`
- State: `...\state\<job-id>.db`
- Logs: `...\logs\<job>\<time>.log`
- Override all three with `--data-dir`.
