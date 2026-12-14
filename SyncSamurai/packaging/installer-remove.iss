{ Uninstalling: closing the app, pins and what happens to the settings. }

{ Uninstalling on its own (not from an update): close a running SyncSamurai Pro first, with the user's OK.
  Started from the app's "Uninstall SyncSamurai Pro…" (/FROMAPP), the app is already closing: just wait for it. }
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
         'Stop the running jobs and close SyncSamurai Pro, then uninstall it?';
  if SuppressibleMsgBox(Msg, mbConfirmation, MB_YESNO, IDYES) <> IDYES then
  begin
    Result := False;
    Exit;
  end;
  if Flag(Status, AppOpen or CliRunning) then
    if Helper(Exe, 'stop "' + ExpandConstant('{app}') + '" 90') <> 0 then
    begin
      SuppressibleMsgBox('SyncSamurai Pro could not be closed. Close it from its tray icon (Exit) and try again.', mbError, MB_OK, IDOK);
      Result := False;
    end;
end;

procedure SHChangeNotify(wEventId: Integer; uFlags: UINT; dwItem1, dwItem2: Integer);
  external 'SHChangeNotify@shell32.dll stdcall';

{ Removes SyncSamurai Pro's pins ("SyncSamurai*.lnk") from a Windows pinned-items folder. Returns how many were removed. }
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
  if DeleteFile(Base + '\TaskBar\Open after setup.lnk') then Removed := Removed + 1;  { a pin made after 1.3.3 or 1.3.4 }
  if Removed > 0 then
    SHChangeNotify($08000000, 0, 0, 0);  { tell Explorer the shortcuts changed }
end;

{ Asked straight after "Are you sure you want to completely remove SyncSamurai Pro?" (the first uninstall step, before anything is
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
    MsgBox('SyncSamurai Pro has been removed. Checked just now:' + #13#10#13#10 + Report, mbInformation, MB_OK);
end;
