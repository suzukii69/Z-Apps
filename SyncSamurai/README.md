# SyncSamurai Pro

**Keep your drives, folders, NAS shares and phones in sync and backed up, from one clear Windows app.**

SyncSamurai Pro is a file synchronization and backup tool for Windows. You pair two locations (a folder, a drive, a USB
stick, a network share), see exactly what would change *before* anything is touched, and then sync them one way
(backup) or both ways. It also backs up phones, tablets and other computers to your PC with small "device agents".

It is a clean-room design in the spirit of sync and backup tools such as GoodSync, Syncthing, FreeFileSync and
Resilio Sync: written from scratch, with no code copied. SyncSamurai Pro is not affiliated with or endorsed by any of
them or their makers.

> Status: an actively developed personal project (current build 1.3.7(Beta)). Read the [limitations](#limitations) before
> trusting it with data you cannot replace.

## What it is for

- **Backing up** a drive or folder to another drive, a USB disk or a NAS, on a schedule or when a drive is connected.
- **Two-way sync** between a PC and a NAS, or between two PCs, with clear handling of conflicts.
- **Previewing first.** *Analyze* shows every copy, update and delete without changing anything; you can override any
  single file (use the left one, use the right one, or skip) before you *Sync*.
- **Backing up phones, tablets and other computers** to the PC you choose, over your home network, with a pairing code
  and a pinned certificate (no cloud account).
- **Moving over from GoodSync**: import your GoodSync jobs and keep working.

## Features

**Sync engine**
- One-way (backup) and two-way sync, with per-job rules for deletions, conflicts, filters and copy behavior.
- Deleted or replaced files can go to a Recycle Bin or into saved versions (`_ssync` folders) instead of being lost.
- **Multi-target jobs:** copy one source to several folders or drives, with a space check for each target and for all
  together. Each target gets a backup-set file that *Import Jobs* turns into restore jobs.
- **Fill in order:** a multi-target job can instead spread one source across several drives, filling the first up to its
  storage limit and then carrying on to the next.
- **Storage limit:** a target drive is filled to 85% by default (adjustable per job, 99.5% at most).
- **Removable drives by name:** for a USB or other removable drive, a job can use its volume label instead of the drive
  letter, so it is found wherever it is mounted.
- GoodSync's own `_gsdata_` folders are skipped by default.
- **No two jobs in one folder at once:** a warning offers to run the second job later, schedule it, stop the first, or
  not run it.
- Saved state per job, so the next run is fast and changes are detected reliably.
- Locked-file copies (Volume Shadow Copy), encrypted/compressed backup "vaults", and drives found by volume label.
- Automatic jobs: on a schedule, when a folder or drive connects, on file change, at start-up, or at log off. An optional
  Windows service runs them even before anyone signs in.
- Optional "shut down the PC when this job is done", with a 60-second cancel countdown.

**The app**
- Job list with sort, multi-select and multi-delete; compare grid; live log; progress with pause and stop.
- Quick "Change folder" on either side, rename, clone, and an Apply Changes bar so edits are never half-saved.
- Light, dark or "match Windows" look; runs in the system tray.
- Color themes and a choice of progress bar color.
- **Device Monitor:** each device that is backing up shows the same live view as a local job: the file tree with both
  sides, filters, search and a log (needs agent 1.3.1 or newer).
- Green chasing arrows spin beside whatever is at work.
- **Logo Selection:** 20 logos (dark glass, ruby, blue, crimson and gold) for the PC app and the computer agents.
- Sound effects for finished and failed jobs (choose your own), with a speaker switch on the main screen. The bundled
  sound files are not part of the source code; they come with the installer.
- A command-line tool, `ssync`, for scripting.

**Mobile & remote devices**
- Agents for Windows, macOS, Linux and Android, plus iOS source code.
- The computer agent's window shows the running job as a folder tree (the Active Job panel), with columns you can move
  or hide, and keeps the file being copied in view.
- Agents can copy a job to more folders or drives as well as to the PC, even while the PC is away.
- Each agent lets you pick the folders to back up, a schedule, whether to start with the device, and has its own
  uninstall with the choice to keep, copy or remove its settings.
- Backups land in `Remote_PC_Backups` or `Remote_Mobile_Device_Backups` by default (you can rename them).

**Installing and updating**
- One installer for the current user (no administrator needed) or all users (asks for administrator approval); settings can be kept, copied or removed on
  reinstall and uninstall.
- *Preferences → Check for updates* checks a location you set (an https address or a folder/share), can check
  automatically, and can install by itself when no job is running. Every build also writes a `latest.json` to publish
  next to the installer.

## Install

**Windows 10 or 11 (64-bit).** The installer comes in five parts. You need all five. The files are in the
[downloads folder](https://github.com/suzukii69/Z-Apps/tree/main/SyncSamurai/downloads).

1. Download [Part 1 (about 80 MB)](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro_v1.3.7-Beta_Part1of5.zip), [Part 2 (about 80 MB)](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro_v1.3.7-Beta_Part2of5.zip), [Part 3 (about 80 MB)](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro_v1.3.7-Beta_Part3of5.zip), [Part 4 (about 80 MB)](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro_v1.3.7-Beta_Part4of5.zip) and [Part 5 (about 9 MB)](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro_v1.3.7-Beta_Part5of5.zip).
2. Extract **all five** zip files into the **same folder** (right-click, Extract All, and pick the same destination for each).
3. Run `SyncSamuraiPro-Setup_v1.3.7-Beta.exe` from that folder.

It installs over an earlier SyncSamurai. Switching between "just me" and "all users" moves the background service
along with the app. The app is now called SyncSamurai Pro, and version numbering restarted at 1.0.

.NET is bundled; nothing else is needed. The installer is not code-signed, so Windows SmartScreen may warn you
("More info", then "Run anyway").

## Device agents (back up other devices to this PC)

Each device runs a small agent. Pick the one for the device. Pairing steps are in the next section and in the installer's agents README. Every download is a zip file: extract it
first, then install what is inside (an `.apk` for Android, a `.tar.gz` for Mac and Linux).

| Device | Download |
|---|---|
| Windows PC | [SyncSamuraiPro-Agent-Windows-x64_v1.3.7-Beta.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-Windows-x64_v1.3.7-Beta.zip) |
| Mac (Apple silicon: M1 and newer) | [SyncSamuraiPro-Agent-macOS-AppleSilicon_v1.3.7-Beta.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-macOS-AppleSilicon_v1.3.7-Beta.zip) |
| Mac (Intel) | [SyncSamuraiPro-Agent-macOS-Intel_v1.3.7-Beta.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-macOS-Intel_v1.3.7-Beta.zip) |
| Linux (most PCs) | [SyncSamuraiPro-Agent-Linux-x64_v1.3.7-Beta.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-Linux-x64_v1.3.7-Beta.zip) |
| Linux (64-bit ARM, e.g. Raspberry Pi 4/5) | [SyncSamuraiPro-Agent-Linux-arm64_v1.3.7-Beta.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-Linux-arm64_v1.3.7-Beta.zip) |
| Android 8 or newer | [SyncSamuraiPro-Agent-Android_v1.3.7-Beta.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-Android_v1.3.7-Beta.zip) |
| iPhone / iPad | [SyncSamuraiPro-Agent-iOS-Source_v1.3.7-Beta.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-iOS-Source_v1.3.7-Beta.zip) (source code only: it needs a Mac and Xcode to build) |

The agents are also installed next to the app, under **Mobile & Remote Devices, Get the agents**.

## Back up an Android phone over Wi-Fi

No cable is needed. The phone and the PC must be on the same network.

1. Install [the Android agent](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamuraiPro-Agent-Android_v1.3.7-Beta.zip) on the phone (unzip it, then open the `.apk`) (it is also installed next to the
   app, under **Mobile & Remote Devices, Get the agents**).
2. In SyncSamurai Pro on the PC, open **Preferences, Mobile & Remote Devices**, turn device backups on and choose
   **Pair a device**. If Windows asks about network access, allow it on private networks.
3. In the agent on the phone, tap **Find my PC on Wi-Fi**, type the 6-digit code and tap **Connect**.
4. Choose what to back up.

If the PC's address changes later, the phone finds it again by itself.

## Build from source

Requires the .NET 8 SDK, and Inno Setup 7 to make the installer.

```powershell
dotnet build
dotnet test
.\tools\Build-Dist.ps1                 # everything that ships -> dist\SyncSamurai-Pro\v<version>
agents\android\tools\build.bat         # Android agent (Android Studio's JDK; run in a terminal)
.\tools\Check-Updates.ps1              # outdated or vulnerable libraries and build tools
```

More detail, the feature guide and how the pieces fit together are in
[docs/DEVELOPER_GUIDE.md](docs/DEVELOPER_GUIDE.md) and [docs/FEATURE_SPEC.md](docs/FEATURE_SPEC.md).

| Folder | What it is |
|---|---|
| `src/SyncSamurai.App` | The WPF desktop app |
| `src/SyncSamurai.Core` | Sync engine, saved state, scheduler, vaults |
| `src/SyncSamurai.Cli` | `ssync` command-line tool |
| `src/SyncSamurai.Service` | Optional Windows service |
| `src/SyncSamurai.Protocol`, `src/SyncSamurai.Receiver` | Device backup protocol and the receiver on the PC |
| `src/SyncSamurai.Agent` | `ssagent` for Windows, macOS and Linux |
| `src/SyncSamurai.Agent.App` | The desktop agent's window and tray icon |
| `agents/android`, `agents/ios` | Phone and tablet agents (Kotlin; Swift). The Windows, macOS and Linux agents are one program in `src/SyncSamurai.Agent` |
| `packaging/` | Installer script and the agents' install scripts |
| `tests/` | Automated tests |

## Limitations

- Windows 10/11 only for the main app. Phones connected by USB (MTP) and cloud accounts are not synced; phones use the
  Android agent over the network instead.
- The Windows and Android agents have been tried on real hardware; the macOS, Linux and iOS agents have been built but
  not tested on real devices.
- Windows does not allow any app to pin itself to the taskbar, so SyncSamurai Pro can only show you how.
- Always keep a second copy of data you cannot replace; test a new job with *Analyze* first.

## License and support

All rights reserved by the developer, H.R.S. (aka Suzukii). Please ask for written permission before sharing or reusing
the app or its contents. SyncSamurai Pro is free to use; if it helps you, **About the Developer** (under Preferences or
Settings) has a way to say thanks.
