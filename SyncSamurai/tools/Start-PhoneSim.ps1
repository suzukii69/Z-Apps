<#
.SYNOPSIS
  Starts a phone simulator (Android emulator) for testing the Android agent, waits until it has booted and installs the
  newest agent APK from agents\android\dist.
.DESCRIPTION
  Simulators created for SyncSamurai:
    S23U   SyncSamurai_S23U   Android 17, 1440x3088 at 500 dpi  (like the Samsung Galaxy S23 Ultra)
    S25U   SyncSamurai_S25U   Android 17, 1440x3120 at 505 dpi  (like the Samsung Galaxy S25 Ultra)
    LGV20  SyncSamurai_LGV20  Android 8.0, 1440x2720 at 640 dpi (like the LG V20 H990DS: the oldest Android the agent supports)
  Each simulator gets its own adb port (emulator-5570 / 5572 / 5574), so it never mixes with a real phone on USB.
  A simulator reaches the PC's loopback receiver as 10.0.2.2 (e.g. 10.0.2.2:47392), no adb reverse needed.
.EXAMPLE
  .\tools\Start-PhoneSim.ps1 -Device S23U
  .\tools\Start-PhoneSim.ps1 -Device S25U -Window      # with a visible window
  .\tools\Start-PhoneSim.ps1 -Device S23U -Stop        # shut it down
#>
param(
    [ValidateSet('S23U', 'S25U', 'LGV20')][string]$Device = 'S23U',
    [switch]$Window,
    [switch]$NoInstall,
    [switch]$Stop
)
$ErrorActionPreference = 'Stop'
$base = Split-Path $PSScriptRoot -Parent
$sdk  = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
$adb  = Join-Path $sdk 'platform-tools\adb.exe'
$port = @{ S23U = 5570; S25U = 5572; LGV20 = 5574 }[$Device]
$ser  = "emulator-$port"
$avd  = "SyncSamurai_$Device"

if ($Stop) { & $adb -s $ser emu kill; return }
if (-not (Test-Path (Join-Path $env:USERPROFILE ".android\avd\$avd.avd"))) { throw "The $avd simulator doesn't exist on this PC." }

$running = (& $adb devices) -match "^$ser\s+device"
if (-not $running) {
    $args2 = @('-avd', $avd, '-no-audio', '-no-snapshot-save', '-gpu', 'swiftshader_indirect', '-port', $port)
    if (-not $Window) { $args2 += '-no-window' }
    Start-Process (Join-Path $sdk 'emulator\emulator.exe') -ArgumentList $args2 -WindowStyle Hidden | Out-Null
}
Write-Host "Waiting for $avd to boot..."
for ($i = 0; $i -lt 90; $i++) {
    Start-Sleep 5
    if ("$(& $adb -s $ser shell getprop sys.boot_completed 2>$null)".Trim() -eq '1') { break }
    if ($i -eq 89) { throw "$avd didn't finish booting in 7 minutes." }
}
Write-Host "$avd is ready as $ser"
if (-not $NoInstall) {
    $apk = Get-ChildItem (Join-Path $base 'agents\android\dist') -Filter 'SyncSamuraiPro-Agent-Android_v*.apk' |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($apk) { & $adb -s $ser install -r $apk.FullName; Write-Host "Installed $($apk.Name)" }
}
