# Third round, after noh2.ps1 and the restart: IIS (bufferChunkedResponses off, no compression) with HTTP/2
# off in http.sys; bench with the default client (it offers HTTP/2 and falls back), then Edge and Firefox.
$ErrorActionPreference = 'Stop'
$body = @'
$ErrorActionPreference = 'Continue'; $ProgressPreference = 'SilentlyContinue'
$text = Get-Content C:\poc\suite-run.ps1 -Raw
Invoke-Expression $text.Substring(0, $text.IndexOf("Log 'suite start'"))
$R = 'C:\poc-results\{{VM}}\round3'; New-Item -ItemType Directory -Force $R | Out-Null
Log "round 3 start EnableHttp2Tls=$((Get-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\HTTP\Parameters).EnableHttp2Tls)"
IisVariant 'chunked-off'
Bench 'iis-noh2' @('--base', 'https://localhost:8443', '--seconds', '60', '--streams', '20', '--idle-seconds', '100', '--scenarios', 'latency,idle')
Browsers 'browser-iis-noh2' 'https://localhost:8443' 'msedge,firefox'
Log 'round 3 done'
'done' | Set-Content C:\poc-results\done.txt
'@
Remove-Item C:\poc-results\done.txt, C:\poc-results\{{VM}}.zip -ErrorAction SilentlyContinue
$body | Set-Content C:\poc\round3-run.ps1 -Encoding UTF8
$task = 'poc05-round3'
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\poc\round3-run.ps1') -User SYSTEM -RunLevel Highest `
  -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 1)) | Out-Null
Start-ScheduledTask $task
"round 3 started on {{VM}}"
