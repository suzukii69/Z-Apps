<#
  Builds everything that ships and lays it out in dist\SyncSamurai-Pro, one folder per version (older versions are kept):

    dist\SyncSamurai-Pro\v<ver>\
      SyncSamurai-Setup_v<ver>.exe                 the PC app installer (also installs the agents folder below)
      SyncSamurai Pro Device Backup Agents\
        README.txt
        Windows\  macOS\  Linux\  Android\  iOS\   one installable agent per kind of device

  The Android APK is built separately (Gradle must run from a terminal):  agents\android\tools\build.bat
  Usage: powershell -ExecutionPolicy Bypass -File tools\Build-Dist.ps1 [-SkipSetup] [-Agents win-x64,linux-x64,...]
#>
param(
    [switch]$SkipSetup,
    # Only for trying a build: without this, a missing Android APK stops the build.
    [switch]$AllowNoApk,
    # The developer's donation addresses: built into the app and installed with it.
    [string]$DonationFile = 'E:\Temp\Donation-Info\x-cdf.txt',
    [string[]]$Agents = @('win-x64', 'linux-x64', 'linux-arm64', 'osx-arm64', 'osx-x64')
)
$ErrorActionPreference = 'Stop'
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (-not (Test-Path -LiteralPath $DonationFile)) { throw "The donation address file wasn't found: $DonationFile" }

$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'stage'
$outRoot = Join-Path $dist 'SyncSamurai-Pro'
$agentsName = 'SyncSamurai Pro Device Backup Agents'
$props = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup
$number = [string]$props.Version
$releaseStage = [string]$props.ReleaseStage
# What people read ("1.0(Beta)") and what goes in file and folder names ("1.0-Beta").
$display = if ($releaseStage) { "$number($releaseStage)" } else { $number }
$version = if ($releaseStage) { "$number-$releaseStage" } else { $number }
Write-Host "SyncSamurai Pro $display"
# Every version keeps its own folder (setup + agents); older versions are never deleted.
$out = Join-Path $outRoot "v$version"
# A build made before versions had folders sits loose in dist\SyncSamurai-Pro: file it under its own version first.
if (Test-Path $outRoot) {
    Get-ChildItem $outRoot -File -Filter 'SyncSamurai-Setup_v*.exe' | ForEach-Object {
        $v = $_.BaseName -replace '^SyncSamurai-Setup_v', ''
        $d = Join-Path $outRoot "v$v"
        New-Item -ItemType Directory -Force -Path $d | Out-Null
        Move-Item $_.FullName $d -Force
    }
    $loose = Join-Path $outRoot 'SyncSamurai Pro Device Backup Agents'
    if (Test-Path $loose) {
        $one = Get-ChildItem $loose -Recurse -File | Where-Object { $_.Name -match '_v([0-9]+\.[0-9]+)\.' } | Select-Object -First 1
        if ($one -and ($one.Name -match '_v([0-9]+\.[0-9]+)\.')) {
            $d = Join-Path $outRoot ('v' + $Matches[1])
            New-Item -ItemType Directory -Force -Path $d | Out-Null
            if (-not (Test-Path (Join-Path $d 'SyncSamurai Pro Device Backup Agents'))) { Move-Item $loose $d }
        }
    }
}

function Step($m) { Write-Host "`n== $m" -ForegroundColor Cyan }
function Run([string]$exe, [string[]]$argList) {
    & $exe @argList
    if ($LASTEXITCODE -ne 0) { throw "$exe failed ($LASTEXITCODE): $($argList -join ' ')" }
}
function Fresh($dir) { if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }; New-Item -ItemType Directory -Force -Path $dir | Out-Null }

# Only build output folders are cleared (dist\stage and dist\SyncSamurai-Pro), never anything else.
Fresh $stage
Fresh $out

# ---------- desktop agents ----------
$agentsDir = Join-Path $stage $agentsName
New-Item -ItemType Directory -Force -Path $agentsDir | Out-Null
Copy-Item (Join-Path $root 'packaging\agents\README.txt') $agentsDir

