<#
  Sets up (or removes) starting the SyncSamurai Pro - Sync Backup Agent when Windows starts, before anyone signs in, for unattended backups.
  It is a scheduled task that runs the agent as one account, with that account's normal rights (never as administrator).
  Windows needs the account's password to run it while nobody is signed in: Windows asks for it in its own window and
  keeps it in Task Scheduler. The agent never sees or stores it. Needs administrator approval.
    -Mode enable|disable   -User <DOMAIN\name>   -ConfigDir <the account's agent settings folder>
    -Check                 only show what would be set up; change nothing
#>
param(
    [Parameter(Mandatory)][ValidateSet('enable', 'disable')][string]$Mode,
    [Parameter(Mandatory)][string]$User,
    [Parameter(Mandatory)][string]$ConfigDir,
    [switch]$Check, [switch]$Quiet
)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'ssagent.exe'
$task = 'SyncSamurai Agent startup (' + ($User -replace '[\\/:*?"<>|]', ' ') + ')'
$folder = '\SyncSamurai\'
$marker = Join-Path $ConfigDir 'boot-start'

function Fail($m) {
    Write-Host ''
    Write-Host $m -ForegroundColor Yellow
    if (-not $Quiet) { Read-Host 'Press Enter to close' | Out-Null }
    exit 1
}

if ($Check) {
    $a = New-ScheduledTaskAction -Execute $exe -Argument 'run' -WorkingDirectory $PSScriptRoot
    $t = New-ScheduledTaskTrigger -AtStartup
    $s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
    "task=$folder$task user=$User run=`"$($a.Execute)`" $($a.Arguments) trigger=$($t.CimClass.CimClassName) timeLimit=$($s.ExecutionTimeLimit) mode=$Mode marker=$marker"
    exit 0
}

try {
    if ($Mode -eq 'disable') {
        if (Get-ScheduledTask -TaskName $task -TaskPath $folder -ErrorAction SilentlyContinue) {
            Stop-ScheduledTask -TaskName $task -TaskPath $folder -ErrorAction SilentlyContinue
            Unregister-ScheduledTask -TaskName $task -TaskPath $folder -Confirm:$false
        }
        Remove-Item $marker -Force -ErrorAction SilentlyContinue
        exit 0
    }

    if (-not (Test-Path $exe)) { Fail "ssagent.exe is not next to this script." }
    $cred = Get-Credential -UserName $User -Message "SyncSamurai Pro - Sync Backup Agent: so Windows can run the agent before you sign in, enter this account's Windows password (not the PIN). Windows stores it; the agent never sees it."
    if (-not $cred) { Fail 'Cancelled: start at boot was not set up.' }
    $action = New-ScheduledTaskAction -Execute $exe -Argument 'run' -WorkingDirectory $PSScriptRoot
    $trigger = New-ScheduledTaskTrigger -AtStartup
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) `
        -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $task -TaskPath $folder -Action $action -Trigger $trigger -Settings $settings -Force `
        -Description 'Starts the SyncSamurai Pro Device Backup Agent with Windows, for unattended backups.' `
        -User $cred.UserName -Password $cred.GetNetworkCredential().Password -RunLevel Limited | Out-Null
    New-Item -ItemType Directory -Force -Path $ConfigDir | Out-Null
    Set-Content -Path $marker -Value $task -Encoding UTF8
    Write-Host 'Done: the agent now starts with Windows, even before anyone signs in.'
    exit 0
}
catch {
    Fail ("Windows could not do that: " + $_.Exception.Message + "`r`nIf it mentions the user name or password: use the account's password, not the PIN. An account with no password can't run before sign-in.")
}
