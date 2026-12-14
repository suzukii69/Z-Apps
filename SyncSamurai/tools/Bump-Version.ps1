<#
  Moves SyncSamurai to its next version, everywhere at once:
    Directory.Build.props   (PC app, service, command line, Windows/macOS/Linux agents, setup file name)
    agents\android\version.txt
    agents\ios\project.yml  (MARKETING_VERSION, and the build number +1)

  Numbering rule (the user's): major.minor.patch. The patch runs 0 to 9, the minor 0 to 4:
    1.1.0, 1.1.1 ... 1.1.9, 1.2.0 ... 1.4.9, then 2.0.0, and so on.
  "(Beta)" comes from <ReleaseStage> in Directory.Build.props and is only removed when the user says the product is finished.
  Bump once for each new build that is handed out, so two copies never carry different builds under one number.

  Usage:  tools\Bump-Version.ps1          bump to the next version
          tools\Bump-Version.ps1 -Show    only show the current and next version
#>
param([switch]$Show)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$props = Join-Path $root 'Directory.Build.props'
$android = Join-Path $root 'agents\android\version.txt'
$ios = Join-Path $root 'agents\ios\project.yml'

$text = [IO.File]::ReadAllText($props)
$m = [regex]::Match($text, '<Version>(\d+)\.(\d+)(?:\.(\d+))?</Version>')
if (-not $m.Success) { throw "Directory.Build.props has no <Version>major.minor.patch</Version>." }
$major = [int]$m.Groups[1].Value; $minor = [int]$m.Groups[2].Value
$patch = if ($m.Groups[3].Success) { [int]$m.Groups[3].Value } else { -1 }   # -1: an old two-part number; next is .0
$current = if ($patch -lt 0) { "$major.$minor" } else { "$major.$minor.$patch" }
$next = if ($patch -lt 9) { "$major.$minor.$($patch + 1)" } elseif ($minor -lt 4) { "$major.$($minor + 1).0" } else { "$($major + 1).0.0" }

Write-Host "Current version: v$current"
Write-Host "Next version:    v$next"
if ($Show) { return }

[IO.File]::WriteAllText($props, $text.Remove($m.Index, $m.Length).Insert($m.Index, "<Version>$next</Version>"))
[IO.File]::WriteAllText($android, "$next`n")
$y = [IO.File]::ReadAllText($ios)
$y = [regex]::Replace($y, 'MARKETING_VERSION: "[^"]*"', "MARKETING_VERSION: `"$next`"")
$y = [regex]::Replace($y, 'CURRENT_PROJECT_VERSION: "(\d+)"', { param($x) "CURRENT_PROJECT_VERSION: `"$([int]$x.Groups[1].Value + 1)`"" })
[IO.File]::WriteAllText($ios, $y)
$stage = [regex]::Match($text, '<ReleaseStage>(.*?)</ReleaseStage>').Groups[1].Value
$api = Join-Path $root 'agents\ios\SyncSamuraiAgent\Api.swift'
$code = [IO.File]::ReadAllText($api)
[IO.File]::WriteAllText($api, [regex]::Replace($code, 'static let releaseStage = "[^"]*"', "static let releaseStage = `"$stage`""))
Write-Host "Now v$next in Directory.Build.props, the Android agent and the iOS agent. Rebuild with tools\Build-Dist.ps1 (and the APK first)."
