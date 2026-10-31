# Extra IIS round with the configuration that works (bufferChunkedResponses off, responseBufferLimit 0,
# no dynamic compression): bench latency and idle with and without heartbeat, then the browser tests.
# Reuses the functions of the suite already on the VM; runs as a SYSTEM task and marks done at the end.
$ErrorActionPreference = 'Stop'
$body = @'
$ErrorActionPreference = 'Continue'; $ProgressPreference = 'SilentlyContinue'
$text = Get-Content C:\poc\suite-run.ps1 -Raw
Invoke-Expression $text.Substring(0, $text.IndexOf("Log 'suite start'"))
Log 'iis final round start'
IisVariant 'chunked-off-limit0'
Bench 'iis-final' @('--base', 'https://localhost:8443', '--seconds', '60', '--streams', '20', '--idle-seconds', '100', '--scenarios', 'latency,idle')
Bench 'iis-final-noheartbeat' @('--base', 'https://localhost:8443', '--heartbeat', '300', '--idle-seconds', '150', '--scenarios', 'idle')
Browsers 'browser-iis-final' 'https://localhost:8443' 'msedge,firefox'
Log 'iis final round done'
'done' | Set-Content C:\poc-results\done.txt
'@
Remove-Item C:\poc-results\done.txt, C:\poc-results\{{VM}}.zip -ErrorAction SilentlyContinue
$body | Set-Content C:\poc\iis-final-run.ps1 -Encoding UTF8
$task = 'poc05-iis-final'
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\poc\iis-final-run.ps1') -User SYSTEM -RunLevel Highest `
  -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 1)) | Out-Null
Start-ScheduledTask $task
"iis final round started on {{VM}}"
