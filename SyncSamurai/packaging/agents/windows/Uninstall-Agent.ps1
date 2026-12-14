<#
  Removes the SyncSamurai Pro Device Backup Agent: this copy and any other copy found on this PC (an earlier or a second
  install). Every running agent is closed first, also one started from a downloaded folder (that folder is left alone).
  Backups already on the PC are never touched.
  What happens to the host information (the PC it backed up to, the folders chosen, the schedule, the pairing):
    -Settings keep     keep it, so a later reinstall continues where this one left off
    -Settings copy     save the jobs to Documents\SyncSamurai Agent Jobs (a later install can import them), then remove it
    -Settings remove   remove it without a copy
  -AllAccounts       also remove the settings of every account on this PC (administrator approval needed)
  Without -Settings the script asks. -Quiet asks nothing (default: keep).
#>
param([ValidateSet('', 'keep', 'copy', 'remove')][string]$Settings = '', [switch]$AllAccounts, [switch]$Quiet, [switch]$KeepSettings)
$ErrorActionPreference = 'Continue'
$dir = $PSScriptRoot.TrimEnd('\')
function Say($m) { if (-not $Quiet) { Write-Host $m } }
function IsAdmin { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
if ($KeepSettings) { $Settings = 'keep' }

$runKey = 'Software\Microsoft\Windows\CurrentVersion\Run'
$unKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\SyncSamuraiAgent'

# Every installed copy: this one, the ones Windows knows about, the usual folders, and where a running agent came from.
function Find-Copies {
    $c = @($dir)
    $c += (Get-ItemProperty "HKCU:\$unKey", "HKLM:\$unKey" -ErrorAction SilentlyContinue).InstallLocation
    $c += Join-Path $env:LOCALAPPDATA 'Programs\SyncSamurai Agent'
    $c += Join-Path $env:ProgramFiles 'SyncSamurai Agent'
    foreach ($h in 'HKCU', 'HKLM') {
        $v = (Get-ItemProperty "${h}:\$runKey" -ErrorAction SilentlyContinue).'SyncSamurai Agent'
        if ($v -match '^"(.+)\\SyncSamurai (Pro )?Agent\.exe"') { $c += $Matches[1] }
    }
    $c += Get-ScheduledTask -TaskPath '\SyncSamurai\' -ErrorAction SilentlyContinue |
        Where-Object { $_.TaskName -like 'SyncSamurai Agent startup*' } | ForEach-Object { Split-Path $_.Actions[0].Execute }
    $c += Get-Process ssagent, 'SyncSamurai Pro Agent', 'SyncSamurai Agent' -ErrorAction SilentlyContinue | Where-Object { $_.Path } | ForEach-Object { Split-Path $_.Path }
    # Only installed copies are removed. A downloaded and extracted package (it has Install.cmd) is the user's to keep.
    $c | Where-Object { $_ } | ForEach-Object { $_.TrimEnd('\') } | Sort-Object -Unique | Where-Object {
        (Test-Path (Join-Path $_ 'ssagent.exe')) -and (Test-Path (Join-Path $_ 'Uninstall-Agent.ps1')) -and -not (Test-Path (Join-Path $_ 'Install.cmd'))
    }
}
function InProgramFiles($p) { $p.StartsWith($env:ProgramFiles + '\', 'OrdinalIgnoreCase') -or $p.StartsWith(${env:ProgramFiles(x86)} + '\', 'OrdinalIgnoreCase') }

$copies = @(Find-Copies)
# Anything installed for all users needs administrator approval.
$machineWide = @($copies | Where-Object { InProgramFiles $_ }).Count -gt 0 -or (Test-Path "HKLM:\$unKey")

if ($Settings -eq '') {
    if ($Quiet) { $Settings = 'keep' }
    else {
        Write-Host ''
        Write-Host 'What should happen to the agent''s host information and settings (the PC it backs up to, the folders, the schedule)?'
        Write-Host '  [1] Keep them (recommended): a later reinstall continues where this one left off'
        Write-Host '  [2] Save my jobs to my Documents folder, then remove them'
        Write-Host '  [3] Remove them without a copy'
        $Settings = switch (Read-Host 'Choose 1, 2 or 3') { '2' { 'copy' } '3' { 'remove' } default { 'keep' } }
        if ($machineWide -and $Settings -ne 'keep') {
            $AllAccounts = (Read-Host 'Also remove the settings of every account on this PC? [y/N]') -match '^[yY]'
        }
    }
}

$configDir = if ($env:SSAGENT_HOME) { $env:SSAGENT_HOME } else { Join-Path $env:LOCALAPPDATA 'SyncSamurai Agent' }

# Start at boot, if it was set up, goes first (it needs administrator approval): without it nothing else is removed.
if (Test-Path (Join-Path $configDir 'boot-start')) {
    $b = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$(Join-Path $dir 'Boot-Start.ps1')`"", '-Mode', 'disable',
           '-User', "`"$env:USERDOMAIN\$env:USERNAME`"", '-ConfigDir', "`"$($configDir.TrimEnd('\'))`"", '-Quiet')
    $ok = try { (Start-Process powershell.exe -Verb RunAs -ArgumentList $b -Wait -PassThru).ExitCode -eq 0 } catch { $false }
    if (-not $ok) { Write-Warning 'Start at boot could not be removed (was the approval cancelled?): nothing was removed.'; exit 1 }
    Say 'Removed start at boot.'
}

# An all-users install can only be removed with administrator approval.
if ($machineWide -and -not (IsAdmin)) {
    if ($Settings -eq 'copy') {
        & (Join-Path $dir 'ssagent.exe') save-settings | ForEach-Object { Say $_ }   # the copy is made as the signed-in user
        $Settings = 'remove'
    }
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Settings', $Settings, '-Quiet')
    if ($AllAccounts) { $a += '-AllAccounts' }
    try { Start-Process powershell.exe -Verb RunAs -ArgumentList $a -Wait } catch { Write-Warning 'The administrator approval was cancelled: nothing was removed.'; exit 1 }
    return
}

# 1. A copy first: if it can't be made, nothing is removed.
if ($Settings -eq 'copy') {
    $out = & (Join-Path $dir 'ssagent.exe') save-settings
    if ($LASTEXITCODE -ne 0) { Write-Warning 'The copy could not be saved, so nothing was removed.'; exit 1 }
    Say ($out -join ' ')
    $Settings = 'remove'
}

# 2. Close and unload every agent and tray icon, whatever version and folder it runs from.
foreach ($c in $copies) { if ($c -ne $dir) { Say "Also found an agent in $c" } }
Get-Process ssagent, 'SyncSamurai Pro Agent', 'SyncSamurai Agent' -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_ | Stop-Process -Force -ErrorAction Stop; $_.WaitForExit(5000) | Out-Null }
    catch { Say "Could not close the agent with process id $($_.Id) (another account's?)." }
}

# 3. Start-up entries, shortcuts, the "Installed apps" entry.
Remove-ItemProperty -Path "HKCU:\$runKey" -Name 'SyncSamurai Agent' -ErrorAction SilentlyContinue
foreach ($p in [Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms')) {
    foreach ($name in 'SyncSamurai Pro', 'SyncSamurai') {
        $lnkDir = Join-Path $p $name
        Remove-Item (Join-Path $lnkDir 'SyncSamurai Pro - Sync Backup Agent.lnk'), (Join-Path $lnkDir 'SyncSamurai Pro Agent.lnk'), (Join-Path $lnkDir 'SyncSamurai Agent.lnk') -ErrorAction SilentlyContinue
        if ((Test-Path $lnkDir) -and -not (Get-ChildItem $lnkDir)) { Remove-Item $lnkDir -ErrorAction SilentlyContinue }
    }
}
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SyncSamuraiAgent' -Recurse -ErrorAction SilentlyContinue
if (IsAdmin) {
    # Start-at-boot entries of other accounts that run this copy.
    Get-ScheduledTask -TaskPath '\SyncSamurai\' -ErrorAction SilentlyContinue |
        Where-Object { $_.TaskName -like 'SyncSamurai Agent startup*' -and $copies -contains (Split-Path $_.Actions[0].Execute).TrimEnd('\') } |
        Unregister-ScheduledTask -Confirm:$false -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path "HKLM:\$runKey" -Name 'SyncSamurai Agent' -ErrorAction SilentlyContinue
    Remove-Item 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SyncSamuraiAgent' -Recurse -ErrorAction SilentlyContinue
}

# 4. The host information and settings.
if ($Settings -eq 'remove') {
    $cfg = $configDir
    if (Test-Path $cfg) { Remove-Item $cfg -Recurse -Force -ErrorAction SilentlyContinue; Say "Removed this account's host information and settings." }
    if ($AllAccounts -and (IsAdmin)) {
        Get-ChildItem (Split-Path $env:USERPROFILE -Parent) -Directory -ErrorAction SilentlyContinue | ForEach-Object {
            $c = Join-Path $_.FullName 'AppData\Local\SyncSamurai Agent'
            if (Test-Path $c) { Remove-Item $c -Recurse -Force -ErrorAction SilentlyContinue; Say "Removed the settings of $($_.Name)." }
        }
    }
} else { Say 'Kept the host information and settings.' }

# 5. The script can't delete its own folder while running; a short-lived cmd finishes the job.
foreach ($c in $copies) {
    Start-Process cmd.exe -ArgumentList "/c for /l %i in (1,1,15) do @if exist `"$c`" (timeout /t 2 /nobreak >nul & rmdir /s /q `"$c`")" -WindowStyle Hidden -WorkingDirectory $env:TEMP
}
Say 'SyncSamurai Pro - Sync Backup Agent removed.'
