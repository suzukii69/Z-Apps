{ Setup's own pages: an older version, the settings copy and the scrolling message. }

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

{ An earlier SyncSamurai Pro was installed either for this user only (HKCU) or for all users (HKLM). }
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

{ Versions up to 9.5 were called "SyncSamurai"; SyncSamurai Pro restarted the numbering at 1.0(Beta). }
function OldIsPro: Boolean;
var
  Name: String;
begin
  Result := OldValue('DisplayName', Name) and (Pos('SyncSamurai Pro', Name) = 1);
end;

{ "SyncSamurai v9.5" or "SyncSamurai Pro 1.0(Beta)": how the installed version is named in messages. }
function OldTitle(const OldVersion: String): String;
begin
  if OldIsPro then Result := 'SyncSamurai Pro ' + OldVersion else Result := 'SyncSamurai v' + OldVersion;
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
  IntroPage := CreateInputOptionPage(wpLicense, 'Who is this installation for?',
    'Choose who will use SyncSamurai Pro on this PC.',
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

  SettingsPage := CreateInputOptionPage(wpLicense, 'Your previous settings',
    'SyncSamurai Pro found jobs and settings from an earlier installation.',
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
    Extra := Extra + #13#10#13#10 + 'Tip: to keep SyncSamurai Pro one click away, start it, right-click its taskbar icon and choose "Pin to taskbar". ' +
             'Windows only lets you pin an app yourself. These steps are also in the Start menu (SyncSamurai Pro > How to pin SyncSamurai Pro to the taskbar) ' +
             'and in SyncSamurai Pro under Preferences > Settings > Pin App to Taskbar.';
    if Extra <> '' then
      WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + Extra;
  end;
end;

{ True in the elevated copy that "all users" starts: the disclaimer was already accepted in the first one. }
function Restarted: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if Uppercase(ParamStr(I)) = '/INTRODONE' then Result := True;
end;

{ The settings question only appears when an earlier installation left settings behind. }
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := ((PageID = SettingsPage.ID) and not DirExists(DataDirPath)) or
            ((PageID = IntroPage.ID) and not IntroWanted) or
            ((PageID = wpLicense) and Restarted);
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
    { Windows refuses Setup when it starts its own file (error 5, with or without administrator approval), so the
      elevated command shell starts it instead. }
    if ShellExec('runas', ExpandConstant('{cmd}'), '/c start "" "' + ExpandConstant('{srcexe}') + '" /ALLUSERS /INTRODONE',
      '', SW_HIDE, ewNoWait, Code) then
    begin
      Relaunching := True;
      PostMessage(WizardForm.Handle, $0010, 0, 0);   { WM_CLOSE: ends this Setup without a question }
    end
    else
    begin
      Log(Format('Restart for all users failed: %d', [Code]));
      SuppressibleMsgBox('Setup could not restart with administrator approval, so it cannot install for all users.' + #13#10 +
        'Windows says: ' + SysErrorMessage(Code) + ' (' + IntToStr(Code) + ')' + #13#10#13#10 +
        'Choose "Just for me", or try again.', mbInformation, MB_OK, IDOK);
    end;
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
