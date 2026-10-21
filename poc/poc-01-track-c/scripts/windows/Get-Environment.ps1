<#
.SYNOPSIS
  Records the software versions and machine type of a test round (PoC-01 plan:
  "registrar versoes de software e tipo de maquina de cada rodada").
  Writes JSON to -OutFile. Pending - run on Windows.
#>
param([Parameter(Mandatory)] [string] $OutFile, [string] $PostgresBin = 'C:\PostgreSQL\bin')
$ErrorActionPreference = 'Continue'

function Get-ImdsValue([string] $path) {
    try {
        $token = Invoke-RestMethod -Method Put -Uri 'http://169.254.169.254/latest/api/token' `
            -Headers @{ 'X-aws-ec2-metadata-token-ttl-seconds' = '60' } -TimeoutSec 2
        Invoke-RestMethod -Uri "http://169.254.169.254/latest/meta-data/$path" -Headers @{ 'X-aws-ec2-metadata-token' = $token } -TimeoutSec 2
    } catch { 'unknown (not on EC2 or IMDS disabled)' }
}

function Get-AzureCompute {
    try {
        Invoke-RestMethod -Uri 'http://169.254.169.254/metadata/instance/compute?api-version=2021-02-01' -Headers @{ Metadata = 'true' } -TimeoutSec 2
    } catch { $null }
}

$azure = Get-AzureCompute
$os = Get-CimInstance Win32_OperatingSystem
$cs = Get-CimInstance Win32_ComputerSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$defender = try { Get-MpComputerStatus | Select-Object AMServiceEnabled, RealTimeProtectionEnabled, AMProductVersion } catch { 'unavailable' }
$exclusions = try { (Get-MpPreference).ExclusionPath } catch { @() }
$pg = if (Test-Path "$PostgresBin\postgres.exe") { & "$PostgresBin\postgres.exe" --version } else { 'not installed' }

[ordered]@{
    recorded_at_utc   = (Get-Date).ToUniversalTime().ToString('o')
    os_caption        = $os.Caption
    os_version        = $os.Version
    os_build          = $os.BuildNumber
    ec2_instance_type = Get-ImdsValue 'instance-type'
    ec2_instance_id   = Get-ImdsValue 'instance-id'
    azure_vm_size     = if ($azure) { $azure.vmSize } else { 'unknown (not on Azure)' }
    azure_location    = if ($azure) { $azure.location } else { '' }
    azure_image       = if ($azure) { "$($azure.publisher):$($azure.offer):$($azure.sku):$($azure.version)" } else { '' }
    logical_cpus      = $cs.NumberOfLogicalProcessors
    memory_gb         = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1)
    cpu_name          = $cpu.Name
    dotnet_sdks       = (dotnet --list-sdks) -join '; '
    dotnet_runtimes   = (dotnet --list-runtimes) -join '; '
    python            = (python --version 2>&1) -join ''
    postgresql        = "$pg"
    defender          = $defender
    defender_exclusions = $exclusions
    # Track C: Playwright and the browser build (PoC-01 plan: same versions in every round).
    playwright        = (python -c "import importlib.metadata as m; print(m.version('playwright'))" 2>&1) -join ''
    browsers          = if ($env:PLAYWRIGHT_BROWSERS_PATH -and (Test-Path $env:PLAYWRIGHT_BROWSERS_PATH)) { (Get-ChildItem $env:PLAYWRIGHT_BROWSERS_PATH -Directory).Name -join '; ' } else { 'not installed' }
} | ConvertTo-Json -Depth 4 | Set-Content -Path $OutFile -Encoding UTF8
Get-Content $OutFile
