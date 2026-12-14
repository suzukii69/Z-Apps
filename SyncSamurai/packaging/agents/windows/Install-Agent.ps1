<#
  Installs the SyncSamurai Pro Device Backup Agent on Windows, for the account you are using or for all users:
    - copies the agent (and its tray icon program) to %LOCALAPPDATA%\Programs\SyncSamurai Agent, or to
      C:\Program Files\SyncSamurai Agent for all users (Windows asks for administrator approval)
    - chooses when it starts by itself: when you sign in, when anyone signs in (all users), when Windows starts even
      before anyone signs in (unattended backups), or never
    - offers to save the jobs of an earlier installation, to start fresh, or to import saved jobs
    - adds a Start Menu shortcut and an "Installed apps" entry (with the uninstaller)
    - opens the agent so you can pair it with your SyncSamurai Pro PC
  The agent runs in the system tray; when it starts at sign-in it shows a tip bubble that goes away within 10 seconds.
  Only one copy of the agent (and one tray icon) ever runs per account.
  Options for scripted installs: -AllUsers  -Startup off|signin|allusers|boot  -Jobs keep|fresh|import
                                 -InstallDir <folder>  -NoShortcut  -NoLaunch  -Quiet
#>
param(
    [string]$InstallDir = '',
    [switch]$AllUsers,
    [ValidateSet('', 'off', 'signin', 'allusers', 'boot')][string]$Startup = '',
    [ValidateSet('', 'keep', 'fresh', 'import')][string]$Jobs = '',
    [switch]$NoStartup, [switch]$NoShortcut, [switch]$NoLaunch, [switch]$Quiet
)
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
function Say($m) { if (-not $Quiet) { Write-Host $m } }
function IsAdmin { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }

foreach ($f in 'ssagent.exe', 'SyncSamurai Pro Agent.exe') {
    if (-not (Test-Path (Join-Path $src $f))) { throw "Missing '$f' next to this script. Run the installer from the extracted agent folder." }
}

$configDir = if ($env:SSAGENT_HOME) { $env:SSAGENT_HOME } else { Join-Path $env:LOCALAPPDATA 'SyncSamurai Agent' }
$bootNow = Test-Path (Join-Path $configDir 'boot-start')

# Starting at boot: a scheduled task for this account, set up with administrator approval (see Boot-Start.ps1).
function Set-BootStart($dir, $mode) {
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$(Join-Path $dir 'Boot-Start.ps1')`"", '-Mode', $mode,
           '-User', "`"$env:USERDOMAIN\$env:USERNAME`"", '-ConfigDir', "`"$($configDir.TrimEnd('\'))`"")
    try { return (Start-Process powershell.exe -Verb RunAs -ArgumentList $a -Wait -PassThru).ExitCode -eq 0 } catch { return $false }
}

# ---- questions (only when nothing was said on the command line) ----
if (-not $Quiet -and -not $PSBoundParameters.ContainsKey('AllUsers') -and $Startup -eq '' -and -not $NoStartup) {
    Write-Host ''
    Write-Host 'Install SyncSamurai Pro - Sync Backup Agent for:'
    Write-Host '  [1] only the account I am using now (no administrator approval needed)  <- default'
    Write-Host '  [2] all users of this PC (Windows asks for administrator approval)'
    if ((Read-Host 'Choose 1 or 2') -eq '2') { $AllUsers = $true }
    Write-Host ''
    Write-Host 'Start the agent automatically:'
    Write-Host '  [1] when I sign in to Windows  <- default'
    if ($AllUsers) { Write-Host '  [2] when anyone signs in to Windows' }
    Write-Host '  [3] never (I will start it myself)'
    Write-Host '  [4] when Windows starts, even before anyone signs in, for unattended backups'
    Write-Host '      (asks for administrator approval, then your Windows password)'
    if ($bootNow) { Write-Host '  (it is set to [4] now; press Enter to leave it like that)' }
    $c = Read-Host 'Choose'
    $Startup = switch ($c) { '1' { 'signin' } '2' { if ($AllUsers) { 'allusers' } else { 'signin' } } '3' { 'off' } '4' { 'boot' } default { if ($bootNow) { 'boot' } else { 'signin' } } }
}
if ($NoStartup) { $Startup = 'off' }
if ($Startup -eq '') { $Startup = if ($bootNow) { 'boot' } else { 'signin' } }
if ($Startup -eq 'allusers' -and -not $AllUsers) { $AllUsers = $true }

