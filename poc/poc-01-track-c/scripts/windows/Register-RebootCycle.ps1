<#
.SYNOPSIS
  Server-reboot series (approved: 20 reboots per database per Windows version).
  Registers a start-up scheduled task that runs Invoke-RebootCycle.ps1; each
  boot measures recovery, verifies invariants, runs load, then reboots
  (Restart-Computer -Force) until -Cycles is reached, then unregisters itself.
  Pending - run on Windows.

.EXAMPLE
  .\Register-RebootCycle.ps1 -Db sqlite -WorkDir C:\poc\runs\2022-sqlite-reboot -Cycles 20 -Seed 201
#>
# Not an advanced script on purpose: -Db would clash with -Debug's alias 'db'.
param(
    [ValidateSet('sqlite', 'postgres')] [string] $Db,
    [string] $WorkDir,
    [int] $Cycles = 20,
    [int] $Seed = (Get-Random -Maximum 2147483647),
    [string] $PgService = 'postgresql-x64-16',
    [int] $PgPort = 5432,
    [string] $PsqlExe = 'C:\PostgreSQL\bin\psql.exe'
)
$ErrorActionPreference = 'Stop'
if (-not $Db) { throw '-Db is required' }
if (-not $WorkDir) { throw '-WorkDir is required' }
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
$script = Join-Path $PSScriptRoot 'Invoke-RebootCycle.ps1'
$cfg = [ordered]@{ Db = $Db; WorkDir = $WorkDir; Cycles = $Cycles; Seed = $Seed; PgPort = $PgPort; PgService = $PgService }
if ($Db -eq 'postgres') {
    $dbName = "poc_reboot_$Seed"
    & $PsqlExe -h 127.0.0.1 -p $PgPort -U postgres -q -c "CREATE DATABASE $dbName"
    $cfg.DbName = $dbName
}
$cfg | ConvertTo-Json | Set-Content -Path (Join-Path $WorkDir 'reboot-config.json') -Encoding UTF8
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$script`" -WorkDir `"$WorkDir`""
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName 'AutomatOS-PoC-RebootCycle' -Action $action -Trigger $trigger -Principal $principal -Force | Out-Null
Write-Host 'Registered. Starting the first cycle now (the machine will reboot by itself).'
Start-ScheduledTask -TaskName 'AutomatOS-PoC-RebootCycle'
