; SyncSamurai Pro setup (Inno Setup). Built by tools\Build-Dist.ps1, which passes /DAppVersion=... /DStage=... /DOutDir=...
; Installs for the current user (no administrator rights, %LOCALAPPDATA%\Programs\SyncSamurai) or, when chosen at the start, for all users
; (Program Files, asks for administrator approval), together with the
; "SyncSamurai Pro Device Backup Agents" folder (the installers for phones, other PCs, Macs and Linux).
; The optional Windows service (backups before anyone signs in) is set up later from Settings → Service.

#ifndef AppVersion
  #define AppVersion "1.0(Beta)"
#endif
#ifndef FileTag
  #define FileTag "1.0-Beta"
#endif
#ifndef Stage
  #define Stage "..\dist\stage\app"
#endif
#ifndef OutDir
  #define OutDir "..\dist\SyncSamurai-Pro"
#endif
#ifndef DonationFile
  #define DonationFile "E:\Temp\Donation-Info\x-cdf.txt"
#endif

[Setup]
AppId={{6E0B1D52-5C9B-4F0E-9B53-53594E4353A1}
AppName=SyncSamurai Pro
AppVersion={#AppVersion}
AppVerName=SyncSamurai Pro {#AppVersion}
AppPublisher=SyncSamurai Pro
DefaultDirName={autopf}\SyncSamurai
DefaultGroupName=SyncSamurai Pro
; The old "SyncSamurai" Start menu folder is replaced by the new one (see InstallDelete).
UsePreviousGroup=no
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
; Setup asks first, on its own opening page (with a short animation): install for all users (needs administrator
; approval, Setup restarts itself elevated) or only for the account signed in. /ALLUSERS and /CURRENTUSER still work.
PrivilegesRequiredOverridesAllowed=commandline
; A little more room for the opening animation.
WizardSizePercent=115,115
UsePreviousPrivileges=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=SyncSamuraiPro-Setup_v{#FileTag}
SetupIconFile=..\src\SyncSamurai.App\Assets\SyncSamurai.ico
UninstallDisplayIcon={app}\SyncSamurai.exe
UninstallDisplayName=SyncSamurai Pro
Compression=lzma2/ultra64
SolidCompression=yes
; Built with /DSpan for download sites with a file size limit: the setup comes out as a small .exe plus .bin pieces.
#ifdef Span
DiskSpanning=yes
DiskSliceSize=80000000
#endif
; Dark look throughout, including the title bar and the message boxes.
WizardStyle=modern dark includetitlebar
; Running copies are closed by our own code (see PrepareToInstall), which also stops their jobs first.
CloseApplications=no
RestartApplications=no

; The disclaimer is the first page: nothing installs until it is accepted. Silent updates show no pages.
LicenseFile=disclaimer.txt

[Messages]
WizardLicense=Disclaimer
LicenseLabel=Please read this before installing.
LicenseLabel3=Please read the following disclaimer. You must accept it to continue with the installation.
LicenseAccepted=I &accept the disclaimer
LicenseNotAccepted=I &do not accept the disclaimer

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; The helper also goes to {tmp} so Setup can use it before anything is installed.
Source: "{#Stage}\ssupdate.exe"; Flags: dontcopy
; The opening animation (74 frames, 3 seconds), unpacked to {tmp} only while Setup is open.
Source: "intro\frames\intro_*.bmp"; Flags: dontcopy
Source: "How to pin SyncSamurai Pro to the taskbar.txt"; DestDir: "{app}"; Flags: ignoreversion
; The developer's donation addresses (the app uses its own built-in copy; this one is kept with it, hidden and read-only).
Source: "{#DonationFile}"; DestDir: "{app}"; Attribs: hidden readonly; Flags: ignoreversion overwritereadonly uninsremovereadonly

[UninstallDelete]
Type: files; Name: "{app}\install-stamp.txt"
Type: files; Name: "{app}\pin-help.txt"

[InstallDelete]
; The agents folder was renamed with the app: clear the installers of an older version updated where it is.
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\README.txt"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\Android\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\iOS\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\Linux\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\macOS\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\Windows\SyncSamurai-Agent-*"
Type: dirifempty; Name: "{app}\SyncSamurai Device Backup Agents\Android"
Type: dirifempty; Name: "{app}\SyncSamurai Device Backup Agents\iOS"
Type: dirifempty; Name: "{app}\SyncSamurai Device Backup Agents\Linux"
Type: dirifempty; Name: "{app}\SyncSamurai Device Backup Agents\macOS"
Type: dirifempty; Name: "{app}\SyncSamurai Device Backup Agents\Windows"
Type: dirifempty; Name: "{app}\SyncSamurai Device Backup Agents"
; Shortcuts under the old name, left behind when an older version is updated where it is.
Type: files; Name: "{autoprograms}\SyncSamurai\SyncSamurai.lnk"
Type: files; Name: "{autoprograms}\SyncSamurai\SyncSamurai Device Backup Agents.lnk"
Type: files; Name: "{autoprograms}\SyncSamurai\How to pin SyncSamurai to the taskbar.lnk"
Type: dirifempty; Name: "{autoprograms}\SyncSamurai"
Type: files; Name: "{autodesktop}\SyncSamurai.lnk"
; The helper shortcut of 1.3.3 and 1.3.4: pins made from it carried its name.
Type: files; Name: "{app}\Open after setup.lnk"
; The instructions file under its earlier name.
Type: files; Name: "{app}\How to pin SyncSamurai to the taskbar.txt"
; The agent installers carry the version in their names, so a newer version never overwrites them. An update done in place
; (see service-keep.iss) has no uninstaller run to remove the old ones, so they are cleared out before the new ones arrive.
Type: files; Name: "{app}\SyncSamurai Pro Device Backup Agents\Android\SyncSamuraiPro-Agent-*"
Type: files; Name: "{app}\SyncSamurai Pro Device Backup Agents\iOS\SyncSamuraiPro-Agent-*"
Type: files; Name: "{app}\SyncSamurai Pro Device Backup Agents\Linux\SyncSamuraiPro-Agent-*"
Type: files; Name: "{app}\SyncSamurai Pro Device Backup Agents\macOS\SyncSamuraiPro-Agent-*"
Type: files; Name: "{app}\SyncSamurai Pro Device Backup Agents\Windows\SyncSamuraiPro-Agent-*"

[Icons]
Name: "{group}\How to pin SyncSamurai Pro to the taskbar"; Filename: "{app}\How to pin SyncSamurai Pro to the taskbar.txt"
Name: "{group}\SyncSamurai Pro"; Filename: "{app}\SyncSamurai.exe"
Name: "{group}\SyncSamurai Pro Device Backup Agents"; Filename: "{app}\SyncSamurai Pro Device Backup Agents"
Name: "{autodesktop}\SyncSamurai Pro"; Filename: "{app}\SyncSamurai.exe"; Tasks: desktopicon

[Run]
; SyncSamurai Pro opens with a short guide to pinning it to the taskbar (it closes by itself after about 30 seconds unless clicked).
; The request for the guide is a file (AskForPinHelp): an argument would be saved into the pin.
; A Setup running as administrator hands the app to Explorer, which opens it with the signed-in user's normal rights:
; "runasoriginaluser" can't do that once the command shell has started the elevated copy (see NextButtonClick).
Filename: "{app}\SyncSamurai.exe"; Description: "Start SyncSamurai Pro and show me how to pin it to the taskbar"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: not IsAdmin; BeforeInstall: AskForPinHelp
Filename: "{win}\explorer.exe"; Parameters: """{app}\SyncSamurai.exe"""; Description: "Start SyncSamurai Pro and show me how to pin it to the taskbar"; Flags: nowait postinstall skipifsilent; Check: IsAdmin; BeforeInstall: AskForPinHelp
; An update started from inside SyncSamurai Pro (silent) reopens it when done.
Filename: "{app}\SyncSamurai.exe"; Flags: nowait runasoriginaluser; Check: HasParam('/RELAUNCH') and not IsAdmin
Filename: "{win}\explorer.exe"; Parameters: """{app}\SyncSamurai.exe"""; Flags: nowait; Check: HasParam('/RELAUNCH') and IsAdmin

[Code]
const
  ServiceRoot = HKLM;
  ServiceKey = 'SYSTEM\CurrentControlSet\Services\SyncSamuraiService';
  ServiceExe = 'SyncSamuraiService.exe';
  ServiceVerb = 'runas';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E0B1D52-5C9B-4F0E-9B53-53594E4353A1}_is1';
  { ssupdate status flags }
  AppOpen = 1;
  AppBusy = 2;
  CliRunning = 4;
  ServiceBusy = 8;
  ServiceRunning = 16;

var
  RestartService: Boolean;
  { Set when the user already agreed, as Setup started, to stop SyncSamurai Pro and replace the old version. }
  StartConfirmed: Boolean;
  { Set when the old version must be replaced where it is, without running its uninstaller (see service-keep.iss). }
  InPlaceDir: String;
  { The developer's message that scrolls slowly while the files are installed. }
  MsgPanel: TPanel;
  MsgText: TNewStaticText;
  SpeedText: TNewStaticText;
  PauseButton: TNewButton;
  ScrollTimer: LongWord;
  ScrollPos: Extended;
  ScrollSpeed: Integer;   { 1 (slowest) .. 10 }
  ScrollPaused: Boolean;
  LastTick: DWORD;
  HoldUntil: DWORD;

#include "installer-welcome.iss"
#include "installer-pages.iss"
#include "service-keep.iss"
#include "uninstall-clean.iss"

#include "installer-install.iss"
#include "installer-remove.iss"
