# Plays the user's chosen attention sound from the project's sound-FX folder.
# Usage: .\Play-Attention.ps1 [-Sound <file name in sound-FX>]
param([string]$Sound = 'ahooga.mp3')

$file = Join-Path (Split-Path $PSScriptRoot -Parent) "sound-FX\$Sound"
if (-not (Test-Path $file)) { throw "Sound not found: $file" }

Add-Type -AssemblyName PresentationCore
$player = New-Object System.Windows.Media.MediaPlayer
$player.Open([Uri]$file)
$sw = [Diagnostics.Stopwatch]::StartNew()
while (-not $player.NaturalDuration.HasTimeSpan -and $sw.Elapsed.TotalSeconds -lt 5) { Start-Sleep -Milliseconds 50 }
$player.Volume = 1.0
$player.Play()
$len = if ($player.NaturalDuration.HasTimeSpan) { $player.NaturalDuration.TimeSpan.TotalMilliseconds } else { 3000 }
Start-Sleep -Milliseconds ([int]$len + 200)
$player.Close()
