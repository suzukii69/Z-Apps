<#
.SYNOPSIS
  End-to-end test of device backups: the receiver ("ssync serve") and the desktop agent (ssagent) on this PC.
  Everything lives under Temp_Test\device_test\<stamp>. The receiver listens on 127.0.0.1 only (no firewall prompt).
#>
param([int]$Port = 47391, [string]$AgentExe)
$ErrorActionPreference = 'Stop'
$base  = Split-Path $PSScriptRoot -Parent
$ssync = Join-Path $base 'src\SyncSamurai.Cli\bin\Debug\net8.0\ssync.exe'
$agent = Join-Path $base 'src\SyncSamurai.Agent\bin\Debug\net8.0\ssagent.exe'
if ($AgentExe) { $agent = $AgentExe }
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$work  = Join-Path $base "Temp_Test\device_test\$stamp"
$dd    = Join-Path $work 'pc_data'
$store = Join-Path $work 'pc_backups'
$src   = Join-Path $work 'device_files'
$env:SSAGENT_HOME = Join-Path $work 'agent_home'
$env:SYNCSAMURAI_RECEIVER_LOOPBACK = '1'
$results = New-Object System.Collections.Generic.List[object]
function Check([string]$step, [bool]$ok, [string]$detail = '') {
    $results.Add([pscustomobject]@{ Step = $step; Result = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = $detail })
    Write-Host ("[{0}] {1} {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $step, $detail)
}
function Run([string]$exe) { $ErrorActionPreference = 'Continue'; $out = & $exe @args 2>&1 | Out-String; [pscustomobject]@{ Code = $LASTEXITCODE; Out = $out.Trim() } }
function Txt([string]$p, [string]$t) { New-Item -ItemType Directory -Force (Split-Path $p) | Out-Null; [IO.File]::WriteAllText("\\?\$p", $t) }
function Hash([string]$p) { $fs = [IO.File]::OpenRead("\\?\$p"); try { [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($fs)) } finally { $fs.Dispose() } }
function Exists([string]$p) { [IO.File]::Exists("\\?\$p") }

New-Item -ItemType Directory -Force $src, $dd | Out-Null
Txt "$src\notes.txt" 'first version'
Txt "$src\sub folder\report.docx" ('x' * 5000)
Txt "$src\CON.txt" 'reserved name on Windows'
Txt "$src\unicode ünïcødé 日本.txt" 'unicode'
Txt "$src\skip.tmp" 'should be left out'
$big = New-Object byte[] (9MB + 123); (New-Object Random 3).NextBytes($big); [IO.File]::WriteAllBytes("$src\big.bin", $big)
for ($i = 0; $i -lt 30; $i++) { Txt "$src\many\f$i.txt" "file $i" }

$r = Run $ssync devices config --on --folder $store --port $Port --data-dir $dd
Check 'Receiver configured' ($r.Code -eq 0) $r.Out
$serve = Start-Process $ssync -ArgumentList 'serve', '--data-dir', "`"$dd`"" -PassThru -WindowStyle Hidden -RedirectStandardOutput "$work\serve.log" -RedirectStandardError "$work\serve.err"
try {
    Start-Sleep 3
    $pair = Run $ssync devices pair --data-dir $dd
    $code = [regex]::Match($pair.Out, 'Pairing code: (\d{3}) (\d{3})').Groups | Select-Object -Skip 1 | ForEach-Object Value
    $code = $code -join ''
    Check 'Pairing code shown' ($code.Length -eq 6)

    $bad = Run $agent pair "127.0.0.1:$Port" 000000 --name TestLaptop --yes
    Check 'Wrong code refused' ($bad.Code -ne 0 -and $bad.Out -match 'wrong code') $bad.Out
    $ok = Run $agent pair "127.0.0.1:$Port" $code --name TestLaptop --yes
    Check 'Paired with right code' ($ok.Code -eq 0) ($ok.Out -split "`n")[-1]
    $again = Run $agent pair "127.0.0.1:$Port" $code --name Intruder --yes
    Check 'Code works only once' ($again.Code -ne 0) $again.Out

    $r = Run $agent add Files $src --exclude '*.tmp'
    Check 'Folder chosen' ($r.Code -eq 0) $r.Out
    $r = Run $agent backup
    Check 'First backup' ($r.Code -eq 0 -and $r.Out -match ' sent') $r.Out
    $dev = Join-Path $store 'Remote_PC_Backups\TestLaptop\Files'
    Check 'Big file stored intact' ((Hash "$dev\big.bin") -eq (Hash "$src\big.bin"))
    Check 'Reserved name stored safely' (Test-Path -LiteralPath "$dev\%CON.txt")
    Check 'Unicode name kept' (Test-Path -LiteralPath "$dev\unicode ünïcødé 日本.txt")
    Check 'Excluded file left out' (-not (Test-Path "$dev\skip.tmp"))
    Check 'File times kept' ((Get-Item "$dev\notes.txt").LastWriteTimeUtc.ToString('s') -eq (Get-Item "$src\notes.txt").LastWriteTimeUtc.ToString('s'))

    $r = Run $agent backup
    Check 'Second backup sends nothing' ($r.Out -match ', 0 sent') $r.Out

    Start-Sleep -Milliseconds 1100
    Txt "$src\notes.txt" 'second version, longer'
    Remove-Item "$src\many\f0.txt"
    $r = Run $agent backup
    Check 'Change + delete backup' ($r.Out -match '1 sent' -and $r.Out -match '1 removed') $r.Out
    Check 'New version stored' ((Get-Content "$dev\notes.txt" -Raw) -eq 'second version, longer')
    $hist = Get-ChildItem (Join-Path $store 'Remote_PC_Backups\TestLaptop\_ssync\History') -Recurse -Filter notes.txt -ErrorAction SilentlyContinue
    Check 'Old version kept in History' ($hist.Count -eq 1 -and (Get-Content $hist[0].FullName -Raw) -eq 'first version')
    $rec = Get-ChildItem (Join-Path $store 'Remote_PC_Backups\TestLaptop\_ssync\Recycle') -Recurse -Filter f0.txt -ErrorAction SilentlyContinue
    Check 'Deleted file kept in Recycle' ($rec.Count -eq 1)

    # Safety: the device suddenly loses most files (e.g. a drive unplugged) - the PC keeps them.
    Get-ChildItem "$src\many" | Select-Object -First 25 | Remove-Item
    $r = Run $agent backup
    Check 'Mass delete refused by the PC' ($r.Out -match 'kept them' -and (Get-ChildItem "$dev\many").Count -ge 29) $r.Out

    $restoreTo = Join-Path $work 'restored'
    $r = Run $agent restore Files $restoreTo
    Check 'Restore ran' ($r.Code -eq 0) $r.Out
    $diff = Get-ChildItem $src -Recurse -File | Where-Object { $_.Extension -ne '.tmp' } | Where-Object {
        $rel = $_.FullName.Substring($src.Length + 1); -not (Exists "$restoreTo\$rel") -or (Hash $_.FullName) -ne (Hash "$restoreTo\$rel") }
    Check 'Restored files match the device' (@($diff).Count -eq 0) "$(@($diff).Count) differ"
    Check 'Reserved name restored as CON.txt' (Exists "$restoreTo\CON.txt")

    # A different server certificate must be refused (simulates a man-in-the-middle / reinstalled PC).
    $cfgFile = Join-Path $env:SSAGENT_HOME 'agent.json'
    $cfg = Get-Content $cfgFile -Raw | ConvertFrom-Json
    $real = $cfg.Fingerprint
    $cfg.Fingerprint = ('00:' * 31) + '00'; $cfg | ConvertTo-Json -Depth 5 | Set-Content $cfgFile
    $r = Run $agent backup
    Check 'Wrong certificate refused' ($r.Code -ne 0 -and $r.Out -match "certificate doesn't match") $r.Out
    $cfg.Fingerprint = $real; $cfg | ConvertTo-Json -Depth 5 | Set-Content $cfgFile

    $r = Run $ssync devices list --data-dir $dd
    Check 'PC lists the device' ($r.Out -match 'TestLaptop' -and $r.Out -match 'Files') (($r.Out -split "`n") | Select-Object -Skip 1 -First 2) -join ' '

    $r = Run $ssync devices remove TestLaptop --data-dir $dd
    $r2 = Run $agent backup
    Check 'Unpaired device is refused' ($r2.Code -ne 0 -and $r2.Out -match "isn't paired") $r2.Out
}
finally {
    Stop-Process $serve -Force -ErrorAction SilentlyContinue
    Remove-Item Env:SSAGENT_HOME, Env:SYNCSAMURAI_RECEIVER_LOOPBACK -ErrorAction SilentlyContinue
}
$results | Format-Table -AutoSize -Wrap
$fail = @($results | Where-Object Result -eq 'FAIL').Count
Write-Host "$($results.Count - $fail) passed, $fail failed. Work folder: $work"


