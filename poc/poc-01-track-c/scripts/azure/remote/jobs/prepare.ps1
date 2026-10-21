<#
  PoC-01 Track C measured server (run as SYSTEM through launch.ps1):
  prerequisites (.NET, Python, PostgreSQL), load-step packages, Chromium,
  W3 dataset, build, and the automated tests as a sanity check.
#>
param([string] $Version, [string] $PythonVersion = '3.13.16', [string] $PostgresInstallerUrl)
$ErrorActionPreference = 'Stop'
$scripts = 'C:\poc\src\scripts\windows'
function Step($name) { "[$((Get-Date).ToUniversalTime().ToString('u'))] === $name" }

Step 'prerequisites'
if (-not (Test-Path C:\poc\prereqs.done)) {
    & "$scripts\Install-Prerequisites.ps1" -PythonVersion $PythonVersion -PostgresInstallerUrl $PostgresInstallerUrl
    Set-Content C:\poc\prereqs.done (Get-Date).ToString('o')
}
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$env:DOTNET_ROOT = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Machine')

Step 'load prerequisites'
& "$scripts\Install-LoadPrerequisites.ps1"

Step 'build'
& "$scripts\Build.ps1"

# From here on, native stderr must not abort the job (Track B FINDINGS D-7).
$ErrorActionPreference = 'Continue'
Step 'tests'
New-Item -ItemType Directory -Force C:\poc\runs | Out-Null
& "$scripts\Invoke-Tests.ps1" -PgConnection 'Host=127.0.0.1;Port=5432;Username=postgres' -OutFile C:\poc\runs\test-results.txt
"tests exit code: $LASTEXITCODE"
& "$scripts\Get-Environment.ps1" -OutFile C:\poc\runs\environment.json | Out-Null
Step 'prepare finished'
