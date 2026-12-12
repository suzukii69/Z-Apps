<#
  Developer tool: reports which libraries and build tools used to create SyncSamurai have newer versions or known
  security problems. It only reports; nothing is changed. Run it before each new build:
    powershell -ExecutionPolicy Bypass -File tools\Check-Updates.ps1
  The shipped app and agents bundle their own copies of .NET and every library, so users never need to update those
  separately: they get fixes when a new setup is built from updated libraries.
#>
$root = Split-Path $PSScriptRoot -Parent
$sln = Join-Path $root 'SyncSamurai.sln'

Write-Host "== .NET SDK and runtime" -ForegroundColor Cyan
dotnet --list-sdks
Write-Host "  .NET 8 left Microsoft support in November 2026: plan the move to the current LTS (.NET 10) and rebuild."

Write-Host "`n== NuGet libraries with newer versions (Resolved -> Latest)" -ForegroundColor Cyan
dotnet list $sln package --outdated | Where-Object { $_ -match '^\s+>|Project' }

Write-Host "`n== NuGet libraries with known vulnerabilities" -ForegroundColor Cyan
$v = dotnet list $sln package --vulnerable --include-transitive | Where-Object { $_ -match '^\s+>' }
if ($v) { $v; Write-Host "  Update these before the next release." -ForegroundColor Yellow } else { Write-Host "  none found" }

Write-Host "`n== Inno Setup (installer builder)" -ForegroundColor Cyan
foreach ($p in "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") {
    if (Test-Path $p) { "  $p  version $((Get-Item $p).VersionInfo.ProductVersion)"; break }
}
Write-Host "  Latest: https://jrsoftware.org/isdl.php"

Write-Host "`n== Android agent build tools" -ForegroundColor Cyan
$gw = Join-Path $root 'agents\android\gradle\wrapper\gradle-wrapper.properties'
if (Test-Path $gw) { Select-String -Path $gw -Pattern 'distributionUrl' | ForEach-Object { "  " + $_.Line.Trim() } }
$gr = Join-Path $root 'agents\android\build.gradle.kts'
if (Test-Path $gr) { Select-String -Path $gr, (Join-Path $root 'agents\android\app\build.gradle.kts') -Pattern 'version|plugins|id\(' -ErrorAction SilentlyContinue | ForEach-Object { "  " + $_.Line.Trim() } | Select-Object -First 8 }
Write-Host "  Latest Gradle / Android Gradle Plugin: https://developer.android.com/build/releases/gradle-plugin"
Write-Host "`nDone. After updating anything, run the tests (dotnet test) and rebuild with tools\Build-Dist.ps1."
