# Diagnoses the stream through IIS/ARR with curl: headers, bytes in 8 s, current proxy settings.
$ProgressPreference = 'SilentlyContinue'
Import-Module WebAdministration
Get-Process Poc.Events, bench -ErrorAction SilentlyContinue | Stop-Process -Force
$h = Start-Process C:\poc\host\Poc.Events.exe -ArgumentList '--web C:\poc\web --db C:\poc\data\diag.db --control' -PassThru -WindowStyle Hidden
Start-Sleep 4
Get-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/proxy' | Select-Object enabled, responseBufferLimit, timeout, preserveHostHeader | Format-List | Out-String
Set-Location C:\poc-results
foreach ($u in 'https://127.0.0.1:5443', 'https://localhost:8443', 'http://127.0.0.1:5080') {
  Remove-Item cj.txt, hdr.txt, body.txt -ErrorAction SilentlyContinue
  curl.exe -sk -c cj.txt -X POST "$u/api/v1/session" -H 'content-type: application/json' -d '{\"user\":\"u01\"}' -o NUL -w "login %{http_code}`n"
  curl.exe -skN -b cj.txt --max-time 8 "$u/api/v1/events" -D hdr.txt -o body.txt -w "events %{http_code} http%{http_version} bytes %{size_download}`n"
  "== $u"; Get-Content hdr.txt
}
Stop-Process -Id $h.Id -Force
