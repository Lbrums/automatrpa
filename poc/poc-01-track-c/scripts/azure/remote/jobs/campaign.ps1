<#
  PoC-01 Track C final round: Track B fault-injection regression of the C-5
  fix (ADR-007 rule 8, DEC-62) on the measured server, SQLite then PostgreSQL
  (run as SYSTEM through launch.ps1, after prepare). Seeds derive from the
  Windows version.
#>
param([string] $Version, [int] $Injections = 300)
$ErrorActionPreference = 'Continue'
$scripts = 'C:\poc\src\scripts\windows'
function Step($name) { "[$((Get-Date).ToUniversalTime().ToString('u'))] === $name" }
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$env:DOTNET_ROOT = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Machine')
$pgService = (Get-Service | Where-Object { $_.Name -like 'postgresql*' } | Select-Object -First 1).Name

Step 'campaign sqlite'
& "$scripts\Invoke-Campaign.ps1" -Db sqlite -WorkDir "C:\poc\runs\ws$Version-campaign-sqlite" -Seed ([int]$Version * 1000 + 11) -Injections $Injections -NetMode proxy
"sqlite campaign exit code: $LASTEXITCODE"

Step 'campaign postgres'
& "$scripts\Invoke-Campaign.ps1" -Db postgres -WorkDir "C:\poc\runs\ws$Version-campaign-pg" -Seed ([int]$Version * 1000 + 12) -Injections $Injections -NetMode proxy -PgService $pgService
"postgres campaign exit code: $LASTEXITCODE"
Step 'campaign finished'
