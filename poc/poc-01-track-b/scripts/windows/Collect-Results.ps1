<#
.SYNOPSIS
  Packs the results of one round (CSV, environment, parameters, stdout, logs)
  into a zip to send back for analysis. Certificates and databases are left out.
  Pending - run on Windows.
#>
param([Parameter(Mandatory)] [string] $WorkDir, [Parameter(Mandatory)] [string] $OutZip)
$ErrorActionPreference = 'Stop'
$stage = Join-Path $env:TEMP ("poc-results-{0}" -f [guid]::NewGuid())
New-Item -ItemType Directory -Path $stage | Out-Null
Get-ChildItem $WorkDir -File -Include *.csv, *.json, *.txt -Recurse |
    Where-Object { $_.FullName -notlike '*\certs\*' -and $_.FullName -notlike '*\agents\*' } |
    Copy-Item -Destination $stage
if (Test-Path (Join-Path $WorkDir 'logs')) { Copy-Item (Join-Path $WorkDir 'logs') -Destination (Join-Path $stage 'logs') -Recurse }
Compress-Archive -Path "$stage\*" -DestinationPath $OutZip -Force
Remove-Item -Recurse -Force $stage
Write-Host "results: $OutZip"
