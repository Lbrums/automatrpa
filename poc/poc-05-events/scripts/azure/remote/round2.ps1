# Second round: IIS matrix with the client forced to HTTP/1.1 (the first round used HTTP/2 everywhere and
# every variant buffered), IIS with HTTP/2 disabled on the binding, and the browser tests again after the
# page fixes (favicon, Date.now). Reuses the suite's functions on the VM; marks done at the end.
$ErrorActionPreference = 'Stop'
$body = @'
$ErrorActionPreference = 'Continue'; $ProgressPreference = 'SilentlyContinue'
$text = Get-Content C:\poc\suite-run.ps1 -Raw
Invoke-Expression $text.Substring(0, $text.IndexOf("Log 'suite start'"))
$R = 'C:\poc-results\{{VM}}\round2'; New-Item -ItemType Directory -Force $R | Out-Null
Log 'round 2 start'
$iis = @('--base', 'https://localhost:8443', '--seconds', '30', '--streams', '20', '--idle-seconds', '40')
foreach ($v in 'default', 'chunked-off', 'chunked-off-limit0', 'compression', 'compression-excluded') {
  IisVariant $v
  Bench "iis-h1-$v" ($iis + @('--http1', '--scenarios', 'latency,idle'))
}
IisVariant 'chunked-off-limit0'
Bench 'iis-h1-noheartbeat' @('--base', 'https://localhost:8443', '--http1', '--heartbeat', '300', '--idle-seconds', '150', '--scenarios', 'idle')
Bench 'iis-h2' ($iis + @('--scenarios', 'latency,idle'))
# HTTP/2 off on the IIS binding (sslFlags DisableHTTP2 = 4): browsers then use HTTP/1.1 to IIS.
$binding = "system.applicationHost/sites/site[@name='automatrpa']/bindings/binding[@protocol='https']"
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $binding -Name sslFlags -Value 4
Start-Sleep 3
Log "binding sslFlags=$((Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $binding -Name sslFlags))"
Bench 'iis-noh2' @('--base', 'https://localhost:8443', '--seconds', '60', '--streams', '20', '--idle-seconds', '100', '--scenarios', 'latency,idle')
Browsers 'browser-iis-noh2' 'https://localhost:8443' 'msedge,firefox'
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $binding -Name sslFlags -Value 0
Browsers 'browser-kestrel' 'https://127.0.0.1:5443' 'msedge,firefox'
Log 'round 2 done'
'done' | Set-Content C:\poc-results\done.txt
'@
$body | Set-Content C:\poc\round2-run.ps1 -Encoding UTF8
$task = 'poc05-round2'
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\poc\round2-run.ps1') -User SYSTEM -RunLevel Highest `
  -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 1)) | Out-Null
# Waits for the running IIS final round to finish before swapping files and starting.
while ((Get-ScheduledTask poc05-iis-final -ErrorAction SilentlyContinue).State -eq 'Running') { Start-Sleep 10 }
Remove-Item C:\poc-results\done.txt, C:\poc-results\{{VM}}.zip -ErrorAction SilentlyContinue
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc05.zip -UseBasicParsing
Remove-Item -Recurse -Force C:\poc-dl\new -ErrorAction SilentlyContinue
Expand-Archive C:\poc-dl\poc05.zip -DestinationPath C:\poc-dl\new -Force
foreach ($d in 'host', 'bench', 'web') { Remove-Item -Recurse -Force "C:\poc\$d"; Copy-Item -Recurse "C:\poc-dl\new\poc\$d" "C:\poc\$d" }
Copy-Item -Recurse -Force C:\poc-dl\new\poc\browser-tests\tests C:\poc\browser-tests\
Start-ScheduledTask $task
"round 2 started on {{VM}}"
