{ The last step of a full uninstall (not an update): remove what is left and say what happened. Included in the [Code]
  section after service-keep.iss. It runs after the program files and the service are gone, so nothing writes to the
  folders while they are being removed. }

var
  { Set by the questions asked first thing in an uninstall; the folders are deleted afterwards, once the service has stopped.
    DeleteSettings means a complete uninstall: the whole data folder goes. }
  DeleteSettings: Boolean;
  SettingsCopy: String;
  DeleteJobs, DeleteLogs: Boolean;
  JobsCopy, LogsCopy: String;

function IsLink(const Attributes: Cardinal): Boolean;
begin
  Result := (Attributes and $400) <> 0;  { a junction or symbolic link: never followed }
end;

function HasFiles(const Dir: String): Boolean;
var
  Rec: TFindRec;
begin
  Result := False;
  if not FindFirst(Dir + '\*', Rec) then Exit;
  try
    repeat
      if (Rec.Name <> '.') and (Rec.Name <> '..') then
        if ((Rec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0) or IsLink(Rec.Attributes) then Result := True
        else if HasFiles(Dir + '\' + Rec.Name) then Result := True;
    until Result or not FindNext(Rec);
  finally
    FindClose(Rec);
  end;
end;

{ Removes a folder tree that holds no files. RemoveDir refuses anything that isn't empty, so a file is never lost. }
procedure RemoveEmptyFolders(const Dir: String);
var
  Rec: TFindRec;
begin
  if FindFirst(Dir + '\*', Rec) then
  try
    repeat
      if (Rec.Name <> '.') and (Rec.Name <> '..') and ((Rec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0)
         and not IsLink(Rec.Attributes) then
        RemoveEmptyFolders(Dir + '\' + Rec.Name);
    until not FindNext(Rec);
  finally
    FindClose(Rec);
  end;
  RemoveDir(Dir);
end;

{ Copies a folder (with everything in it) to a new place. True if it worked. }
function CopyFolder(const Src, Dest: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{cmd}'), '/C xcopy "' + Src + '" "' + Dest + '" /E /I /H /Y /Q', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

{ ---- The one choice screen of an uninstall: what to do with the jobs, the logs and everything else ----
  Each of jobs and logs has its own "remove" and "save a copy first" switches; ticking "save a copy" shows a box (with Browse)
  for where to put it. Nothing is ticked at first, which keeps everything. }
var
  DlgForm: TSetupForm;
  DlgData: String;
  JobsRemove, JobsSave, LogsRemove, LogsSave, AllRemove: TNewCheckBox;
  JobsEdit, LogsEdit: TNewEdit;
  JobsBrowse, LogsBrowse, DlgOk, DlgKeep: TNewButton;
  JobsHead, LogsHead, JobsNone, LogsNone, DlgNote: TNewStaticText;
  HaveJobs, HaveLogs: Boolean;

function NewText(const Caption: String; Left, Top, Width, Height: Integer; Bold: Boolean): TNewStaticText;
begin
  Result := TNewStaticText.Create(DlgForm);
  Result.Parent := DlgForm;
  Result.AutoSize := False;
  Result.WordWrap := True;
  Result.Caption := Caption;
  Result.SetBounds(ScaleX(Left), ScaleY(Top), ScaleX(Width), ScaleY(Height));
  if Bold then Result.Font.Style := [fsBold];
end;

function NewCheck(const Caption: String; Left, Width: Integer): TNewCheckBox;
begin
  Result := TNewCheckBox.Create(DlgForm);
  Result.Parent := DlgForm;
  Result.Caption := Caption;
  Result.Left := ScaleX(Left);
  Result.Width := ScaleX(Width);
  Result.Height := ScaleY(20);
end;

procedure PlaceRow(Edit: TNewEdit; Browse: TNewButton; Show: Boolean; var Y: Integer);
begin
  Edit.Visible := Show;
  Browse.Visible := Show;
  if Show then
  begin
    Edit.SetBounds(ScaleX(48), ScaleY(Y), ScaleX(350), ScaleY(23));
    Browse.SetBounds(ScaleX(404), ScaleY(Y - 1), ScaleX(88), ScaleY(25));
    Y := Y + 30;
  end;
end;

procedure PlaceSection(Head: TNewStaticText; None: TNewStaticText; Remove, Save: TNewCheckBox; Edit: TNewEdit; Browse: TNewButton; Have: Boolean; var Y: Integer);
begin
  Head.Top := ScaleY(Y);
  Y := Y + 22;
  None.Visible := not Have;
  if not Have then
  begin
    None.Top := ScaleY(Y);
    Y := Y + 22;
  end;
  Remove.Top := ScaleY(Y); Remove.Visible := Have; if Have then Y := Y + 24;
  Save.Top := ScaleY(Y);   Save.Visible := Have;   if Have then Y := Y + 24;
  PlaceRow(Edit, Browse, Have and Save.Checked, Y);
  Y := Y + 8;
end;

procedure Relayout;
var
  Y: Integer;
begin
  Y := 100;
  PlaceSection(JobsHead, JobsNone, JobsRemove, JobsSave, JobsEdit, JobsBrowse, HaveJobs, Y);
  PlaceSection(LogsHead, LogsNone, LogsRemove, LogsSave, LogsEdit, LogsBrowse, HaveLogs, Y);
  AllRemove.Top := ScaleY(Y); Y := Y + 24;
  DlgNote.Top := ScaleY(Y); Y := Y + 62;
  DlgOk.Top := ScaleY(Y);
  DlgKeep.Top := ScaleY(Y);
  DlgForm.ClientHeight := ScaleY(Y + 40);
end;

procedure DlgChanged(Sender: TObject);
begin
  if AllRemove.Checked then
  begin
    if HaveJobs then JobsRemove.Checked := True;
    if HaveLogs then LogsRemove.Checked := True;
  end;
  JobsRemove.Enabled := HaveJobs and not AllRemove.Checked;
  LogsRemove.Enabled := HaveLogs and not AllRemove.Checked;
  Relayout;
end;

procedure PickFolder(Edit: TNewEdit; const Prompt: String);
var
  Dir: String;
begin
  Dir := Edit.Text;
  if not DirExists(Dir) then Dir := ExpandConstant('{userdocs}');
  if BrowseForFolder(Prompt, Dir, True) then Edit.Text := Dir;
end;

procedure JobsBrowseClick(Sender: TObject);
begin
  PickFolder(JobsEdit, 'Choose a folder to save a copy of your jobs in');
end;

procedure LogsBrowseClick(Sender: TObject);
begin
  PickFolder(LogsEdit, 'Choose a folder to save a copy of your logs in');
end;

{ Saves one copy; False (after saying why) when it did not work, so the screen stays open. }
function SaveOneCopy(const Sub, What, Target: String; var Dest: String): Boolean;
begin
  Result := False;
  if Dest <> '' then begin Result := True; Exit; end;   { already saved on an earlier try }
  if not DirExists(Target) then
  begin
    MsgBox('The folder for the copy of your ' + What + ' was not found:' + #13#10 + Target + #13#10#13#10 + 'Choose a folder that exists.', mbInformation, MB_OK);
    Exit;
  end;
  Dest := RemoveBackslashUnlessRoot(Target) + '\SyncSamurai ' + What + ' ' + GetDateTimeString('yyyymmdd_hhnnss', #0, #0);
  if not CopyFolder(DlgData + '\' + Sub, Dest) then
  begin
    MsgBox('A copy of your ' + What + ' could not be saved in ' + Target + '. Nothing was removed.', mbInformation, MB_OK);
    Dest := '';
    Exit;
  end;
  Result := True;
end;

procedure DlgOkClick(Sender: TObject);
begin
  if HaveJobs and JobsSave.Checked then
    if not SaveOneCopy('jobs', 'jobs', Trim(JobsEdit.Text), JobsCopy) then Exit;
  if HaveLogs and LogsSave.Checked then
    if not SaveOneCopy('logs', 'logs', Trim(LogsEdit.Text), LogsCopy) then Exit;
  DeleteJobs := HaveJobs and JobsRemove.Checked;
  DeleteLogs := HaveLogs and LogsRemove.Checked;
  DeleteSettings := AllRemove.Checked;
  DlgForm.Close;
end;

{ Shows the screen. Closing it, or "Keep everything", leaves every folder alone. }
procedure AskDataChoices(const DataDir: String);
begin
  DlgData := DataDir;
  HaveJobs := HasFiles(DataDir + '\jobs');
  HaveLogs := HasFiles(DataDir + '\logs');
  DlgForm := CreateCustomForm(ScaleX(520), ScaleY(500), False, True);
  try
    DlgForm.Caption := 'SyncSamurai Pro Uninstall';
    DlgForm.Position := poScreenCenter;
    NewText('What should happen to your jobs and logs?', 16, 14, 488, 22, True).Font.Size := 11;
    NewText('Your jobs, logs, settings and paired devices are kept in ' + DataDir + '. Nothing is removed unless you tick it here. ' +
            'Copies saved to a folder of your own are never touched.', 16, 40, 488, 52, False);
    JobsHead := NewText('Jobs', 16, 0, 488, 18, True);
    JobsNone := NewText('You have no saved jobs.', 32, 0, 460, 18, False);
    JobsRemove := NewCheck('Remove my jobs from this computer', 32, 460);
    JobsSave := NewCheck('Save a copy of my jobs first', 32, 460);
    JobsEdit := TNewEdit.Create(DlgForm); JobsEdit.Parent := DlgForm; JobsEdit.Text := ExpandConstant('{userdocs}');
    JobsBrowse := TNewButton.Create(DlgForm); JobsBrowse.Parent := DlgForm; JobsBrowse.Caption := 'Browse…'; JobsBrowse.OnClick := @JobsBrowseClick;
    LogsHead := NewText('Logs', 16, 0, 488, 18, True);
    LogsNone := NewText('You have no saved logs.', 32, 0, 460, 18, False);
    LogsRemove := NewCheck('Remove my logs from this computer', 32, 460);
    LogsSave := NewCheck('Save a copy of my logs first', 32, 460);
    LogsEdit := TNewEdit.Create(DlgForm); LogsEdit.Parent := DlgForm; LogsEdit.Text := ExpandConstant('{userdocs}');
    LogsBrowse := TNewButton.Create(DlgForm); LogsBrowse.Parent := DlgForm; LogsBrowse.Caption := 'Browse…'; LogsBrowse.OnClick := @LogsBrowseClick;
    AllRemove := NewCheck('Complete uninstall: also remove all other SyncSamurai Pro data', 16, 488);
    AllRemove.Height := ScaleY(20);
    DlgNote := NewText('Your own files are never deleted: not the folders your jobs sync, not their backups and saved versions ' +
                       '(the "_ssync" folders), and not the "SyncSamurai Device Backups" folder.', 16, 0, 488, 50, False);
    DlgOk := TNewButton.Create(DlgForm); DlgOk.Parent := DlgForm; DlgOk.Caption := 'Continue';
    DlgOk.SetBounds(ScaleX(300), 0, ScaleX(96), ScaleY(26)); DlgOk.Default := True; DlgOk.OnClick := @DlgOkClick;
    DlgKeep := TNewButton.Create(DlgForm); DlgKeep.Parent := DlgForm; DlgKeep.Caption := 'Keep everything';
    DlgKeep.SetBounds(ScaleX(402), 0, ScaleX(104), ScaleY(26)); DlgKeep.ModalResult := mrCancel;
    JobsSave.OnClick := @DlgChanged; LogsSave.OnClick := @DlgChanged; AllRemove.OnClick := @DlgChanged;
    JobsRemove.OnClick := @DlgChanged; LogsRemove.OnClick := @DlgChanged;
    DlgChanged(nil);
    DlgForm.ShowModal;
  finally
    DlgForm.Free;
  end;
end;

function Line(const What, State: String): String;
begin
  Result := What + ': ' + State + #13#10;
end;

{ AppDir is the program folder, DataDir holds jobs, settings and logs, BackupsDir is where phones and other devices back up. }
function FinishRemoval(const AppDir, DataDir, BackupsDir: String): String;
var
  HadData, HadBackups, HadJobs, HadLogs: Boolean;
begin
  HadData := DirExists(DataDir);
  HadBackups := DirExists(BackupsDir);
  HadJobs := HasFiles(DataDir + '\jobs');
  HadLogs := HasFiles(DataDir + '\logs');

  { Only the folders SyncSamurai Pro made, then the program folder itself if nothing is left in it. }
  RemoveEmptyFolders(AppDir + '\Sounds');
  RemoveEmptyFolders(AppDir + '\SyncSamurai Pro Device Backup Agents');
  RemoveDir(AppDir);
  if DeleteJobs then DelTree(DataDir + '\jobs', True, True, True);
  if DeleteLogs then DelTree(DataDir + '\logs', True, True, True);
  if DeleteSettings then DelTree(DataDir, True, True, True);
  if HadBackups and not HasFiles(BackupsDir) then RemoveEmptyFolders(BackupsDir);

  if DirExists(AppDir) then
    Result := Line('Program folder', 'NOT removed, it still holds files: ' + AppDir)
  else
    Result := Line('Program folder', 'removed');

  if ServiceInstalled then
    Result := Result + Line('Background service', 'NOT removed (permission was not given)')
  else
    Result := Result + Line('Background service', 'removed or never set up');

  { Jobs, then logs, then everything else in the data folder. }
  if not HadJobs then Result := Result + Line('Your jobs', 'there were none')
  else if HasFiles(DataDir + '\jobs') then
  begin
    if DeleteJobs or DeleteSettings then Result := Result + Line('Your jobs', 'some could NOT be removed: ' + DataDir + '\jobs')
    else if JobsCopy <> '' then Result := Result + Line('Your jobs', 'kept in the same folder: ' + DataDir + '\jobs' + ' (a copy is also saved in ' + JobsCopy + ')')
    else Result := Result + Line('Your jobs', 'skipped, kept in the same folder: ' + DataDir + '\jobs');
  end
  else if JobsCopy <> '' then Result := Result + Line('Your jobs', 'removed, a copy is saved in ' + JobsCopy)
  else Result := Result + Line('Your jobs', 'removed');

  if not HadLogs then Result := Result + Line('Your logs', 'there were none')
  else if HasFiles(DataDir + '\logs') then
  begin
    if DeleteLogs or DeleteSettings then Result := Result + Line('Your logs', 'some could NOT be removed: ' + DataDir + '\logs')
    else if LogsCopy <> '' then Result := Result + Line('Your logs', 'kept in the same folder: ' + DataDir + '\logs' + ' (a copy is also saved in ' + LogsCopy + ')')
    else Result := Result + Line('Your logs', 'skipped, kept in the same folder: ' + DataDir + '\logs');
  end
  else if LogsCopy <> '' then Result := Result + Line('Your logs', 'removed, a copy is saved in ' + LogsCopy)
  else Result := Result + Line('Your logs', 'removed');

  if DirExists(DataDir) then
  begin
    if DeleteSettings then
      Result := Result + Line('Settings and other data (complete uninstall)', 'some could NOT be removed: ' + DataDir)
    else
      Result := Result + Line('Settings and other data', 'kept, as you chose: ' + DataDir);
  end
  else if HadData then
    Result := Result + Line('Settings and other data', 'removed (complete uninstall)')
  else
    Result := Result + Line('Settings and other data', 'there were none');
  if SettingsCopy <> '' then
    Result := Result + Line('Copy of your settings', SettingsCopy);

  if DirExists(BackupsDir) then
    Result := Result + Line('Device backups', 'kept, because they hold your files: ' + BackupsDir)
  else if HadBackups then
    Result := Result + Line('Empty device backups folder', 'removed');
end;
