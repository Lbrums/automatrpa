<#
.SYNOPSIS
  Runs one PoC-01 Track B fault-injection campaign (default 1000 injections).
  Pending - run on Windows.

.EXAMPLE
  .\Invoke-Campaign.ps1 -Db sqlite   -WorkDir C:\poc\runs\2022-sqlite -Seed 101
  .\Invoke-Campaign.ps1 -Db postgres -WorkDir C:\poc\runs\2022-pg -Seed 102 -PgService postgresql-x64-16
#>
# Not an advanced script on purpose: -Db would clash with -Debug's alias 'db'.
param(
    [ValidateSet('sqlite', 'postgres')] [string] $Db,
    [string] $WorkDir,
    [int] $Injections = 1000,
    [int] $Seed = (Get-Random -Maximum 2147483647),
    [ValidateSet('proxy', 'firewall')] [string] $NetMode = 'proxy',
    [string] $PgService = 'postgresql-x64-16',
    [int] $PgPort = 5432,
    [string] $PsqlExe = 'C:\PostgreSQL\bin\psql.exe',
    [int] $CorePort = 7443,
    [string] $Faults
)
$ErrorActionPreference = 'Stop'
if (-not $Db) { throw '-Db is required' }
if (-not $WorkDir) { throw '-WorkDir is required' }
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$harness = Join-Path $root 'out\Poc.Harness\Poc.Harness.dll'
if (-not (Test-Path $harness)) { throw "Run scripts\windows\Build.ps1 first ($harness not found)" }
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
& (Join-Path $PSScriptRoot 'Get-Environment.ps1') -OutFile (Join-Path $WorkDir 'environment.json') | Out-Null

$harnessArgs = @('campaign', '--db', $Db, '--work', $WorkDir, '--injections', $Injections, '--seed', $Seed,
          '--core-port', $CorePort, '--csv', (Join-Path $WorkDir 'campaign.csv'), '--python', 'python')
if ($Db -eq 'sqlite') {
    $harnessArgs += @('--db-target', (Join-Path $WorkDir 'platform.db'))
} else {
    $dbName = "poc_campaign_$Seed"
    & $PsqlExe -h 127.0.0.1 -p $PgPort -U postgres -q -c "CREATE DATABASE $dbName"
    if ($LASTEXITCODE -ne 0) { throw 'could not create the campaign database' }
    $harnessArgs += @('--db-target', "Host=127.0.0.1;Port=$PgPort;Username=postgres;Database=$dbName",
               '--db-stop-cmd', "Stop-Service -Name '$PgService' -Force",
               '--db-start-cmd', "Start-Service -Name '$PgService'")
}
if ($NetMode -eq 'firewall') {
    # Blocks one agent process (each agent runs from its own executable copy).
    # Verify with Test-FirewallBlock.ps1 first: loopback may not be filtered.
    $harnessArgs += @('--net-mode', 'command',
               '--net-down-cmd', "New-NetFirewallRule -DisplayName 'poc-net-{agent}' -Direction Outbound -Action Block -Program '{agent_exe}' | Out-Null",
               '--net-up-cmd', "Remove-NetFirewallRule -DisplayName 'poc-net-{agent}'")
}
if ($Faults) { $harnessArgs += @('--faults', $Faults) }

# Windows PowerShell 5.1 turns native stderr lines into errors; never let that
# stop a campaign.
$ErrorActionPreference = 'Continue'
"seed=$Seed db=$Db injections=$Injections netmode=$NetMode" | Tee-Object -FilePath (Join-Path $WorkDir 'parameters.txt')
dotnet $harness @harnessArgs 2>&1 | Tee-Object -FilePath (Join-Path $WorkDir 'stdout.txt')
exit $LASTEXITCODE
