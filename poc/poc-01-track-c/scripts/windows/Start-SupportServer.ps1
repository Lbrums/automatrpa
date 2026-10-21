<#
.SYNOPSIS
  Support machine of PoC-01 Track C (disposable, DEC-50): runs the test web
  application and simulated API (support\test_server.py) as a start-up
  scheduled task and opens its port to the local subnet only.
  Requires Python (Install-Prerequisites.ps1 without PostgreSQL).
  Pending - run on Windows.

.EXAMPLE
  .\Start-SupportServer.ps1 -Port 8080
#>
param([int] $Port = 8080)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$python = (Get-Command python).Source
$server = Join-Path $root 'support\test_server.py'

$rule = 'PoC-01 Track C support server'
Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName $rule -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -RemoteAddress LocalSubnet | Out-Null

$task = 'AutomatOS-PoC-SupportServer'
$action = New-ScheduledTaskAction -Execute $python -Argument "-u `"$server`" --host 0.0.0.0 --port $Port"
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries
Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
Start-ScheduledTask -TaskName $task

for ($i = 0; $i -lt 30; $i++) {
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/healthz" -UseBasicParsing -TimeoutSec 2
        if ($r.Content -eq 'ok') { "support server up on port $Port"; return }
    } catch { Start-Sleep -Seconds 1 }
}
throw "support server did not answer on port $Port"
