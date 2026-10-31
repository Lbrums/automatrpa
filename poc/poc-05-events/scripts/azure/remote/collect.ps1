# Reports progress; once the suite is done, zips C:\poc-results\{{VM}} and uploads it as {{VM}}.zip.
$ProgressPreference = 'SilentlyContinue'
$R = 'C:\poc-results\{{VM}}'
if (-not (Test-Path C:\poc-results\done.txt)) { Get-Content "$R\suite.log" -Tail 3 -ErrorAction SilentlyContinue; 'running'; exit 0 }
Compress-Archive "$R\*" "C:\poc-results\{{VM}}.zip" -Force
$u = '{{RESULTS_URL}}'; $i = $u.IndexOf('?')
Invoke-WebRequest -Method Put -Uri ($u.Substring(0, $i) + '/{{VM}}.zip' + $u.Substring($i)) -InFile "C:\poc-results\{{VM}}.zip" -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -UseBasicParsing | Out-Null
'uploaded'
