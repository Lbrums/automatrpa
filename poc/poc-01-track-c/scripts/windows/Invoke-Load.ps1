<#
.SYNOPSIS
  One PoC-01 Track C load run (disposable, DEC-50): a concurrency ramp, the
  200-trigger burst, or the 24 h soak (a ramp with one level of 20 for 1440
  minutes). Starts the server counter collector next to it and records the
  environment and parameters. Pending - run on Windows.

  Not an advanced script on purpose: -Db would clash with -Debug's alias 'db'.

.EXAMPLE
  .\Invoke-Load.ps1 -Kind ramp  -Db sqlite -WorkDir C:\poc\runs\ws2022-ramp-mixed-sqlite -SupportUrl http://10.42.0.5:8080 -Mix mixed
  .\Invoke-Load.ps1 -Kind burst -Db postgres -WorkDir C:\poc\runs\ws2022-burst-pg -SupportUrl http://10.42.0.5:8080 -PgService postgresql-x64-16
  .\Invoke-Load.ps1 -Kind ramp  -Db sqlite -WorkDir C:\poc\runs\ws2022-soak -SupportUrl http://10.42.0.5:8080 -Levels 20 -LevelMinutes 1440 -WarmupMinutes 5
#>
param(
    [ValidateSet('ramp', 'burst')] [string] $Kind,
    [ValidateSet('sqlite', 'postgres')] [string] $Db,
    [string] $WorkDir,
    [string] $SupportUrl,
    [ValidateSet('w1', 'w2', 'w3', 'mixed', 'published')] [string] $Mix = 'mixed',
    [string] $Levels = '1,2,5,10,20,30,40',
    [double] $WarmupMinutes = 1,
    [double] $LevelMinutes = 15,
    # Slots of the single agent and core limits; must be >= the highest level.
    [int] $MaxConcurrency = 0,
    [string] $DatasetPath = 'C:\poc\data\sales-100k.csv',
    [int] $Seed = 2026,
    [string] $PgService = 'postgresql-x64-16',
    [int] $PgPort = 5432,
    [string] $PsqlExe = 'C:\PostgreSQL\bin\psql.exe',
    [int] $CorePort = 7443,
    # O-C1 / DEC-63: priority class of step processes (normal, belownormal).
    [ValidateSet('normal', 'belownormal')] [string] $StepPriority = 'normal'
)
$ErrorActionPreference = 'Stop'
if (-not $Kind) { throw '-Kind ramp|burst is required' }
if (-not $Db) { throw '-Db sqlite|postgres is required' }
if (-not $WorkDir) { throw '-WorkDir is required' }
if (-not $SupportUrl) { throw '-SupportUrl is required (the support machine, e.g. http://10.42.0.5:8080)' }
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$env:DOTNET_ROOT = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Machine')
$env:PLAYWRIGHT_BROWSERS_PATH = [Environment]::GetEnvironmentVariable('PLAYWRIGHT_BROWSERS_PATH', 'Machine')

$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$harness = Join-Path $root 'out\Poc.Harness\Poc.Harness.dll'
if (-not (Test-Path $harness)) { throw "Run scripts\windows\Build.ps1 first ($harness not found)" }
if (-not (Test-Path $DatasetPath)) { throw "Run Install-LoadPrerequisites.ps1 first ($DatasetPath not found)" }
$health = Invoke-WebRequest -Uri "$($SupportUrl.TrimEnd('/'))/healthz" -UseBasicParsing -TimeoutSec 5
if ($health.Content -ne 'ok') { throw "support server at $SupportUrl is not healthy" }

# Burst: the RNF-014 limit of 20 unless -MaxConcurrency sizes it to the server (DEC-63).
$top = if ($Kind -eq 'burst') { if ($MaxConcurrency -gt 0) { $MaxConcurrency } else { 20 } } else { ($Levels -split ',' | ForEach-Object { [int]$_ } | Measure-Object -Maximum).Maximum }
if ($MaxConcurrency -lt $top) { $MaxConcurrency = $top }
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
& (Join-Path $PSScriptRoot 'Get-Environment.ps1') -OutFile (Join-Path $WorkDir 'environment.json') | Out-Null

$harnessArgs = @($Kind, '--db', $Db, '--work', $WorkDir, '--out', (Join-Path $WorkDir 'results'),
    '--agents', 1, '--slots', $MaxConcurrency, '--global-limit', $MaxConcurrency, '--flow-limit', $MaxConcurrency,
    '--core-port', $CorePort, '--python', 'python', '--support-url', $SupportUrl, '--dataset', $DatasetPath,
    '--step-timeout-ms', 300000, '--seed', $Seed, '--counters', (Join-Path $WorkDir 'counters.csv'),
    '--step-priority', $StepPriority)
if ($Kind -eq 'ramp') {
    $harnessArgs += @('--mix', $Mix, '--levels', $Levels,
        '--warmup-minutes', $WarmupMinutes.ToString([Globalization.CultureInfo]::InvariantCulture),
        '--level-minutes', $LevelMinutes.ToString([Globalization.CultureInfo]::InvariantCulture))
}
if ($Db -eq 'sqlite') {
    $harnessArgs += @('--db-target', (Join-Path $WorkDir 'platform.db'))
} else {
    $dbName = "poc_load_$([guid]::NewGuid().ToString('N').Substring(0, 8))"
    & $PsqlExe -h 127.0.0.1 -p $PgPort -U postgres -q -c "CREATE DATABASE $dbName"
    if ($LASTEXITCODE -ne 0) { throw 'could not create the load database' }
    $harnessArgs += @('--db-target', "Host=127.0.0.1;Port=$PgPort;Username=postgres;Database=$dbName")
}

"kind=$Kind db=$Db mix=$Mix levels=$Levels warmup=$WarmupMinutes level_minutes=$LevelMinutes max_concurrency=$MaxConcurrency support=$SupportUrl seed=$Seed step_priority=$StepPriority" |
    Set-Content -Path (Join-Path $WorkDir 'parameters.txt')

$collector = Start-Process -FilePath 'powershell.exe' -PassThru -WindowStyle Hidden -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'Collect-Counters.ps1'),
    '-OutFile', (Join-Path $WorkDir 'counters.csv'))
# Windows PowerShell 5.1 turns native stderr into errors; never let that stop a run.
$ErrorActionPreference = 'Continue'
try {
    dotnet $harness @harnessArgs 2>&1 | Tee-Object -FilePath (Join-Path $WorkDir 'stdout.txt')
    $code = $LASTEXITCODE
} finally {
    Stop-Process -Id $collector.Id -Force -ErrorAction SilentlyContinue
}
"harness exit code: $code"
exit $code
