<#
.SYNOPSIS
  End-to-end test of SyncSamurai against a real target (NAS share, USB drive, ...).

.DESCRIPTION
  Builds a local test set full of edge cases under Temp_Test\net_test\, then syncs it
  two-way with a NEW subfolder "run_<stamp>" inside -TargetRoot and checks every result.
  Nothing outside that new subfolder is touched. Deletions on the target are only ever
  done by SyncSamurai itself, except when -TargetSideDeletes is given (then the script
  also deletes one file on the target directly, to test a deletion flowing back).

.EXAMPLE
  .\Test-Target.ps1 -TargetRoot \\NAS\share\Temp_Sync -Label nas -TargetSideDeletes
  .\Test-Target.ps1 -TargetRoot D:\Temp_Sync_USB -Label usb
#>
param(
    [Parameter(Mandatory)][string]$TargetRoot,
    [Parameter(Mandatory)][string]$Label,
    [int]$BigMB = 200,
    [switch]$TargetSideDeletes
)
$ErrorActionPreference = 'Stop'
$base  = Split-Path $PSScriptRoot -Parent
$ssync = Join-Path $base 'src\SyncSamurai.Cli\bin\Debug\net8.0\ssync.exe'
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$work  = Join-Path $base "Temp_Test\net_test\${Label}_$stamp"
$src   = Join-Path $work 'src'
$dd    = Join-Path $work '_appdata'
$dst   = Join-Path $TargetRoot "run_$stamp"
$results = New-Object System.Collections.Generic.List[object]

function Get-LongPath([string]$path) { if ($path.StartsWith('\\')) { return '\\?\UNC\' + $path.Substring(2) }; return '\\?\' + $path }
function Put([string]$path, [byte[]]$bytes) {
    [IO.Directory]::CreateDirectory((Get-LongPath ([IO.Path]::GetDirectoryName($path)))) | Out-Null
    [IO.File]::WriteAllBytes((Get-LongPath $path), $bytes)
}
function Txt([string]$path, [string]$text) { Put $path ([Text.Encoding]::UTF8.GetBytes($text)) }
function ReadTxt([string]$path) { [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Get-LongPath $path))) }
$rng = New-Object System.Random 42
function RandBytes([int]$n) { $b = New-Object byte[] $n; $rng.NextBytes($b); ,$b }

function Ss { $ErrorActionPreference = 'Continue'; $out = & $ssync --data-dir $dd @args 2>&1 | ForEach-Object { "$_" } | Out-String; [pscustomobject]@{ Code = $LASTEXITCODE; Out = $out } }
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    $results.Add([pscustomobject]@{ Step = $name; Result = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = $detail })
    Write-Host ("[{0}] {1} {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail) -ForegroundColor $(if ($ok) { 'Green' } else { 'Red' })
}
# robocopy /L lists every difference (size or time) both ways; no output lines = identical trees.
function TreeDiff {
    $o = robocopy $src $dst /L /MIR /XD _ssync /NJH /NJS /NDL /NP /FP /R:0 /W:0 2>&1 | Where-Object { $_.Trim() }
    $o2 = robocopy $dst $src /L /E /XD _ssync /XO /NJH /NJS /NDL /NP /FP /R:0 /W:0 2>&1 | Where-Object { $_.Trim() }
    @($o) + @($o2) | Where-Object { $_ } | Select-Object -Unique
}
function SyncOk([string]$name) {
    $r = Ss sync T --quiet
    $sum = ($r.Out -split "`n" | Where-Object { $_ -match '^(Done|STOPPED|Everything|  ERROR|  SAFETY)' }) -join ' | '
    Check "$name - sync exit 0" ($r.Code -eq 0) $sum.Trim()
    $r
}

Write-Host "Work folder : $work"
Write-Host "Target      : $dst"

