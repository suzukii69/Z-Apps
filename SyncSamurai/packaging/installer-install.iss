{ Stopping what runs, replacing the old version and finishing the installation. }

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
  if Flag(Status, AppBusy) then Result := Result + '  - SyncSamurai Pro is open and running a job' + #13#10
  else if Flag(Status, AppOpen) then Result := Result + '  - SyncSamurai Pro is open (a job may be running)' + #13#10;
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

{ Where an installed SyncSamurai Pro lives (the default per-user folder if the registry doesn't say). }
function InstalledDir: String;
begin
  if not OldValue('InstallLocation', Result) then Result := '';
  if Result = '' then Result := ExpandConstant('{localappdata}\Programs\SyncSamurai');
  Result := RemoveBackslashUnlessRoot(Result);
end;

{ First thing when Setup starts: is an earlier SyncSamurai Pro running? If so, say what is running and, with the user's OK,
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
    Msg := OldTitle(OldVersion) + ' is running right now:' + #13#10 + Running
  else
    Msg := 'SyncSamurai Pro is running right now:' + #13#10 + Running;
  Msg := Msg + #13#10 + 'To install SyncSamurai Pro {#AppVersion}, Setup will first:' + #13#10 +
         '  - stop any running jobs (files already copied are kept; the rest is picked up on the next run)' + #13#10;
  if Flag(Status, AppOpen or CliRunning) then
    Msg := Msg + '  - close SyncSamurai Pro' + #13#10;
  if HasOld then
    Msg := Msg + '  - then, when you click Install, replace ' + OldTitle(OldVersion) + #13#10;
  Msg := Msg + #13#10 + 'Nothing is removed yet; you choose what happens to your settings in Setup.' + #13#10#13#10 + 'Stop and close SyncSamurai Pro now?';

  if SuppressibleMsgBox(Msg, mbConfirmation, MB_YESNO, IDYES) <> IDYES then
  begin
    SuppressibleMsgBox('Nothing was changed. Run Setup again when you are ready.', mbInformation, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  { v1.1 and later stop their jobs and close when asked; v1.0 can't be asked, so it only gets a short grace period. }
  if (OldVersion = '1.0') and not OldIsPro then Wait := '10' else Wait := '90';
  if Flag(Status, AppOpen or CliRunning) then
    if Helper(Exe, 'stop "' + InstalledDir + '" ' + Wait) <> 0 then
    begin
      SuppressibleMsgBox('SyncSamurai Pro could not be closed. Close it from its tray icon (Exit), then run Setup again.',
        mbError, MB_OK, IDOK);
      Result := False;
      Exit;
    end;
  StartConfirmed := True;
end;

{ Before files are copied: find an older version, say what's running, and with the user's OK stop the jobs, close
  SyncSamurai Pro and uninstall the old version (jobs, settings and logs live elsewhere and are kept). }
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
    Msg := OldTitle(OldVersion) + ' is installed.' + #13#10#13#10
  else
    Msg := '';
  if Running <> '' then
    Msg := Msg + 'Right now:' + #13#10 + Running + #13#10;
  Msg := Msg + 'Before installing SyncSamurai Pro {#AppVersion}, Setup will:' + #13#10;
  if Flag(Status, AppOpen or AppBusy or CliRunning or ServiceBusy) then
    Msg := Msg + '  - stop any running jobs (files already copied are kept; the rest is picked up on the next run)' + #13#10;
  if Flag(Status, AppOpen or CliRunning) then
    Msg := Msg + '  - close SyncSamurai Pro' + #13#10;
  InPlaceDir := '';
  if HasOld and not OldIsPro and MustUpdateInPlace(OldVersion, OldDir, WizardDirValue) then InPlaceDir := OldDir;
  if InPlaceDir <> '' then
    Msg := Msg + '  - update ' + OldTitle(OldVersion) + ' where it is, so the background service is kept' + #13#10
  else if HasOld then
    Msg := Msg + '  - uninstall ' + OldTitle(OldVersion) + #13#10;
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
    Result := 'Nothing was changed. Close SyncSamurai Pro yourself (tray icon > Exit) and run Setup again when you are ready.';
    Exit;
  end;

  { v1.1 and later stop their jobs and close when asked; v1.0 can't be asked, so it only gets a short grace period. }
  if (OldVersion = '1.0') and not OldIsPro then Wait := '10' else Wait := '90';
  if Flag(Status, AppOpen or CliRunning) then
    if Helper(Exe, 'stop "' + OldDir + '" ' + Wait) <> 0 then
    begin
      Result := 'SyncSamurai Pro could not be closed. Close it from its tray icon (Exit), then run Setup again.';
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
        Result := 'The installed version couldn''t be uninstalled (code ' + IntToStr(Code) + '). Uninstall SyncSamurai Pro from Settings > Apps, then run Setup again.';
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

{ Changing between "just me" and "all users" moves the program to another folder. The background service and "start with
  Windows" still name the old one, which the uninstall just emptied: point them at the new folder. The service keeps its
  account and password; only its path changes. }
procedure FollowMove;
var
  Value, Exe, Rest, NewExe: String;
  P, Code: Integer;
begin
  NewExe := ExpandConstant('{app}\') + ServiceExe;
  if RegQueryStringValue(ServiceRoot, ServiceKey, 'ImagePath', Value) and (Copy(Value, 1, 1) = '"') then
  begin
    Rest := Copy(Value, 2, Length(Value));
    P := Pos('"', Rest);
    Exe := Copy(Rest, 1, P - 1);
    Delete(Rest, 1, P);
    if (P > 0) and (CompareText(Exe, NewExe) <> 0) and not FileExists(Exe) then
    begin
      StringChangeEx(Rest, '"', '\"', True);
      if ShellExec('runas', ExpandConstant('{sys}\sc.exe'), 'config SyncSamuraiService binPath= "\"' + NewExe + '\"' + Rest + '"',
        '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
        Log('Service moved to ' + NewExe)
      else
        SuppressibleMsgBox('The background service still points at the old folder and could not be moved (code ' + IntToStr(Code) +
          '). In SyncSamurai Pro, open Settings > Service, remove it and set it up again.', mbError, MB_OK, IDOK);
    end;
  end;

  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SyncSamurai', Value) and (Copy(Value, 1, 1) = '"') then
  begin
    Rest := Copy(Value, 2, Length(Value));
    P := Pos('"', Rest);
    Exe := Copy(Rest, 1, P - 1);
    Delete(Rest, 1, P);
    if (P > 0) and not FileExists(Exe) then
      RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SyncSamurai',
        '"' + ExpandConstant('{app}\SyncSamurai.exe') + '"' + Rest);
  end;
end;

{ The "show me how to pin it" box on the last page: the app shows the guide when it finds this installation's stamp here. }
procedure AskForPinHelp;
var
  Stamp: AnsiString;
begin
  if LoadStringFromFile(ExpandConstant('{app}\install-stamp.txt'), Stamp) then
    SaveStringToFile(ExpandConstant('{app}\pin-help.txt'), Stamp, False);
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
  { A new stamp for every install or reinstall: the app then asks once more what its close button should do. }
  if CurStep = ssPostInstall then
    SaveStringToFile(ExpandConstant('{app}\install-stamp.txt'), GetDateTimeString('yyyymmddhhnnss', #0, #0), False);
  if CurStep = ssPostInstall then FollowMove;
  if (CurStep = ssPostInstall) and RestartService then
    ShellExec('runas', ExpandConstant('{sys}\sc.exe'), 'start SyncSamuraiService', '', SW_HIDE, ewNoWait, Code);
end;
