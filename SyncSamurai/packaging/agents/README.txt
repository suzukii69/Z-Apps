SyncSamurai Pro Device Backup Agents
================================

These small programs back up OTHER devices (phones, tablets, other PCs, Macs, Linux machines) to the
SyncSamurai Pro app on this PC, over your own network. Install the one that matches each device.

Pairing, in three steps:
  1. On this PC, open SyncSamurai Pro > Preferences > Mobile & Remote Devices, tick "Let my phones, PCs, Macs and
     Linux machines back up to this PC", and press "Pair a device...". It shows this PC's address and a 6-digit code.
     (Windows may ask whether SyncSamurai Pro may use the network: allow Private networks.)
  2. On the device, open the agent, choose "Connect to your SyncSamurai Pro PC" and type that address and code.
     Both must be on the same Wi-Fi or network.
  3. The agent shows a short security code. It must match the one on this PC; if it does, confirm it.
     Then pick the folders to back up inside the agent (every agent has a folder chooser).

Windows\   SyncSamuraiPro-Agent-Windows-x64_v*.zip
           Copy the zip to the other PC, extract it, double-click Install.cmd. No admin rights needed.
           The agent's window opens: enter this PC's address and the code, then add the folders to back up.
           Remove it from Settings > Apps, or run Uninstall-Agent.ps1 in its folder.

macOS\     SyncSamuraiPro-Agent-macOS-AppleSilicon_v*.tar.gz  (M1/M2/M3/M4 Macs)
           SyncSamuraiPro-Agent-macOS-Intel_v*.tar.gz
           Double-click the file to extract it, then in Terminal:  cd <the extracted folder> ; sh install.sh

Linux\     SyncSamuraiPro-Agent-Linux-x64_v*.tar.gz     (most PCs)
           SyncSamuraiPro-Agent-Linux-arm64_v*.tar.gz   (Raspberry Pi 4/5 with a 64-bit OS, ARM servers)
           tar -xzf <file> ; cd <folder> ; sh install.sh
           Without a desktop: ssagent pair <this PC's address> <code>   then   ssagent add <name> <folder>

Android\   SyncSamuraiPro-Agent-Android_v*.apk  (Android 8 or newer)
           Copy it to the phone and open it; allow "Install unknown apps" for your file manager when asked.
           Backs up photos, videos, music and any folders you pick, in the background.

iOS\       SyncSamuraiPro-Agent-iOS-Source_v*.zip  (iPhone / iPad)
           Apple only lets iOS apps be built and installed with Xcode on a Mac. Extract it on a Mac and follow
           its README.md (about 5 minutes with a free Apple ID).

Starting, the tray icon, Settings and removing an agent
-------------------------------------------------------
* Start automatically: when you sign in to this account, (Windows) when anyone signs in, or never. Choose it while
  installing; change it any time in the agent's Settings (the Settings button in its window, or the tray icon's menu).
* Only one agent runs per account, however many ways start it. A second start just brings its window forward.
* Windows, macOS and Linux: the agent is its own app (no web browser) with an icon in the system tray or menu bar.
  While its window is minimized or out of view, news of a backup appears in a small bubble (Settings > Notifications
  and Logs). Some Linux desktops need a tray extension to show the icon. Android shows its own notices.