# ---- the jobs of an earlier installation (as the signed-in user, before anything is replaced) ----
$agent = Join-Path $src 'ssagent.exe'
$ask = -not $Quiet
if ($ask -or $Jobs) {
    $count = 0
    [void][int]::TryParse(("$(& $agent jobs count)").Trim(), [ref]$count)
    if ($count -gt 0) {
        if (-not $Jobs) {
            Write-Host ''
            Write-Host "Your jobs from the earlier installation were found ($count folder(s) to back up)."
            Write-Host '  [1] keep using them  <- default'
            Write-Host '  [2] start fresh (a copy is saved; you can import it later in its Settings)'
            if ((Read-Host 'Choose 1 or 2') -eq '2') { $Jobs = 'fresh' }
            elseif ((Read-Host 'Save a copy of them before installing? [Y/n]') -notmatch '^[nN]') { & $agent jobs save | ForEach-Object { Say $_ } }
        }
        if ($Jobs -eq 'fresh') { & $agent jobs fresh | ForEach-Object { Say $_ } }
    }
    else {
        $saved = @(& $agent jobs list)
        if ($saved.Count -and $saved[0] -notlike 'No saved jobs*') {
            if (-not $Jobs -and $ask) {
                Write-Host ''
                Write-Host 'Saved jobs from an earlier installation were found. The newest:'
                $saved | Select-Object -First 2 | ForEach-Object { Write-Host "  $_" }
                if ((Read-Host 'Import them into this installation? [Y/n]') -notmatch '^[nN]') { $Jobs = 'import' }
            }
            if ($Jobs -eq 'import') { & $agent jobs import | ForEach-Object { Say $_ } }
        }
    }
}

# ---- all users: needs administrator approval; do the installing elevated, then start the agent as the normal user ----
if ($AllUsers -and -not (IsAdmin)) {
    Say 'Windows will ask for administrator approval to install for all users...'
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-AllUsers', '-Startup', $(if ($Startup -eq 'boot') { 'off' } else { $Startup }), '-NoLaunch', '-Quiet')
    if ($NoShortcut) { $a += '-NoShortcut' }
    if ($InstallDir) { $a += @('-InstallDir', "`"$InstallDir`"") }
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $a -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw 'The installation for all users did not finish (was the approval cancelled?).' }
    $target = if ($InstallDir) { $InstallDir } else { Join-Path $env:ProgramFiles 'SyncSamurai Agent' }
    Say "Installed for all users in $target"
    if ($Startup -eq 'boot') {
        Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'SyncSamurai Agent' -Value "`"$(Join-Path $target 'SyncSamurai Pro Agent.exe')`" --background"
        if (-not (Set-BootStart $target 'enable')) { Write-Warning 'Start at boot was not set up; the agent starts when you sign in.' }
    }
    if (-not $NoLaunch) { Start-Process -FilePath (Join-Path $target 'SyncSamurai Pro Agent.exe') -WorkingDirectory $target }
    return
}

if (-not $InstallDir) {
    $InstallDir = if ($AllUsers) { Join-Path $env:ProgramFiles 'SyncSamurai Agent' } else { Join-Path $env:LOCALAPPDATA 'Programs\SyncSamurai Agent' }
}
$target = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')

# Close every agent (and tray icon) that is running, an earlier version from another folder included: only one may run,
# and files being replaced must not be in use. Settings are kept.
Get-Process ssagent, 'SyncSamurai Pro Agent', 'SyncSamurai Agent' -ErrorAction SilentlyContinue | ForEach-Object {
    Say "Stopping the running agent (pid $($_.Id))..."
    try { $_ | Stop-Process -Force; $_.WaitForExit(5000) | Out-Null } catch { Say 'It could not be closed (another account''s?).' }
}

$previous = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SyncSamuraiAgent', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SyncSamuraiAgent' -ErrorAction SilentlyContinue | Select-Object -First 1).InstallLocation
if ($bootNow -and $Startup -ne 'boot' -and -not ((IsAdmin) -and $AllUsers)) {
    if (-not (Set-BootStart $src 'disable')) { Write-Warning 'The old start-at-boot entry was not removed.' }
}

New-Item -ItemType Directory -Force -Path $target | Out-Null
Get-ChildItem $src -File | Where-Object { $_.Name -ne 'Install.cmd' } | ForEach-Object { Copy-Item $_.FullName -Destination $target -Force }
Say "Installed to $target"
# The tray program was renamed with the app; drop the one an earlier version left behind.
Remove-Item (Join-Path $target 'SyncSamurai Agent.exe') -Force -ErrorAction SilentlyContinue