$names = @{ 'win-x64' = 'Windows-x64'; 'linux-x64' = 'Linux-x64'; 'linux-arm64' = 'Linux-arm64'; 'osx-arm64' = 'macOS-AppleSilicon'; 'osx-x64' = 'macOS-Intel' }
foreach ($rid in $Agents) {
    Step "Agent $rid"
    $pub = Join-Path $stage "agent-$rid"
    Run dotnet @('publish', (Join-Path $root 'src\SyncSamurai.Agent\SyncSamurai.Agent.csproj'), '-c', 'Release', '-r', $rid, '--self-contained',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:PublishTrimmed=true', '-p:TrimMode=partial', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:DebugType=none', '-p:SatelliteResourceLanguages=en', '-o', $pub, '-v', 'q')
    $name = "SyncSamuraiPro-Agent-$($names[$rid])_v$version"
    $pkg = Join-Path $stage $name
    Fresh $pkg
    # The agent's window and tray icon: a separate program beside ssagent (not trimmed: the interface needs all of it).
    $appPub = Join-Path $stage "agentapp-$rid"
    Run dotnet @('publish', (Join-Path $root 'src\SyncSamurai.Agent.App\SyncSamurai.Agent.App.csproj'), '-c', 'Release', '-r', $rid, '--self-contained',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:DebugType=none', '-p:SatelliteResourceLanguages=en', '-o', $appPub, '-v', 'q')
    if ($rid -like 'win-*') {
        Copy-Item (Join-Path $pub 'ssagent.exe') $pkg
        Copy-Item (Join-Path $appPub 'ssagent-app.exe') (Join-Path $pkg 'SyncSamurai Pro Agent.exe')
        Copy-Item (Join-Path $root 'packaging\agents\windows\*') $pkg
        $dest = Join-Path $agentsDir 'Windows'
        New-Item -ItemType Directory -Force -Path $dest | Out-Null
        Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath (Join-Path $dest "$name.zip") -CompressionLevel Optimal
    }
    else {
        Copy-Item (Join-Path $pub 'ssagent') $pkg
        Copy-Item (Join-Path $appPub 'ssagent-app') $pkg
        $os = if ($rid -like 'osx-*') { 'macos' } else { 'linux' }
        Copy-Item (Join-Path $root "packaging\agents\$os\*.sh") $pkg
        # Shell scripts must keep Unix line endings.
        Get-ChildItem $pkg -Filter *.sh | ForEach-Object { $t = [IO.File]::ReadAllText($_.FullName).Replace("`r`n", "`n"); [IO.File]::WriteAllText($_.FullName, $t) }
        $dest = Join-Path $agentsDir $(if ($os -eq 'macos') { 'macOS' } else { 'Linux' })
        New-Item -ItemType Directory -Force -Path $dest | Out-Null
        Run tar @('-czf', (Join-Path $dest "$name.tar.gz"), '-C', $stage, $name)
    }
}

# ---------- phone agents ----------
Step 'Android'
$apk = Get-ChildItem (Join-Path $root "agents\android\dist\v$number") -Filter 'SyncSamuraiPro-Agent-Android_v*.apk' -ErrorAction SilentlyContinue | Select-Object -First 1
if ($apk) {
    New-Item -ItemType Directory -Force -Path (Join-Path $agentsDir 'Android') | Out-Null
    $apkName = "SyncSamuraiPro-Agent-Android_v$version.apk"
    Copy-Item $apk.FullName (Join-Path (Join-Path $agentsDir 'Android') $apkName)
    Write-Host "  $apkName"
} elseif ($AllowNoApk) { Write-Warning 'This build has no Android APK.' }
else { throw 'No Android APK for this version: run agents\android\tools\build.bat in a terminal, then this script again.' }

Step 'iOS (source)'
$ios = Join-Path $agentsDir 'iOS'
New-Item -ItemType Directory -Force -Path $ios | Out-Null
Compress-Archive -Path (Join-Path $root 'agents\ios\*') -DestinationPath (Join-Path $ios "SyncSamuraiPro-Agent-iOS-Source_v$version.zip") -CompressionLevel Optimal

# ---------- the PC app ----------
Step 'PC app, service and command line'
$app = Join-Path $stage 'app'
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', '-p:DebugType=none', '-p:SatelliteResourceLanguages=en', '-p:ValidateExecutableReferencesMatchSelfContained=false', '-o', $app, '-v', 'q')
Run dotnet (@('publish', (Join-Path $root 'src\SyncSamurai.App\SyncSamurai.App.csproj'), "-p:DonationFile=$DonationFile") + $common)
Run dotnet (@('publish', (Join-Path $root 'src\SyncSamurai.Cli\SyncSamurai.Cli.csproj')) + $common)
Run dotnet (@('publish', (Join-Path $root 'src\SyncSamurai.Service\SyncSamurai.Service.csproj')) + $common)
Copy-Item $agentsDir (Join-Path $app $agentsName) -Recurse
# Setup's helper (checks for a running SyncSamurai/job before an update and closes it). .NET Framework, so it runs anywhere.
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
Run $csc @('/nologo', '/target:exe', '/platform:x64', '/optimize+', "/out:$(Join-Path $app 'ssupdate.exe')",
    '/reference:System.ServiceProcess.dll', (Join-Path $root 'packaging\setup-helper\SetupHelper.cs'))

Copy-Item $agentsDir (Join-Path $out $agentsName) -Recurse
if (-not $SkipSetup) {
    Step 'Setup'
    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw 'Inno Setup (ISCC.exe) not found.' }
    Run $iscc @('/Q', "/DAppVersion=$display", "/DFileTag=$version", "/DStage=$app", "/DOutDir=$out", "/DDonationFile=$DonationFile", (Join-Path $root 'packaging\SyncSamurai.iss'))
}

Step 'Done'
# latest.json: what the app's "Check for updates" reads. Publish this file and the setup together (a web folder or a share).
$setupFile = Get-ChildItem $out -Filter 'SyncSamuraiPro-Setup_v*.exe' | Select-Object -First 1
if ($setupFile) {
    $notesFile = Join-Path $root 'packaging' | Join-Path -ChildPath 'release-notes.txt'
    [string[]]$notes = if (Test-Path $notesFile) { @(Get-Content $notesFile | Where-Object { $_.Trim() } | ForEach-Object { [string]$_ }) } else { @() }
    $manifest = [ordered]@{ version = [string]$display; file = $setupFile.Name; sha256 = (Get-FileHash $setupFile.FullName -Algorithm SHA256).Hash; notes = $notes }
    [IO.File]::WriteAllText((Join-Path $out 'latest.json'), ($manifest | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
}
Get-ChildItem $out -Recurse -File | ForEach-Object { '{0,10:N1} MB  {1}' -f ($_.Length / 1MB), $_.FullName.Substring($out.Length + 1) }
