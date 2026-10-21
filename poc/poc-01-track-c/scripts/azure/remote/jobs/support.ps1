<#
  PoC-01 Track C support machine (run as SYSTEM through launch.ps1): Python,
  then the test web application and simulated API as a start-up task.
#>
param([string] $Version, [string] $PythonVersion = '3.13.16')
$ErrorActionPreference = 'Stop'
$scripts = 'C:\poc\src\scripts\windows'
if (-not (Test-Path C:\poc\prereqs.done)) {
    & "$scripts\Install-Prerequisites.ps1" -PythonVersion $PythonVersion
    Set-Content C:\poc\prereqs.done (Get-Date).ToString('o')
}
& "$scripts\Start-SupportServer.ps1" -Port 8080
