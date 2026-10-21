<# Starts one 20-reboot series (RUNBOOK.md part D) for one database. #>
# Not an advanced script on purpose: -Db would clash with -Debug's alias 'db'.
param([int] $Version, [ValidateSet('sqlite', 'postgres')] [string] $Db, [int] $Cycles = 20)
$ErrorActionPreference = 'Stop'
if (-not $Version) { throw '-Version is required' }
if (-not $Db) { throw '-Db is required' }
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$pgService = (Get-Service | Where-Object { $_.Name -like 'postgresql*' } | Select-Object -First 1).Name
$seed = $Version * 1000 + $(if ($Db -eq 'sqlite') { 3 } else { 4 })
& 'C:\poc\src\scripts\windows\Register-RebootCycle.ps1' -Db $Db -WorkDir "C:\poc\runs\ws$Version-$Db-reboot" -Cycles $Cycles -Seed $seed -PgService $pgService
