<#
.SYNOPSIS
  One boot of the reboot series; started by the scheduled task registered by
  Register-RebootCycle.ps1. Pending - run on Windows.
#>
param([Parameter(Mandatory)] [string] $WorkDir)
$ErrorActionPreference = 'Stop'
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$env:DOTNET_ROOT = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Machine')
$cfg = Get-Content (Join-Path $WorkDir 'reboot-config.json') | ConvertFrom-Json
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$harness = Join-Path $root 'out\Poc.Harness\Poc.Harness.dll'
$harnessArgs = @('reboot-cycle', '--db', $cfg.Db, '--work', $WorkDir, '--cycles', $cfg.Cycles, '--seed', $cfg.Seed,
          '--csv', (Join-Path $WorkDir 'reboot.csv'), '--python', 'python', '--reboot-cmd', 'Restart-Computer -Force')
if ($cfg.Db -eq 'sqlite') {
    $harnessArgs += @('--db-target', (Join-Path $WorkDir 'platform.db'))
} else {
    $harnessArgs += @('--db-target', "Host=127.0.0.1;Port=$($cfg.PgPort);Username=postgres;Database=$($cfg.DbName)")
}
$ErrorActionPreference = 'Continue'  # native stderr must not stop the series
dotnet $harness @harnessArgs 2>&1 | Add-Content -Path (Join-Path $WorkDir 'stdout.txt')
if ($LASTEXITCODE -ne 2) {
    # 0 or 1: the series finished (2 means a reboot was requested).
    Unregister-ScheduledTask -TaskName 'AutomatOS-PoC-RebootCycle' -Confirm:$false
    "series finished with exit code $LASTEXITCODE" | Add-Content -Path (Join-Path $WorkDir 'stdout.txt')
}
