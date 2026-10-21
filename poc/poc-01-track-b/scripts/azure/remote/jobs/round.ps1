<#
  One Windows Server round (RUNBOOK.md parts A to C), run on the VM as SYSTEM:
  prerequisites, build, automated tests, firewall probe, SQLite campaign,
  PostgreSQL campaign. Seeds are derived from the Windows version.
#>
param([Parameter(Mandatory)] [int] $Version, [string] $PythonVersion = '3.13.16',
      [string] $PostgresInstallerUrl, [int] $Injections = 1000)
$ErrorActionPreference = 'Stop'
$scripts = 'C:\poc\src\scripts\windows'
function Step($name) { "[$((Get-Date).ToUniversalTime().ToString('u'))] === $name" }
function Refresh-Path {
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $env:DOTNET_ROOT = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Machine')
}

Step 'prerequisites'
if (-not (Test-Path C:\poc\prereqs.done)) {
    & "$scripts\Install-Prerequisites.ps1" -PythonVersion $PythonVersion -PostgresInstallerUrl $PostgresInstallerUrl
    Set-Content C:\poc\prereqs.done (Get-Date).ToString('o')
}
Refresh-Path
dotnet --list-sdks; python --version
$pgService = (Get-Service | Where-Object { $_.Name -like 'postgresql*' } | Select-Object -First 1).Name
"postgresql service: $pgService"

Step 'build'
& "$scripts\Build.ps1"
& "$scripts\Get-Environment.ps1" -OutFile C:\poc\runs\environment.json | Out-Null

# From here on, native stderr (e.g. "[FAIL]" from dotnet test) must not abort
# the round: Windows PowerShell 5.1 turns it into a terminating error under
# 'Stop'. Exit codes are reported instead.
$ErrorActionPreference = 'Continue'

Step 'tests (part A)'
& "$scripts\Invoke-Tests.ps1" -PgConnection 'Host=127.0.0.1;Port=5432;Username=postgres' -OutFile C:\poc\runs\test-results.txt
"tests exit code: $LASTEXITCODE"

Step 'firewall probe'
$probe = & "$scripts\Test-FirewallBlock.ps1" -Port 7443
$probe | Set-Content C:\poc\runs\firewall-probe.txt
$probe
$netMode = if ($probe -match 'firewall blocks this path') { 'firewall' } else { 'proxy' }
"network-loss mode: $netMode"

Step 'campaign sqlite (part B)'
& "$scripts\Invoke-Campaign.ps1" -Db sqlite -WorkDir "C:\poc\runs\ws$Version-sqlite" -Seed ($Version * 1000 + 1) -Injections $Injections -NetMode $netMode
"sqlite campaign exit code: $LASTEXITCODE"

Step 'campaign postgres (part C)'
& "$scripts\Invoke-Campaign.ps1" -Db postgres -WorkDir "C:\poc\runs\ws$Version-pg" -Seed ($Version * 1000 + 2) -Injections $Injections -NetMode $netMode -PgService $pgService
"postgres campaign exit code: $LASTEXITCODE"
Step 'round finished'