# ---------- 1. Test data ----------
$sw = [Diagnostics.Stopwatch]::StartNew()
for ($d = 1; $d -le 20; $d++) { for ($f = 1; $f -le 15; $f++) { Put "$src\Docs\Folder$d\file$f.bin" (RandBytes ($rng.Next(1024, 65536))) } }
for ($f = 1; $f -le 40; $f++) { Put "$src\Photos\IMG_$('{0:D4}' -f $f).jpg" (RandBytes ($rng.Next(100000, 400000))) }
$jp = "$([char]0x65E5)$([char]0x672C)$([char]0x8A9E)"; $game = [char]::ConvertFromUtf32(0x1F3AE)
Txt "$src\Unicode $jp\$game Save #1 & (copy) [x].txt" 'unicode'
Txt "$src\Caf$([char]0xE9) r$([char]0xE9)sum$([char]0xE9).txt" 'accents'
Txt "$src\name with  two spaces.txt" 'spaces'
Txt "$src\notes.txt" 'case test'
Put "$src\empty.dat" ([byte[]]@())
[IO.Directory]::CreateDirectory("$src\EmptyDir\Sub") | Out-Null
Txt "$src\.hidden_cfg" 'hidden'; (Get-Item -Force "$src\.hidden_cfg").Attributes = 'Hidden'
Txt "$src\readonly.txt" 'v1'; Set-ItemProperty "$src\readonly.txt" IsReadOnly $true
Txt "$src\edit_me.txt" 'v1'; Txt "$src\edit_on_target.txt" 'v1'; Txt "$src\conflict.txt" 'v1'
1..3 | ForEach-Object { Txt "$src\ToDelete\gone$_.txt" "bye $_" }
Txt "$src\delete_on_target.txt" 'v1'
$deep = "$src\Deep"; while ($deep.Length -lt 300) { $deep += '\a_rather_long_folder_name_segment' }
Txt "$deep\deep_file.txt" 'long path'
$big = "$src\Big\big_$BigMB.bin"
[IO.Directory]::CreateDirectory("$src\Big") | Out-Null
$fs = [IO.File]::Create($big); $chunk = New-Object byte[] (4MB)
for ($i = 0; $i -lt [math]::Ceiling($BigMB / 4); $i++) { $rng.NextBytes($chunk); $fs.Write($chunk, 0, $chunk.Length) }
$fs.Dispose()
Write-Host ("Test data built in {0:N1}s (deep path length {1})" -f $sw.Elapsed.TotalSeconds, "$deep\deep_file.txt".Length)

# ---------- 2. First sync ----------
New-Item -ItemType Directory $dst | Out-Null
$r = Ss job add T --left $src --right $dst --verify --threads 4
Check 'Create job' ($r.Code -eq 0) ''
$sw.Restart(); SyncOk 'Initial copy' | Out-Null; $secs = $sw.Elapsed.TotalSeconds
$mb = ((Get-ChildItem $src -Recurse -File -Force | Measure-Object Length -Sum).Sum) / 1MB
Check 'Initial copy - throughput' $true ("{0:N0} MB in {1:N1}s = {2:N1} MB/s (with verify)" -f $mb, $secs, ($mb / $secs))
$diff = TreeDiff; Check 'Initial copy - trees identical' (-not $diff) ($diff -join '; ')
Check 'Initial copy - big file hash' ((Get-FileHash $big).Hash -eq (Get-FileHash "$dst\Big\big_$BigMB.bin").Hash) ''
Check 'Initial copy - long path file' ((ReadTxt ($deep.Replace($src, $dst) + '\deep_file.txt')) -eq 'long path') ''
Check 'Initial copy - unicode file' (Test-Path -LiteralPath "$dst\Unicode $jp\$game Save #1 & (copy) [x].txt") ''
Check 'Initial copy - empty folder' (Test-Path "$dst\EmptyDir\Sub") ''
Check 'Initial copy - hidden attribute kept' (((Get-Item -Force "$dst\.hidden_cfg").Attributes -band [IO.FileAttributes]::Hidden) -ne 0) ''

# ---------- 3. Nothing to do ----------
$r = Ss sync T --quiet
Check 'Second run finds nothing' ($r.Out -match 'Everything is in sync') (($r.Out -split "`n" | Select-Object -Last 3) -join ' ').Trim()

# ---------- 4. Changes on both sides ----------
Start-Sleep -Milliseconds 1100
Txt "$src\edit_me.txt" 'v2 from source'
Txt "$dst\edit_on_target.txt" 'v2 from target'
Txt "$dst\new_on_target.txt" 'created on target'
SyncOk 'Two-way edits' | Out-Null
Check 'Two-way - source edit reached target' ((ReadTxt "$dst\edit_me.txt") -eq 'v2 from source') ''
Check 'Two-way - target edit reached source' ((ReadTxt "$src\edit_on_target.txt") -eq 'v2 from target') ''
Check 'Two-way - new target file reached source' (Test-Path "$src\new_on_target.txt") ''
Check 'Two-way - replaced file kept in History' (@(Get-ChildItem "$dst\_ssync\History" -Recurse -Filter edit_me.txt -ErrorAction SilentlyContinue).Count -ge 1) ''

