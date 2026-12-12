{ Keeping (or removing) the background service across updates and uninstalls. Included in the [Code] section; the including
  script defines the constants ServiceRoot, ServiceKey, ServiceExe and ServiceVerb.

  The service used to be removed by an [UninstallRun] entry with a Check. Setup evaluates such a Check while INSTALLING and
  records the result, so an uninstaller made while the service existed removed it on every later update, /KEEPSERVICE or not.
  Now the decision is made by the uninstaller itself, when it runs. }

const
  { The first version whose uninstaller can be trusted to keep the service (7.5). }
  FirstSafeUninstaller = 705;

function ServiceInstalled: Boolean;
begin
  Result := RegKeyExists(ServiceRoot, ServiceKey);
end;

function HasParam(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Name) = 0 then Result := True;
end;

{ "7.4" -> 704. Unknown versions count as old. }
function VersionNumber(Version: String): Integer;
var
  P, Major: Integer;
begin
  P := Pos('.', Version);
  if P = 0 then
  begin
    Result := StrToIntDef(Version, 0) * 100;
    Exit;
  end;
  Major := StrToIntDef(Copy(Version, 1, P - 1), 0);
  Delete(Version, 1, P);
  P := Pos('.', Version);
  if P > 0 then Version := Copy(Version, 1, P - 1);
  Result := Major * 100 + StrToIntDef(Version, 0);
end;

{ An older uninstaller would remove the service, so a version installed over it in the same folder is not uninstalled first. }
function MustUpdateInPlace(const OldVersion, OldDir, NewDir: String): Boolean;
begin
  Result := ServiceInstalled and (VersionNumber(OldVersion) < FirstSafeUninstaller) and
    (CompareText(RemoveBackslashUnlessRoot(OldDir), RemoveBackslashUnlessRoot(NewDir)) = 0);
end;

{ Throws away the old uninstaller and its list, which holds the "remove the service" step. Setup writes new ones.
  Call at ssInstall, before Setup opens that list to add to it. }
procedure DropOldUninstaller(const Dir: String);
var
  Rec: TFindRec;
begin
  if not FindFirst(AddBackslash(Dir) + 'unins???.*', Rec) then Exit;
  try
    repeat
      if DeleteFile(AddBackslash(Dir) + Rec.Name) then
        Log('Removed old uninstall file ' + Rec.Name)
      else
        Log('Could not remove old uninstall file ' + Rec.Name);
    until not FindNext(Rec);
  finally
    FindClose(Rec);
  end;
end;

{ Uninstalling for good (not as part of an update): remove the service too. Windows asks for permission. }
procedure RemoveServiceIfUninstalling;
var
  Code: Integer;
begin
  if HasParam('/KEEPSERVICE') or not ServiceInstalled then Exit;
  if not ShellExec(ServiceVerb, ExpandConstant('{app}\') + ServiceExe, 'uninstall', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Log('The service could not be removed.');
end;
