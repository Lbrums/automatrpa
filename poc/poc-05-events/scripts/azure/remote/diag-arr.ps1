# Shows that ARR forwards the stream once bufferChunkedResponses is off (F-1 in FINDINGS.md).
$ProgressPreference = 'SilentlyContinue'
$appcmd = "$env:windir\system32\inetsrv\appcmd.exe"
& $appcmd set config -section:system.webServer/proxy /bufferChunkedResponses:false /cache.enabled:true /commit:apphost | Out-String
Import-Module WebAdministration; Restart-WebAppPool DefaultAppPool; Start-Sleep 2
Get-Process Poc.Events, bench -ErrorAction SilentlyContinue | Stop-Process -Force
$h = Start-Process C:\poc\host\Poc.Events.exe -ArgumentList '--web C:\poc\web --db C:\poc\data\diag.db --control' -PassThru -WindowStyle Hidden
Start-Sleep 4
Set-Location C:\poc-results
curl.exe -sk -c cj.txt -X POST 'https://localhost:8443/api/v1/session' -H 'content-type: application/json' -d '{\"user\":\"u01\"}' -o NUL
curl.exe -skN -b cj.txt --max-time 8 'https://localhost:8443/api/v1/events' -D hdr.txt -o body.txt -w "events %{http_code} bytes %{size_download} first-byte %{time_starttransfer}s`n"
Get-Content hdr.txt
Stop-Process -Id $h.Id -Force
