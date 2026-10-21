# Zips C:\poc\runs and C:\poc\jobs (no certificates, databases or agent work
# directories) and uploads it with the results write SAS.
$ErrorActionPreference = 'Stop'
$label = '{{LABEL}}'
$stage = "C:\poc\upload-$label"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Path $stage | Out-Null
robocopy C:\poc\runs "$stage\runs" /E /XD certs agents ledger /XF *.db *.db-wal *.db-shm *.pfx | Out-Null
robocopy C:\poc\jobs "$stage\jobs" *.log *.exit | Out-Null
$zip = "C:\poc\ws{{VERSION}}-$label.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path "$stage\*" -DestinationPath $zip
$base, $query = '{{RESULTS_URL}}' -split '\?', 2
$uri = "$base/ws{{VERSION}}-$label.zip?$query"
Invoke-WebRequest -Uri $uri -Method Put -InFile $zip -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -UseBasicParsing | Out-Null
"uploaded ws{{VERSION}}-$label.zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)"
Remove-Item -Recurse -Force $stage
