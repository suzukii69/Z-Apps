{ The opening animation and the timer calls it and the scrolling message use. }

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