* Installing for all users (Windows): run Install.cmd and choose "all users" (Windows asks for administrator approval).
* Removing an agent: Windows - Settings > Apps > "SyncSamurai Pro - Sync Backup Agent" (or the agent's Settings > Uninstall);
  macOS/Linux - sh uninstall.sh in the install folder (or the agent's Settings > Uninstall); Android - the app's
  Settings > Uninstall this app. You are asked what to do with the host information (the PC it backed up to, the
  folders chosen): keep it, save a copy to Documents and remove it, or remove it. On Windows "all users" can also
  remove the settings of every account on the PC. Backups stored on the PC are never touched.
* iPhone/iPad: iOS apps start by themselves and have no tray; remove the app by pressing its icon and choosing Remove App.

Unattended backups: start with the computer, before anyone signs in
------------------------------------------------------------------
* Windows: choose it while installing, or in the agent's Settings, "When the computer starts, even before anyone signs
  in". Windows asks for administrator approval and then for your account PASSWORD (not the PIN). Windows keeps it for
  its Task Scheduler; the agent never sees it. An account with no password cannot do this. If you change your password,
  set it up again.
* Linux:  sudo sh ~/.local/share/syncsamurai-agent/boot-start.sh enable
* macOS:  sudo sh "$HOME/Library/Application Support/SyncSamurai Agent/bin/boot-start.sh" enable
          (with FileVault on, nothing runs after a restart until someone unlocks the disk)
* Android: already backs up after a restart without opening the app. iPhone/iPad: iOS decides when apps may run.
* A backup runs when one is due ("Back up every N hours"), a couple of minutes after starting. With 0 hours
  ("only when I click") nothing runs by itself.

Shut down or restart after a backup (Windows, macOS, Linux)
----------------------------------------------------------
* Settings > Backup options > "When a backup finishes": leave on, shut down, or restart.
  Command line: ssagent after-backup shutdown|restart|none      ssagent cancel-shutdown
* Only after a backup with no errors, with two minutes' warning that can be cancelled.
* "But not while someone is signed in" is on to begin with, so a computer in use is not switched off.
* A PC that restarts after every backup and also backs up at start-up restarts again only when the next backup is due.
* Phones and tablets cannot do this: Android and iOS do not let ordinary apps shut down or restart the device.

Sync as files change, and deleting jobs
---------------------------------------
* Desktop agents: tick "Also sync automatically when files change" (or: ssagent watch on). A folder is synced about
  half a minute after the last change. This is in addition to "Back up now" and the schedule. A sync of changes never
  shuts the computer down.
* Linux limits how many folders can be watched. If the Activity log says a folder can't be watched, raise
  fs.inotify.max_user_watches, or rely on the schedule.
* Android: "Also sync when photos or files change". Photos, videos and music sync soon after they change; folders you
  picked are looked at every 15 minutes.
* Delete a job with "Delete job" beside it (command line: ssagent remove <name>). The folder and the copy already on
  the PC stay. Saved job copies have their own "Delete copy" button.

Letting the PC watch your devices
---------------------------------
* On the SyncSamurai Pro PC: Preferences > Mobile & Remote Devices > "Watch my paired devices and ask me when one needs
  backing up". SyncSamurai Pro (open or in the tray) asks when a device is online and its files changed, or its last backup
  is older than the number of hours you set. "Back up now" there asks the selected device at any time.
* The device's agent must be running. Computers check in every minute, Android about every 15 minutes (iOS: not yet).
* Each device can refuse: untick "Let the SyncSamurai Pro PC ask this ... to back up" in its agent.
* A backup the PC asks for counts as a normal one, so the device's "shut down / restart after a backup" applies.
* The PC and all agents need version 6.4 or newer for this.

Keeping your jobs through a reinstall
-------------------------------------
* Jobs are the folders chosen and the schedule. Desktop agents save them in Documents\SyncSamurai Agent Jobs (the
  installer offers this, and Settings > Saved jobs has "Save my jobs now"). After installing, the installer or the agent
  notices saved jobs and offers to import them. Command line: ssagent jobs save|list|import|fresh
* The pairing secret is never saved: if you removed the settings, pair with the PC again.
* An imported job never turns on "shut down / restart"; choose that again yourself.
* Android: Settings > "Save my jobs to a file...", and "Import saved jobs..." after reinstalling. Android withdraws
  folder access when an app is removed, so you are asked to choose those folders again.

Every device pins this PC's security certificate when it pairs, so it only ever talks to this PC.
Backups are stored in the folder chosen under Mobile & Remote Devices (default: <your user folder>\SyncSamurai Device Backups).
Inside it, phones and tablets go to Remote_Mobile_Device_Backups\<device name> and PCs, Macs and Linux machines to
Remote_PC_Backups\<device name> (you can rename those two folders there). Files deleted on a device are kept in that device's _ssync\Recycle folder for the
number of days set there.
