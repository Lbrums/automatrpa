<#
.SYNOPSIS
  Installs the PoC-01 Track B prerequisites on a disposable Windows Server test VM:
  .NET 10 SDK, Python 3.13 and (optionally) PostgreSQL.

.NOTES
  PoC-only script (DEC-50). NOT executed by the authors: pending - run on Windows.
  The PostgreSQL superuser password is random, written only to a temporary
  installer option file (never to the command line), and then discarded:
  local connections are switched to "trust" on 127.0.0.1, which is acceptable
  ONLY on a disposable test VM.
#>
[CmdletBinding()]
param(
    [string] $DotnetChannel = '10.0',
    [string] $DotnetInstallDir = 'C:\dotnet',
    [string] $PythonVersion = '3.13.7',
    # Full URL of the EDB PostgreSQL installer for Windows x64 (see RUNBOOK.md).
    [string] $PostgresInstallerUrl,
    [string] $PostgresPrefix = 'C:\PostgreSQL',
    [int] $PostgresPort = 5432,
    [string] $Downloads = 'C:\poc\downloads'
)
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
New-Item -ItemType Directory -Force -Path $Downloads | Out-Null

# --- .NET 10 SDK ---------------------------------------------------------
$dotnetInstall = Join-Path $Downloads 'dotnet-install.ps1'
Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $dotnetInstall -UseBasicParsing
& $dotnetInstall -Channel $DotnetChannel -InstallDir $DotnetInstallDir
[Environment]::SetEnvironmentVariable('DOTNET_ROOT', $DotnetInstallDir, 'Machine')
$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
if ($machinePath -notlike "*$DotnetInstallDir*") {
    [Environment]::SetEnvironmentVariable('Path', "$DotnetInstallDir;$machinePath", 'Machine')
}
$env:Path = "$DotnetInstallDir;$env:Path"
& "$DotnetInstallDir\dotnet.exe" --version

# --- Python --------------------------------------------------------------
$pyExe = Join-Path $Downloads "python-$PythonVersion-amd64.exe"
Invoke-WebRequest -Uri "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-amd64.exe" -OutFile $pyExe -UseBasicParsing
Start-Process -FilePath $pyExe -ArgumentList '/quiet', 'InstallAllUsers=1', 'PrependPath=1', 'Include_test=0', 'Include_launcher=1' -Wait
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
python --version

# --- PostgreSQL (optional) ----------------------------------------------
if ($PostgresInstallerUrl) {
    $pgExe = Join-Path $Downloads (Split-Path $PostgresInstallerUrl -Leaf)
    Invoke-WebRequest -Uri $PostgresInstallerUrl -OutFile $pgExe -UseBasicParsing
    $bytes = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $throwAway = [Convert]::ToBase64String($bytes) -replace '[^A-Za-z0-9]', 'x'
    $optionFile = Join-Path $env:TEMP ("pg-options-{0}.txt" -f [guid]::NewGuid())
    @(
        'mode=unattended'
        'unattendedmodeui=none'
        "prefix=$PostgresPrefix"
        "datadir=$PostgresPrefix\data"
        "serverport=$PostgresPort"
        "superpassword=$throwAway"
        'disable-components=pgAdmin,stackbuilder'
    ) | Set-Content -Path $optionFile -Encoding ASCII
    try {
        Start-Process -FilePath $pgExe -ArgumentList '--optionfile', $optionFile -Wait
    } finally {
        Remove-Item -Force $optionFile
        $throwAway = $null
    }
    # Test VM only: trust local TCP connections so no password is ever needed.
    $hba = Join-Path "$PostgresPrefix\data" 'pg_hba.conf'
    $rules = Get-Content $hba | Where-Object { $_ -notmatch '^\s*host\s+all\s+all\s+127\.0\.0\.1/32' }
    @('host all all 127.0.0.1/32 trust') + $rules | Set-Content -Path $hba -Encoding ASCII
    $service = Get-Service | Where-Object { $_.Name -like 'postgresql*' } | Select-Object -First 1
    Restart-Service -Name $service.Name -Force
    Write-Host "PostgreSQL service: $($service.Name)"
    & "$PostgresPrefix\bin\psql.exe" -h 127.0.0.1 -p $PostgresPort -U postgres -c 'select version()'
}
Write-Host 'Prerequisites installed. Open a NEW PowerShell window so PATH changes apply.'
