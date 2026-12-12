# SyncSamurai

**Keep your drives, folders, NAS shares and phones in sync and backed up, from one clear Windows app.**

SyncSamurai is a file synchronization and backup tool for Windows. You pair two locations (a folder, a drive, a USB
stick, a network share), see exactly what would change *before* anything is touched, and then sync them one way
(backup) or both ways. It also backs up phones, tablets and other computers to your PC with small "device agents".

It is a clean-room design in the spirit of tools like GoodSync: the features were studied and written from scratch, with
no code copied. SyncSamurai is not affiliated with or endorsed by GoodSync or its makers.

> Status: an actively developed personal project (current build v9.5). Read the [limitations](#limitations) before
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
- Saved state per job, so the next run is fast and changes are detected reliably.
- Locked-file copies (Volume Shadow Copy), encrypted/compressed backup "vaults", and drives found by volume label.
- Automatic jobs: on a schedule, when a folder or drive connects, on file change, at start-up, or at log off. An optional
  Windows service runs them even before anyone signs in.
- Optional "shut down the PC when this job is done", with a 60-second cancel countdown.

**The app**
- Job list with sort, multi-select and multi-delete; compare grid; live log; progress with pause and stop.
- Quick "Change folder" on either side, rename, clone, and an Apply Changes bar so edits are never half-saved.
- Light, dark or "match Windows" look; runs in the system tray.
- Sound effects for finished and failed jobs (choose your own), with a speaker switch on the main screen. The bundled
  sound files are not part of the source code; they come with the installer.
- A command-line tool, `ssync`, for scripting.

**Mobile & remote devices**
- Agents for Windows, macOS, Linux and Android, plus iOS source code.
- Each agent lets you pick the folders to back up, a schedule, whether to start with the device, and has its own
  uninstall with the choice to keep, copy or remove its settings.
- Backups land in `Remote_PC_Backups` or `Remote_Mobile_Device_Backups` by default (you can rename them).

**Installing and updating**
- One installer for the current user (no administrator needed) or all users; settings can be kept, copied or removed on
  reinstall and uninstall.
- *Preferences → Check for updates* checks a location you set (an https address or a folder/share), can check
  automatically, and can install by itself when no job is running. Every build also writes a `latest.json` to publish
  next to the installer.

## Install

**Windows 10 or 11 (64-bit).** The installer comes in two parts. You need both. See what is new on the
[release page](https://github.com/suzukii69/Z-Apps/tree/main/SyncSamurai/downloads).

1. Download [Part 1 (about 80 MB)](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai_v9.5_Part1of2.zip) and
   [Part 2 (about 52 MB)](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai_v9.5_Part2of2.zip).
2. Extract **both** zip files into the **same folder** (right-click, Extract All, and pick the same destination for each).
3. Run `SyncSamurai-Setup_v9.5.exe` from that folder.

.NET is bundled; nothing else is needed. The installer is not code-signed, so Windows SmartScreen may warn you
("More info", then "Run anyway").

## Device agents (back up other devices to this PC)

Each device runs a small agent. Pick the one for the device. Pairing steps are in the next section and in the installer's agents README.

| Device | Download |
|---|---|
| Windows PC | [SyncSamurai-Agent-Windows-x64_v9.5.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-Windows-x64_v9.5.zip) |
| Mac (Apple silicon: M1 and newer) | [SyncSamurai-Agent-macOS-AppleSilicon_v9.5.tar.gz](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-macOS-AppleSilicon_v9.5.tar.gz) |
| Mac (Intel) | [SyncSamurai-Agent-macOS-Intel_v9.5.tar.gz](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-macOS-Intel_v9.5.tar.gz) |
| Linux (most PCs) | [SyncSamurai-Agent-Linux-x64_v9.5.tar.gz](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-Linux-x64_v9.5.tar.gz) |
| Linux (64-bit ARM, e.g. Raspberry Pi 4/5) | [SyncSamurai-Agent-Linux-arm64_v9.5.tar.gz](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-Linux-arm64_v9.5.tar.gz) |
| Android 8 or newer | [SyncSamurai-Agent-Android_v9.5.apk](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-Android_v9.5.apk) |
| iPhone / iPad | [SyncSamurai-Agent-iOS-Source_v9.5.zip](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-iOS-Source_v9.5.zip) (source code only: it needs a Mac and Xcode to build) |

The agents are also installed next to the app, under **Mobile & Remote Devices, Get the agents**.

## Back up an Android phone over Wi-Fi

No cable is needed. The phone and the PC must be on the same network.

1. Install [the Android agent](https://github.com/suzukii69/Z-Apps/raw/main/SyncSamurai/downloads/SyncSamurai-Agent-Android_v9.5.apk) on the phone (it is also installed next to the
   app, under **Mobile & Remote Devices, Get the agents**).
2. In SyncSamurai on the PC, open **Preferences, Mobile & Remote Devices**, turn device backups on and choose
   **Pair a device**. If Windows asks about network access, allow it on private networks.
3. In the agent on the phone, tap **Find my PC on Wi-Fi**, type the 6-digit code and tap **Connect**.
4. Choose what to back up.

If the PC's address changes later, the phone finds it again by itself.

## Build from source

Requires the .NET 8 SDK, and Inno Setup 7 to make the installer.

```powershell
dotnet build
dotnet test
.\tools\Build-Dist.ps1                 # everything that ships -> dist\SyncSamurai\v<version>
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
| `agents/android`, `agents/ios` | Phone and tablet agents (Kotlin; Swift). The Windows, macOS and Linux agents are one program in `src/SyncSamurai.Agent` |
| `packaging/` | Installer script and the agents' install scripts |
| `tests/` | Automated tests |

## Limitations

- Windows 10/11 only for the main app. Phones connected by USB (MTP) and cloud accounts are not synced; phones use the
  Android agent over the network instead.
- The Windows and Android agents have been tried on real hardware; the macOS, Linux and iOS agents have been built but
  not tested on real devices. macOS and Linux show a desktop notification instead of a tray icon.
- Windows does not allow any app to pin itself to the taskbar, so SyncSamurai can only show you how.
- Always keep a second copy of data you cannot replace; test a new job with *Analyze* first.

## License and support

All rights reserved by the developer, H.R.S. (aka Suzukii). Please ask for written permission before sharing or reusing
the app or its contents. SyncSamurai is free to use; if it helps you, **About the Developer** (under Preferences or
Settings) has a way to say thanks.