# ---------- 5. Conflict ----------
Txt "$src\conflict.txt" 'v2 source'
Start-Sleep -Seconds 5   # well past the 2 s tolerance plus any NAS clock offset, so "newer" is clear
Txt "$dst\conflict.txt" 'v2 target (newer)'
$r = Ss sync T
Check 'Conflict - detected and left alone' (($r.Out -match 'CONFLICT') -and (ReadTxt "$src\conflict.txt") -eq 'v2 source') ''
Check 'Conflict - reported, not "in sync"' ($r.Code -eq 3 -and $r.Out -notmatch 'Everything is in sync') "exit $($r.Code)"
Ss job edit T --conflicts newer | Out-Null
SyncOk 'Conflict - newer wins' | Out-Null
Check 'Conflict - newer version on both sides' (((ReadTxt "$src\conflict.txt") -eq 'v2 target (newer)') -and ((ReadTxt "$dst\conflict.txt") -eq 'v2 target (newer)')) ''

# ---------- 6. Folder rename = move, not re-copy ----------
Rename-Item "$src\Photos" 'Photos 2024'
$r = Ss analyze T
$moves = ([regex]::Matches($r.Out, '\(from ')).Count
Check 'Rename - detected as moves' ($moves -ge 40) "$moves moves planned"
SyncOk 'Rename' | Out-Null
Check 'Rename - target folder renamed' ((Test-Path "$dst\Photos 2024\IMG_0001.jpg") -and -not (Test-Path "$dst\Photos\IMG_0001.jpg")) ''

# ---------- 7. Deletes go to the Recycle folder ----------
Remove-Item "$src\ToDelete" -Recurse
SyncOk 'Delete' | Out-Null
Check 'Delete - removed from target' (-not (Test-Path "$dst\ToDelete\gone1.txt")) ''
Check 'Delete - kept in target Recycle' (@(Get-ChildItem "$dst\_ssync\Recycle" -Recurse -Filter 'gone*.txt' -ErrorAction SilentlyContinue).Count -eq 3) ''

# ---------- 8. Read-only file updated ----------
Set-ItemProperty "$src\readonly.txt" IsReadOnly $false; Txt "$src\readonly.txt" 'v2'; Set-ItemProperty "$src\readonly.txt" IsReadOnly $true
SyncOk 'Read-only' | Out-Null
Check 'Read-only - target updated' ((ReadTxt "$dst\readonly.txt") -eq 'v2') ''

# ---------- 9. Case-only rename ----------
Rename-Item "$src\notes.txt" 'NOTES.txt'
SyncOk 'Case rename' | Out-Null
$name = (Get-ChildItem $dst -Filter 'notes.txt').Name
Check 'Case rename - target name follows' ($name -ceq 'NOTES.txt') "target is '$name'"

# ---------- 10. Deletion on the target flows back ----------
if ($TargetSideDeletes) {
    Remove-Item "$dst\delete_on_target.txt"
    SyncOk 'Target-side delete' | Out-Null
    Check 'Target-side delete - removed from source' (-not (Test-Path "$src\delete_on_target.txt")) ''
}

# ---------- 11. Final state ----------
$r = Ss sync T --quiet
Check 'Final - nothing left to do' ($r.Out -match 'Everything is in sync') ''
$diff = TreeDiff; Check 'Final - trees identical' (-not $diff) ($diff -join '; ')

# ---------- 12. Target not reachable ----------
$sw.Restart()
Ss job add U --left $src --right (Join-Path $TargetRoot "missing_$stamp") | Out-Null
$r = Ss sync U --quiet
Check 'Missing target - refused cleanly' ($r.Code -eq 1 -and $r.Out -notmatch 'Unhandled|at SyncSamurai') (("{0:N1}s: " -f $sw.Elapsed.TotalSeconds) + ($r.Out.Trim() -split "`n" | Select-Object -Last 1))

Write-Host ''
$results | Format-Table -AutoSize | Out-String -Width 250 | Write-Host
$fail = @($results | Where-Object Result -eq 'FAIL').Count
Write-Host "$($results.Count - $fail) passed, $fail failed. Target folder: $dst"
exit $fail