$launcher = Join-Path $target 'SyncSamurai Pro Agent.exe'
$runKey = 'Software\Microsoft\Windows\CurrentVersion\Run'
$runCmd = "`"$launcher`" --background"
# Clear old start-up entries, then set the chosen one.
Remove-ItemProperty -Path "HKCU:\$runKey" -Name 'SyncSamurai Agent' -ErrorAction SilentlyContinue
if (IsAdmin) { Remove-ItemProperty -Path "HKLM:\$runKey" -Name 'SyncSamurai Agent' -ErrorAction SilentlyContinue }
switch ($Startup) {
    'signin'   { Set-ItemProperty -Path "HKCU:\$runKey" -Name 'SyncSamurai Agent' -Value $runCmd; Say 'Starts automatically when you sign in (with a tray icon and a short tip bubble).' }
    'boot'     {
        Set-ItemProperty -Path "HKCU:\$runKey" -Name 'SyncSamurai Agent' -Value $runCmd
        $same = $bootNow -and $previous -eq $target
        if ($same -or (Set-BootStart $target 'enable')) { Say 'Starts with Windows, even before anyone signs in.' }
        else { Write-Warning 'Start at boot was not set up; the agent starts when you sign in. You can try again in its Settings.' }
    }
    'allusers' { Set-ItemProperty -Path "HKLM:\$runKey" -Name 'SyncSamurai Agent' -Value $runCmd; Say 'Starts automatically when anyone signs in (with a tray icon and a short tip bubble).' }
    default    { Say 'Does not start automatically: use the Start Menu shortcut. (Change this any time in the agent''s Settings.)' }
}

if (-not $NoShortcut) {
    $programs = [Environment]::GetFolderPath($(if ($AllUsers) { 'CommonPrograms' } else { 'Programs' }))
    # Shortcuts made under the old name are replaced.
    $oldDir = Join-Path $programs 'SyncSamurai'
    Remove-Item (Join-Path $oldDir 'SyncSamurai Agent.lnk') -ErrorAction SilentlyContinue
    if ((Test-Path $oldDir) -and -not (Get-ChildItem $oldDir)) { Remove-Item $oldDir -ErrorAction SilentlyContinue }
    $lnkDir = Join-Path $programs 'SyncSamurai Pro'
    New-Item -ItemType Directory -Force -Path $lnkDir | Out-Null
    $sh = New-Object -ComObject WScript.Shell
    Remove-Item (Join-Path $lnkDir 'SyncSamurai Pro Agent.lnk') -ErrorAction SilentlyContinue   # the shortcut's earlier name
    $lnk = $sh.CreateShortcut((Join-Path $lnkDir 'SyncSamurai Pro - Sync Backup Agent.lnk'))
    $lnk.TargetPath = $launcher
    $lnk.WorkingDirectory = $target
    $lnk.Description = 'SyncSamurai Pro - Sync Backup Agent'
    $lnk.IconLocation = "$(Join-Path $target 'ssagent.exe'),0"
    $lnk.Save()
}

# "Installed apps" entry: per user, or for every user.
$version = (Get-Item (Join-Path $target 'ssagent.exe')).VersionInfo.ProductVersion
if (-not $version) { $version = '1.0' }
$hive = if ($AllUsers) { 'HKLM' } else { 'HKCU' }
$un = "${hive}:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SyncSamuraiAgent"
New-Item -Path $un -Force | Out-Null
$unCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $target 'Uninstall-Agent.ps1')`""
@{
    DisplayName = 'SyncSamurai Pro - Sync Backup Agent'; DisplayVersion = ($version -split '\+')[0]; Publisher = 'SyncSamurai Pro'
    InstallLocation = $target; DisplayIcon = $launcher; UninstallString = $unCmd; QuietUninstallString = "$unCmd -Settings keep -Quiet"
}.GetEnumerator() | ForEach-Object { Set-ItemProperty -Path $un -Name $_.Key -Value $_.Value }
Set-ItemProperty -Path $un -Name NoModify -Value 1 -Type DWord
Set-ItemProperty -Path $un -Name NoRepair -Value 1 -Type DWord

if (-not $NoLaunch) {
    Start-Process -FilePath $launcher -WorkingDirectory $target
    Say 'Opening the agent: pair it with your SyncSamurai Pro PC there. Its icon stays in the system tray.'
}
Say "Command line: `"$(Join-Path $target 'ssagent.exe')`" help"
