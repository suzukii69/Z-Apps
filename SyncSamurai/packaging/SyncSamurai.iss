; SyncSamurai setup (Inno Setup). Built by tools\Build-Dist.ps1, which passes /DAppVersion=... /DStage=... /DOutDir=...
; Installs for the current user (no administrator rights, %LOCALAPPDATA%\Programs\SyncSamurai) or, when chosen at the start, for all users
; (Program Files, asks for administrator approval), together with the
; "SyncSamurai Device Backup Agents" folder (the installers for phones, other PCs, Macs and Linux).
; The optional Windows service (backups before anyone signs in) is set up later from Settings → Service.

#ifndef AppVersion
  #define AppVersion "1.0"
#endif
#ifndef Stage
  #define Stage "..\dist\stage\app"
#endif
#ifndef OutDir
  #define OutDir "..\dist\SyncSamurai"
#endif
#ifndef DonationFile
  #define DonationFile "E:\Temp\Donation-Info\x-cdf.txt"
#endif

[Setup]
AppId={{6E0B1D52-5C9B-4F0E-9B53-53594E4353A1}
AppName=SyncSamurai
AppVersion={#AppVersion}
AppVerName=SyncSamurai {#AppVersion}
AppPublisher=SyncSamurai
DefaultDirName={autopf}\SyncSamurai
DefaultGroupName=SyncSamurai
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
OutputBaseFilename=SyncSamurai-Setup_v{#AppVersion}
SetupIconFile=..\src\SyncSamurai.App\Assets\SyncSamurai.ico
UninstallDisplayIcon={app}\SyncSamurai.exe
UninstallDisplayName=SyncSamurai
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

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; The helper also goes to {tmp} so Setup can use it before anything is installed.
Source: "{#Stage}\ssupdate.exe"; Flags: dontcopy
; The opening animation (74 frames, 3 seconds), unpacked to {tmp} only while Setup is open.
Source: "intro\frames\intro_*.bmp"; Flags: dontcopy
Source: "How to pin SyncSamurai to the taskbar.txt"; DestDir: "{app}"; Flags: ignoreversion
; The developer's donation addresses (the app uses its own built-in copy; this one is kept with it, hidden and read-only).
Source: "{#DonationFile}"; DestDir: "{app}"; Attribs: hidden readonly; Flags: ignoreversion overwritereadonly uninsremovereadonly

[InstallDelete]
; The agent installers carry the version in their names, so a newer version never overwrites them. An update done in place
; (see service-keep.iss) has no uninstaller run to remove the old ones, so they are cleared out before the new ones arrive.
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\Android\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\iOS\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\Linux\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\macOS\SyncSamurai-Agent-*"
Type: files; Name: "{app}\SyncSamurai Device Backup Agents\Windows\SyncSamurai-Agent-*"

[Icons]
Name: "{group}\How to pin SyncSamurai to the taskbar"; Filename: "{app}\How to pin SyncSamurai to the taskbar.txt"
Name: "{group}\SyncSamurai"; Filename: "{app}\SyncSamurai.exe"
Name: "{group}\SyncSamurai Device Backup Agents"; Filename: "{app}\SyncSamurai Device Backup Agents"
Name: "{autodesktop}\SyncSamurai"; Filename: "{app}\SyncSamurai.exe"; Tasks: desktopicon

[Run]
; SyncSamurai opens with a short guide to pinning it to the taskbar (it closes by itself after about 30 seconds unless clicked).
Filename: "{app}\SyncSamurai.exe"; Parameters: "--pin-help"; Description: "Start SyncSamurai and show me how to pin it to the taskbar"; Flags: nowait postinstall skipifsilent runasoriginaluser
; An update started from inside SyncSamurai (silent) reopens it when done.
Filename: "{app}\SyncSamurai.exe"; Flags: nowait runasoriginaluser; Check: HasParam('/RELAUNCH')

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
  { Set when the user already agreed, as Setup started, to stop SyncSamurai and replace the old version. }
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

function SetTimer(hWnd: HWND; nIDEvent: UINT_PTR; uElapse: UINT; lpTimerFunc: NativeInt): UINT_PTR;
  external 'SetTimer@user32.dll stdcall';
function KillTimer(hWnd: HWND; nIDEvent: UINT_PTR): BOOL;
  external 'KillTimer@user32.dll stdcall';
function GetTickCount: DWORD;
  external 'GetTickCount@kernel32.dll stdcall';
function PostMessage(hWnd: HWND; Msg: UINT; wParam, lParam: Longint): BOOL;
  external 'PostMessageW@user32.dll stdcall';

const
  IntroFrames = 74;
  IntroMs = 40;      { 74 x 40 ms = 2.96 seconds, played once }

var
  IntroPage: TInputOptionWizardPage;
  IntroImage: TBitmapImage;
  IntroTimer: LongWord;
  IntroStart: DWORD;
  IntroFrame: Integer;
  Relaunching: Boolean;

{ Only the first, interactive run asks (and animates). A silent run, a run given /ALLUSERS or /CURRENTUSER, or the
  elevated copy Setup restarts for "all users" all skip it. }
function IntroWanted: Boolean;
var
  I: Integer;
  P: String;
begin
  Result := not WizardSilent;
  for I := 1 to ParamCount do
  begin
    P := Uppercase(ParamStr(I));
    if (P = '/ALLUSERS') or (P = '/CURRENTUSER') or (P = '/INTRODONE') then Result := False;
  end;
end;

function IntroFrameName(I: Integer): String;
begin
  if I < 10 then Result := 'intro_0' + IntToStr(I) + '.bmp' else Result := 'intro_' + IntToStr(I) + '.bmp';
end;

procedure ShowIntroFrame(I: Integer);
begin
  IntroImage.Bitmap.LoadFromFile(AddBackslash(ExpandConstant('{tmp}')) + IntroFrameName(I));
  IntroFrame := I;
end;

procedure StopIntro;
begin
  if IntroTimer <> 0 then
  begin
    KillTimer(0, IntroTimer);
    IntroTimer := 0;
  end;
end;

procedure IntroTick(Arg1: HWND; Arg2: UINT; Arg3: UINT_PTR; Arg4: DWORD);
var
  I: Integer;
begin
  I := Integer(GetTickCount - IntroStart) div IntroMs;
  if I >= IntroFrames - 1 then
  begin
    I := IntroFrames - 1;
    StopIntro;
  end;
  if I <> IntroFrame then ShowIntroFrame(I);
end;

{ Choosing an option or clicking the picture skips straight to the last frame. }
procedure IntroSkip(Sender: TObject);
begin
  if IntroTimer <> 0 then
  begin
    StopIntro;
    ShowIntroFrame(IntroFrames - 1);
  end;
end;

const
  DevMessage =
    'Developed by H.R.S. (aka: Suzukii),' + #13#10 +
    '"Just a humble, financially challenged, developer at the time of the this idea for an app becoming a reality",' + #13#10 +
    'Currently free, just needing an "AttaBoy" compliment, if and when, you see ''em.' + #13#10 +
    'You can also buy the Developer a coffee by visiting the "About the Developer" section under the "Preferences" or "Settings" menu options.' + #13#10 + #13#10 +
    'No sharing of this app or any of its contents without explicit, written consent from the developer, H.R.S. (aka: Suzukii), from 2026 thru 3000.';

var
  OldIsAllUsers: Boolean;
  SettingsPage: TInputOptionWizardPage;
  BackupNote: String;

{ An uninstall entry only counts if its uninstaller still exists. If the program was removed some other way (an uninstall
  that was cut short, a deleted folder), the entry is a leftover: Windows hides it from Installed apps and Setup must not
  talk about a version that isn't there. }
function EntryAliveHKCU: Boolean;
var
  U: String;
begin
  Result := RegQueryStringValue(HKCU, UninstallKey, 'UninstallString', U) and FileExists(RemoveQuotes(U));
end;

function EntryAliveHKLM: Boolean;
var
  U: String;
begin
  Result := RegQueryStringValue(HKLM, UninstallKey, 'UninstallString', U) and FileExists(RemoveQuotes(U));
end;

{ An earlier SyncSamurai was installed either for this user only (HKCU) or for all users (HKLM). }
function OldValue(const Name: String; var Value: String): Boolean;
begin
  Result := EntryAliveHKCU and RegQueryStringValue(HKCU, UninstallKey, Name, Value);
  if Result then
    OldIsAllUsers := False
  else
  begin
    Result := EntryAliveHKLM and RegQueryStringValue(HKLM, UninstallKey, Name, Value);
    if Result then OldIsAllUsers := True;
  end;
end;

{ Clears the leftover entries described above (the all-users one only when Setup runs elevated). }
procedure RemoveStaleEntries;
begin
  if RegKeyExists(HKCU, UninstallKey) and not EntryAliveHKCU then
  begin
    Log('Removing a leftover uninstall entry (its uninstaller is gone): HKCU');
    RegDeleteKeyIncludingSubkeys(HKCU, UninstallKey);
  end;
  if IsAdmin and RegKeyExists(HKLM, UninstallKey) and not EntryAliveHKLM then
  begin
    Log('Removing a leftover uninstall entry (its uninstaller is gone): HKLM');
    RegDeleteKeyIncludingSubkeys(HKLM, UninstallKey);
  end;
end;

function DataDirPath: String;
begin
  Result := ExpandConstant('{localappdata}\SyncSamurai');
end;

{ Copies the jobs, settings and logs to Documents\SyncSamurai Settings Backup\<date and time>.
  Returns that folder, or '' if the copy didn't work (then nothing may be deleted). }
function SaveSettingsCopy: String;
var
  Dest: String;
  Code: Integer;
begin
  Result := '';
  Dest := ExpandConstant('{userdocs}\SyncSamurai Settings Backup\') + GetDateTimeString('yyyymmdd_hhnnss', #0, #0);
  if Exec(ExpandConstant('{cmd}'), '/C xcopy "' + DataDirPath + '" "' + Dest + '" /E /I /H /Y /Q', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
    Result := Dest;
end;

procedure ShowSpeed;
begin
  if ScrollPaused then
    SpeedText.Caption := 'Paused'
  else
    SpeedText.Caption := 'Speed ' + IntToStr(ScrollSpeed) + ' of 10';
end;

procedure ScrollTick(Arg1: HWND; Arg2: UINT; Arg3: UINT_PTR; Arg4: DWORD);
var
  Tick: DWORD;
begin
  Tick := GetTickCount;
  if (not ScrollPaused) and (Tick >= HoldUntil) then
  begin
    { 6 pixels a second per speed step: the default (3) is a slow, easy read. }
    ScrollPos := ScrollPos + Integer(Tick - LastTick) * ScrollSpeed * 6 / 1000.0;
    if ScrollPos > MsgText.Height + MsgPanel.ClientHeight then
      ScrollPos := 0;  { start again from the bottom }
    MsgText.Top := MsgPanel.ClientHeight - Round(ScrollPos);
  end;
  LastTick := Tick;
end;

procedure SlowerClick(Sender: TObject);
begin
  if ScrollSpeed > 1 then ScrollSpeed := ScrollSpeed - 1;
  ScrollPaused := False;
  PauseButton.Caption := 'Pause';
  ShowSpeed;
end;

procedure FasterClick(Sender: TObject);
begin
  if ScrollSpeed < 10 then ScrollSpeed := ScrollSpeed + 1;
  ScrollPaused := False;
  PauseButton.Caption := 'Pause';
  ShowSpeed;
end;

procedure PauseClick(Sender: TObject);
begin
  ScrollPaused := not ScrollPaused;
  if ScrollPaused then PauseButton.Caption := 'Resume' else PauseButton.Caption := 'Pause';
  ShowSpeed;
end;

procedure StopScrolling;
begin
  if ScrollTimer <> 0 then
  begin
    KillTimer(0, ScrollTimer);
    ScrollTimer := 0;
  end;
end;

procedure InitializeWizard;
var
  I: Integer;
  Page: TWizardPage;
  Btn: TNewButton;
  Top, BtnTop, W: Integer;
begin
  ScrollSpeed := 3;

  { The very first page asks who Setup is for, above a short animation (skipped when it was already answered). }
  IntroPage := CreateInputOptionPage(wpWelcome, 'Who is this installation for?',
    'Choose who will use SyncSamurai on this PC.',
    'Setup restarts with administrator approval if you choose all users.', True, False);
  IntroPage.Add('Just for me (recommended): no administrator approval needed');
  IntroPage.Add('For all users of this PC: asks for administrator approval');
  if IsAdminInstallMode then IntroPage.SelectedValueIndex := 1 else IntroPage.SelectedValueIndex := 0;
  if IntroWanted then
  begin
    for I := 0 to IntroFrames - 1 do ExtractTemporaryFile(IntroFrameName(I));   { one by one: a wildcard finds nothing }
    IntroImage := TBitmapImage.Create(WizardForm);
    IntroImage.Parent := IntroPage.Surface;
    IntroImage.Stretch := True;
    IntroImage.Height := IntroPage.SurfaceHeight - ScaleY(100);
    IntroImage.Width := IntroImage.Height * 16 div 9;
    if IntroImage.Width > IntroPage.SurfaceWidth then
    begin
      IntroImage.Width := IntroPage.SurfaceWidth;
      IntroImage.Height := IntroImage.Width * 9 div 16;
    end;
    IntroImage.Left := (IntroPage.SurfaceWidth - IntroImage.Width) div 2;
    IntroImage.Top := 0;
    IntroImage.OnClick := @IntroSkip;
    IntroPage.CheckListBox.OnClickCheck := @IntroSkip;
    IntroPage.CheckListBox.Top := IntroImage.Height + ScaleY(8);
    IntroPage.CheckListBox.Height := IntroPage.SurfaceHeight - IntroPage.CheckListBox.Top;
    ShowIntroFrame(0);
  end;

  SettingsPage := CreateInputOptionPage(wpWelcome, 'Your previous settings',
    'SyncSamurai found jobs and settings from an earlier installation.',
    'What should Setup do with your jobs, settings, run logs, saved history and paired devices? ' +
    'Your own files and the backups inside your sync folders are never touched.', True, False);
  SettingsPage.Add('Keep them (recommended): everything stays just as you left it');
  SettingsPage.Add('Save a copy to my Documents folder, then remove them and start fresh');
  SettingsPage.Add('Remove them without a copy and start fresh');
  SettingsPage.SelectedValueIndex := 0;

  Page := PageFromID(wpInstalling);
  W := Page.SurfaceWidth;
  Top := WizardForm.ProgressGauge.Top + WizardForm.ProgressGauge.Height + ScaleY(14);
  BtnTop := Page.SurfaceHeight - ScaleY(25);

  MsgPanel := TPanel.Create(WizardForm);
  MsgPanel.Parent := Page.Surface;
  MsgPanel.SetBounds(0, Top, W, BtnTop - Top - ScaleY(8));
  MsgPanel.BevelOuter := bvNone;
  MsgPanel.BorderStyle := bsSingle;
  MsgPanel.ParentBackground := True;   { takes the dark style's colours }

  MsgText := TNewStaticText.Create(WizardForm);
  MsgText.Parent := MsgPanel;
  MsgText.AutoSize := False;
  MsgText.WordWrap := True;
  MsgText.Left := ScaleX(12);
  MsgText.Width := MsgPanel.ClientWidth - ScaleX(24);
  MsgText.Caption := DevMessage;
  MsgText.AutoSize := True;   { grows to fit the wrapped text }
  MsgText.Top := ScaleY(8);   { first lines readable straight away, then it starts to scroll }
  ScrollPos := MsgPanel.ClientHeight - ScaleY(8);

  Btn := TNewButton.Create(WizardForm);
  Btn.Parent := Page.Surface;
  Btn.SetBounds(0, BtnTop, ScaleX(75), ScaleY(23));
  Btn.Caption := 'Slower';
  Btn.OnClick := @SlowerClick;

  PauseButton := TNewButton.Create(WizardForm);
  PauseButton.Parent := Page.Surface;
  PauseButton.SetBounds(ScaleX(81), BtnTop, ScaleX(75), ScaleY(23));
  PauseButton.Caption := 'Pause';
  PauseButton.OnClick := @PauseClick;

  Btn := TNewButton.Create(WizardForm);
  Btn.Parent := Page.Surface;
  Btn.SetBounds(ScaleX(162), BtnTop, ScaleX(75), ScaleY(23));
  Btn.Caption := 'Faster';
  Btn.OnClick := @FasterClick;

  SpeedText := TNewStaticText.Create(WizardForm);
  SpeedText.Parent := Page.Surface;
  SpeedText.Left := ScaleX(248);
  SpeedText.Top := BtnTop + ScaleY(4);
  ShowSpeed;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Extra: String;
begin
  if (CurPageID = IntroPage.ID) and IntroWanted and (IntroTimer = 0) and (IntroFrame < IntroFrames - 1) then
  begin
    IntroStart := GetTickCount;
    IntroTimer := SetTimer(0, 0, 20, CreateCallback(@IntroTick));
  end
  else if CurPageID <> IntroPage.ID then
    StopIntro;

  if (CurPageID = wpInstalling) and (ScrollTimer = 0) then
  begin
    LastTick := GetTickCount;
    HoldUntil := LastTick + 2500;
    ScrollTimer := SetTimer(0, 0, 40, CreateCallback(@ScrollTick));
  end
  else if CurPageID <> wpInstalling then
    StopScrolling;

  if CurPageID = wpFinished then
  begin
    Extra := '';
    if BackupNote <> '' then
      Extra := Extra + #13#10#13#10 + 'A copy of your previous settings was saved to:' + #13#10 + BackupNote;
    Extra := Extra + #13#10#13#10 + 'Tip: to keep SyncSamurai one click away, start it, right-click its taskbar icon and choose "Pin to taskbar". ' +
             'Windows only lets you pin an app yourself. These steps are also in the Start menu (SyncSamurai > How to pin SyncSamurai to the taskbar) ' +
             'and in SyncSamurai under Preferences > Settings > Taskbar.';
    if Extra <> '' then
      WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + Extra;
  end;
end;

{ The settings question only appears when an earlier installation left settings behind. }
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := ((PageID = SettingsPage.ID) and not DirExists(DataDirPath)) or
            ((PageID = IntroPage.ID) and not IntroWanted);
end;

{ "All users" from a per-user Setup: restart this Setup elevated (Windows asks for approval) and close this one. }
function NextButtonClick(CurPageID: Integer): Boolean;
var
  Code: Integer;
begin
  Result := True;
  if (CurPageID = IntroPage.ID) and (IntroPage.SelectedValueIndex = 1) and not IsAdminInstallMode then
  begin
    StopIntro;
    if ShellExec('runas', ExpandConstant('{srcexe}'), '/ALLUSERS /INTRODONE', '', SW_SHOWNORMAL, ewNoWait, Code) then
    begin
      Relaunching := True;
      PostMessage(WizardForm.Handle, $0010, 0, 0);   { WM_CLOSE: ends this Setup without a question }
    end
    else
      SuppressibleMsgBox('Setup was not given administrator approval, so it cannot install for all users. ' +
        'Choose "Just for me", or try again.', mbInformation, MB_OK, IDOK);
    Result := False;
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if Relaunching then Confirm := False;
end;

procedure DeinitializeSetup;
begin
  StopIntro;
  StopScrolling;
end;

#include "service-keep.iss"
#include "uninstall-clean.iss"

function Flag(Status, Bit: Integer): Boolean;
begin
  Result := (Status and Bit) <> 0;
end;

{ Runs ssupdate.exe and returns its exit code (-1 if it couldn't run). }
function Helper(const Exe, Params: String): Integer;
var
  Code: Integer;
begin
  if Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then Result := Code else Result := -1;
  Log(Format('ssupdate %s -> %d', [Params, Result]));
end;

{ What's running, in words, for the prompt. }
function Describe(Status: Integer): String;
begin
  Result := '';
  if Flag(Status, AppBusy) then Result := Result + '  - SyncSamurai is open and running a job' + #13#10
  else if Flag(Status, AppOpen) then Result := Result + '  - SyncSamurai is open (a job may be running)' + #13#10;
  if Flag(Status, CliRunning) then Result := Result + '  - the ssync command line is running (probably a sync)' + #13#10;
  if Flag(Status, ServiceBusy) then Result := Result + '  - the background service is running a job' + #13#10;
end;

{ Stops the service (Windows asks for permission) and waits for it. }
procedure StopService(const Exe: String);
var
  Code: Integer;
begin
  if not ServiceInstalled then Exit;
  if ShellExec('runas', ExpandConstant('{sys}\sc.exe'), 'stop SyncSamuraiService', '', SW_HIDE, ewWaitUntilTerminated, Code) then
  begin
    RestartService := True;
    if Helper(Exe, 'waitservice 60') <> 0 then Sleep(3000);
  end;
end;

{ Where an installed SyncSamurai lives (the default per-user folder if the registry doesn't say). }
function InstalledDir: String;
begin
  if not OldValue('InstallLocation', Result) then Result := '';
  if Result = '' then Result := ExpandConstant('{localappdata}\Programs\SyncSamurai');
  Result := RemoveBackslashUnlessRoot(Result);
end;

{ First thing when Setup starts: is an earlier SyncSamurai running? If so, say what is running and, with the user's OK,
  stop its jobs and close it before showing the rest of Setup. Saying No ends Setup without changing anything. }
function InitializeSetup: Boolean;
var
  Exe, OldVersion, Msg, Running, Wait: String;
  Status: Integer;
  HasOld: Boolean;
begin
  Result := True;
  StartConfirmed := False;
  RemoveStaleEntries;
  ExtractTemporaryFile('ssupdate.exe');
  Exe := ExpandConstant('{tmp}\ssupdate.exe');
  HasOld := OldValue('UninstallString', OldVersion);
  if not OldValue('DisplayVersion', OldVersion) then OldVersion := '';

  Status := Helper(Exe, 'status "' + InstalledDir + '"');
  if Status < 0 then Status := 0;
  Running := Describe(Status);
  if Running = '' then Exit;   { nothing running: carry on with Setup as usual }

  if HasOld and (OldVersion <> '') then
    Msg := 'SyncSamurai v' + OldVersion + ' is running right now:' + #13#10 + Running
  else
    Msg := 'SyncSamurai is running right now:' + #13#10 + Running;
  Msg := Msg + #13#10 + 'To install v{#AppVersion}, Setup will first:' + #13#10 +
         '  - stop any running jobs (files already copied are kept; the rest is picked up on the next run)' + #13#10;
  if Flag(Status, AppOpen or CliRunning) then
    Msg := Msg + '  - close SyncSamurai' + #13#10;
  if HasOld then
    Msg := Msg + '  - then, when you click Install, replace the old version' + #13#10;
  Msg := Msg + #13#10 + 'Nothing is removed yet; you choose what happens to your settings in Setup.' + #13#10#13#10 + 'Stop and close SyncSamurai now?';

  if SuppressibleMsgBox(Msg, mbConfirmation, MB_YESNO, IDYES) <> IDYES then
  begin
    SuppressibleMsgBox('Nothing was changed. Run Setup again when you are ready.', mbInformation, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  { v1.1 and later stop their jobs and close when asked; v1.0 can't be asked, so it only gets a short grace period. }
  if OldVersion = '1.0' then Wait := '10' else Wait := '90';
  if Flag(Status, AppOpen or CliRunning) then
    if Helper(Exe, 'stop "' + InstalledDir + '" ' + Wait) <> 0 then
    begin
      SuppressibleMsgBox('SyncSamurai could not be closed. Close it from its tray icon (Exit), then run Setup again.',
        mbError, MB_OK, IDOK);
      Result := False;
      Exit;
    end;
  StartConfirmed := True;
end;

{ Before files are copied: find an older version, say what's running, and with the user's OK stop the jobs, close
  SyncSamurai and uninstall the old version (jobs, settings and logs live elsewhere and are kept). }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Exe, OldDir, OldVersion, Uninstaller, Msg, Running, Wait: String;
  Status, Code: Integer;
  HasOld, Removed: Boolean;
begin
  Result := '';
  RestartService := False;
  ExtractTemporaryFile('ssupdate.exe');
  Exe := ExpandConstant('{tmp}\ssupdate.exe');

  HasOld := OldValue('UninstallString', Uninstaller);
  if not OldValue('DisplayVersion', OldVersion) then OldVersion := '';
  if not OldValue('InstallLocation', OldDir) then OldDir := '';
  if HasOld then OldValue('UninstallString', Uninstaller);   { sets OldIsAllUsers for the old install }
  if OldDir = '' then OldDir := WizardDirValue;
  OldDir := RemoveBackslashUnlessRoot(OldDir);

  Status := Helper(Exe, 'status "' + OldDir + '"');
  if Status < 0 then Status := 0;
  Running := Describe(Status);

  if not HasOld and (Running = '') then
  begin
    StopService(Exe);
    Exit;
  end;

  if HasOld then
    Msg := 'SyncSamurai v' + OldVersion + ' is installed.' + #13#10#13#10
  else
    Msg := '';
  if Running <> '' then
    Msg := Msg + 'Right now:' + #13#10 + Running + #13#10;
  Msg := Msg + 'Before installing v{#AppVersion}, Setup will:' + #13#10;
  if Flag(Status, AppOpen or AppBusy or CliRunning or ServiceBusy) then
    Msg := Msg + '  - stop any running jobs (files already copied are kept; the rest is picked up on the next run)' + #13#10;
  if Flag(Status, AppOpen or CliRunning) then
    Msg := Msg + '  - close SyncSamurai' + #13#10;
  InPlaceDir := '';
  if HasOld and MustUpdateInPlace(OldVersion, OldDir, WizardDirValue) then InPlaceDir := OldDir;
  if InPlaceDir <> '' then
    Msg := Msg + '  - update v' + OldVersion + ' where it is, so the background service is kept' + #13#10
  else if HasOld then
    Msg := Msg + '  - uninstall v' + OldVersion + #13#10;
  { Say exactly what was chosen for the old settings, so this summary matches the settings page. }
  if DirExists(DataDirPath) then
    case SettingsPage.SelectedValueIndex of
      1: Msg := Msg + '  - save a copy of your jobs, settings and logs to your Documents folder (SyncSamurai Settings Backup), then remove them' + #13#10;
      2: Msg := Msg + '  - REMOVE your jobs, settings, logs and paired devices, with no copy (this cannot be undone)' + #13#10;
    end;
  if DirExists(DataDirPath) and (SettingsPage.SelectedValueIndex = 0) then
    Msg := Msg + #13#10 + 'Your jobs, settings and logs are kept.'
  else if DirExists(DataDirPath) and (SettingsPage.SelectedValueIndex = 1) then
    Msg := Msg + #13#10 + 'You start fresh; your settings copy is kept in Documents.'
  else if DirExists(DataDirPath) then
    Msg := Msg + #13#10 + 'You start fresh, as you chose.';
  if ServiceInstalled then
    Msg := Msg + ' The background service is paused during the update and started again afterwards (Windows asks for permission).';
  Msg := Msg + #13#10#13#10 + 'Continue?';

  if StartConfirmed and not Flag(Status, AppOpen or AppBusy or CliRunning) then
    Log('Already confirmed when Setup started.')
  else if SuppressibleMsgBox(Msg, mbConfirmation, MB_YESNO, IDYES) <> IDYES then
  begin
    Result := 'Nothing was changed. Close SyncSamurai yourself (tray icon > Exit) and run Setup again when you are ready.';
    Exit;
  end;

  { v1.1 and later stop their jobs and close when asked; v1.0 can't be asked, so it only gets a short grace period. }
  if OldVersion = '1.0' then Wait := '10' else Wait := '90';
  if Flag(Status, AppOpen or CliRunning) then
    if Helper(Exe, 'stop "' + OldDir + '" ' + Wait) <> 0 then
    begin
      Result := 'SyncSamurai could not be closed. Close it from its tray icon (Exit), then run Setup again.';
      Exit;
    end;

  StopService(Exe);

  if HasOld then
  begin
    if InPlaceDir <> '' then
      Log('Service installed and old version ' + OldVersion + ': updating in place instead of uninstalling first.')
    else
    begin
      Uninstaller := RemoveQuotes(Uninstaller);
      { An all-users install can only be removed with administrator approval. }
      if OldIsAllUsers and not IsAdmin then
        Removed := ShellExec('runas', Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /KEEPSERVICE', '', SW_HIDE, ewWaitUntilTerminated, Code)
      else
        Removed := Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /KEEPSERVICE', '', SW_HIDE, ewWaitUntilTerminated, Code);
      if not Removed or (Code <> 0) then
      begin
        Result := 'The installed version couldn''t be uninstalled (code ' + IntToStr(Code) + '). Uninstall SyncSamurai from Settings > Apps, then run Setup again.';
        Exit;
      end;
      { The uninstaller finishes from a copy in TEMP; give it a moment to remove the old files. }
      Code := 0;
      while (FileExists(AddBackslash(OldDir) + 'SyncSamurai.exe') or FileExists(Uninstaller)) and (Code < 60) do
      begin
        Sleep(250);
        Code := Code + 1;
      end;
      Log('Old version uninstalled.');
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  Saved: String;
begin
  { What the user chose for the settings of an earlier installation (the old program is already gone and closed). }
  if (CurStep = ssInstall) and (SettingsPage.SelectedValueIndex > 0) and DirExists(DataDirPath) then
  begin
    Saved := '';
    if SettingsPage.SelectedValueIndex = 1 then
    begin
      Saved := SaveSettingsCopy;
      if Saved = '' then
        MsgBox('A copy of your settings could not be saved, so they were NOT removed. They are still in ' + DataDirPath + '.', mbInformation, MB_OK)
      else
        BackupNote := Saved;
    end;
    if (SettingsPage.SelectedValueIndex = 2) or (Saved <> '') then
      if not DelTree(DataDirPath, True, True, True) then
        MsgBox('Some of your old settings in ' + DataDirPath + ' could not be removed (a file may be in use). You can delete that folder yourself.', mbInformation, MB_OK);
  end;
  if (CurStep = ssInstall) and (InPlaceDir <> '') then
    DropOldUninstaller(InPlaceDir);
  if (CurStep = ssPostInstall) and RestartService then
    ShellExec('runas', ExpandConstant('{sys}\sc.exe'), 'start SyncSamuraiService', '', SW_HIDE, ewNoWait, Code);
end;

{ Uninstalling on its own (not from an update): close a running SyncSamurai first, with the user's OK.
  Started from the app's "Uninstall SyncSamurai…" (/FROMAPP), the app is already closing: just wait for it. }
function InitializeUninstall: Boolean;
var
  Exe, Msg, Running: String;
  Status, Tries: Integer;
begin
  Result := True;
  Exe := ExpandConstant('{app}\ssupdate.exe');
  if not FileExists(Exe) then Exit;
  Status := Helper(Exe, 'status "' + ExpandConstant('{app}') + '"');
  if HasParam('/FROMAPP') then
  begin
    Tries := 0;
    while (Status > 0) and Flag(Status, AppOpen) and (Tries < 60) do
    begin
      Sleep(500);
      Tries := Tries + 1;
      Status := Helper(Exe, 'status "' + ExpandConstant('{app}') + '"');
    end;
  end;
  if Status < 0 then Exit;
  Running := Describe(Status);
  if Running = '' then Exit;
  Msg := 'Right now:' + #13#10 + Running + #13#10 +
         'Stop the running jobs and close SyncSamurai, then uninstall it?';
  if SuppressibleMsgBox(Msg, mbConfirmation, MB_YESNO, IDYES) <> IDYES then
  begin
    Result := False;
    Exit;
  end;
  if Flag(Status, AppOpen or CliRunning) then
    if Helper(Exe, 'stop "' + ExpandConstant('{app}') + '" 90') <> 0 then
    begin
      SuppressibleMsgBox('SyncSamurai could not be closed. Close it from its tray icon (Exit) and try again.', mbError, MB_OK, IDOK);
      Result := False;
    end;
end;

procedure SHChangeNotify(wEventId: Integer; uFlags: UINT; dwItem1, dwItem2: Integer);
  external 'SHChangeNotify@shell32.dll stdcall';

{ Removes SyncSamurai's pins ("SyncSamurai*.lnk") from a Windows pinned-items folder. Returns how many were removed. }
function RemovePins(const Dir: String): Integer;
var
  Rec: TFindRec;
begin
  Result := 0;
  if not FindFirst(Dir + '\SyncSamurai*.lnk', Rec) then Exit;
  try
    repeat
      if (Rec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
        if DeleteFile(Dir + '\' + Rec.Name) then Result := Result + 1;
    until not FindNext(Rec);
  finally
    FindClose(Rec);
  end;
end;

{ A taskbar (or Start menu) pin would be left pointing at a program that no longer exists. }
procedure RemoveTaskbarPins;
var
  Base: String;
  Removed: Integer;
begin
  Base := ExpandConstant('{userappdata}') + '\Microsoft\Internet Explorer\Quick Launch\User Pinned';
  Removed := RemovePins(Base + '\TaskBar') + RemovePins(Base + '\StartMenu');
  if Removed > 0 then
    SHChangeNotify($08000000, 0, 0, 0);  { tell Explorer the shortcuts changed }
end;

{ Asked straight after "Are you sure you want to completely remove SyncSamurai?" (the first uninstall step, before anything is
  removed): ONE screen (see AskDataChoices) decides what happens to the jobs, the logs and everything else. At most three screens
  in all: the "are you sure", that choice, and the final summary. An update (/KEEPSERVICE) keeps everything and asks nothing. }
procedure AskAboutSettings;
var
  DataDir: String;
begin
  DataDir := ExpandConstant('{localappdata}\SyncSamurai');
  if UninstallSilent or HasParam('/KEEPSERVICE') or not DirExists(DataDir) then Exit;
  AskDataChoices(DataDir);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunValue, Report: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    AskAboutSettings;
    { The service runs from this folder, so it goes before the files do. }
    RemoveServiceIfUninstalling;
  end;

  if (CurUninstallStep <> usPostUninstall) or HasParam('/KEEPSERVICE') then Exit;

  RemoveTaskbarPins;

  { "Start with Windows" would point at a program that no longer exists. }
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SyncSamurai', RunValue) then
    if Pos('SYNCSAMURAI.EXE', Uppercase(RunValue)) > 0 then
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SyncSamurai');

  Report := FinishRemoval(ExpandConstant('{app}'), ExpandConstant('{localappdata}\SyncSamurai'),
    ExpandConstant('{%USERPROFILE}\SyncSamurai Device Backups'));
  Log('After uninstalling:' + #13#10 + Report);
  if not UninstallSilent then
    MsgBox('SyncSamurai has been removed. Checked just now:' + #13#10#13#10 + Report, mbInformation, MB_OK);
end;
