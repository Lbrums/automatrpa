<#
  PoC-01 Track C final round: Track B fault-injection regression of the C-5
  fix (ADR-007 rule 8, DEC-62) on the measured server, SQLite then PostgreSQL
  (run as SYSTEM through launch.ps1, after prepare). Seeds derive from the
  Windows version; -SeedOffset and -Label give a repeated round its own seeds,
  work directories and PostgreSQL database.
#>
param([string] $Version, [int] $Injections = 300, [string] $Dbs = 'sqlite,postgres', [int] $SeedOffset = 0, [string] $Label = '')
$ErrorActionPreference = 'Continue'
$scripts = 'C:\poc\src\scripts\windows'
function Step($name) { "[$((Get-Date).ToUniversalTime().ToString('u'))] === $name" }
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$env:DOTNET_ROOT = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Machine')
$pgService = (Get-Service | Where-Object { $_.Name -like 'postgresql*' } | Select-Object -First 1).Name
$suffix = if ($Label) { "-$Label" } else { '' }

if ($Dbs -split ',' -contains 'sqlite') {
    Step 'campaign sqlite'
    & "$scripts\Invoke-Campaign.ps1" -Db sqlite -WorkDir "C:\poc\runs\ws$Version-campaign-sqlite$suffix" -Seed ([int]$Version * 1000 + 11 + $SeedOffset) -Injections $Injections -NetMode proxy
    "sqlite campaign exit code: $LASTEXITCODE"
}
if ($Dbs -split ',' -contains 'postgres') {
    Step 'campaign postgres'
    & "$scripts\Invoke-Campaign.ps1" -Db postgres -WorkDir "C:\poc\runs\ws$Version-campaign-pg$suffix" -Seed ([int]$Version * 1000 + 12 + $SeedOffset) -Injections $Injections -NetMode proxy -PgService $pgService
    "postgres campaign exit code: $LASTEXITCODE"
}
Step 'campaign finished'
