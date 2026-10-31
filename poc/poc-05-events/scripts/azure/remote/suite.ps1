# Writes the suite (with this run's settings) to disk and starts it as a SYSTEM scheduled task, because a
# run-command call is limited to 90 minutes. collect.ps1 reports progress and uploads the results.
$ErrorActionPreference = 'Stop'
$body = @'
$ErrorActionPreference = 'Continue'; $ProgressPreference = 'SilentlyContinue'
$R = 'C:\poc-results\{{VM}}'
New-Item -ItemType Directory -Force $R | Out-Null
Copy-Item C:\poc-results\environment.json $R -ErrorAction SilentlyContinue
$env:Path = "C:\tools\node-v{{NODE_VERSION}}-win-x64;$env:Path"
function Log($m) { "$(Get-Date -Format o) $m" | Add-Content "$R\suite.log" }
function Bench($label, [string[]]$more) {
  Log "bench $label $more"
  & C:\poc\bench\bench.exe --host C:\poc\host\Poc.Events.exe --web C:\poc\web --db C:\poc\data\poc05.db --out "$R\$label" --label "{{VM}}-$label" @more *>> "$R\$label.txt"
  Get-Content "$R\$label.txt" | Select-String '^(PASS|FAIL)' | ForEach-Object { Log $_.Line }
}

# Browsers run as a standard local user: Edge does not start as SYSTEM. Fresh random password, never stored.
$user = 'pocrunner'
$pw = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 28 | ForEach-Object { [char]$_ }) + 'Aa1!'
$secure = ConvertTo-SecureString $pw -AsPlainText -Force
if (Get-LocalUser $user -ErrorAction SilentlyContinue) { Set-LocalUser $user -Password $secure } else { New-LocalUser $user -Password $secure -PasswordNeverExpires | Out-Null }
Add-LocalGroupMember -Group 'Performance Log Users' -Member $user -ErrorAction SilentlyContinue
icacls C:\poc /grant "${user}:(OI)(CI)M" /T /Q | Out-Null
icacls C:\pw-browsers /grant "${user}:(OI)(CI)RX" /T /Q | Out-Null
icacls C:\poc-results /grant "${user}:(OI)(CI)M" /T /Q | Out-Null

function Browsers($label, $base, $browsers) {
  $out = "$R\$label"; New-Item -ItemType Directory -Force $out | Out-Null
  Log "browsers $label $browsers via $base"
  $serve = Start-Process C:\poc\bench\bench.exe -ArgumentList "serve --host C:\poc\host\Poc.Events.exe --web C:\poc\web --db C:\poc\data\poc05.db --out $out --seconds 600 --hold 49" -PassThru -NoNewWindow -RedirectStandardOutput "$out\serve.txt" -RedirectStandardError "$out\serve-err.txt"
  Start-Sleep 12
  @"
@echo off
set PATH=C:\tools\node-v{{NODE_VERSION}}-win-x64;%PATH%
set PLAYWRIGHT_BROWSERS_PATH=C:\pw-browsers
set BASE_URL=$base
set CONTROL_URL=https://127.0.0.1:5443
set BROWSERS=$browsers
set RESULTS=$out
set LATENCY_SECONDS=60
cd /d C:\poc\browser-tests
call npx playwright test > $out\playwright.txt 2>&1
echo playwright exit %ERRORLEVEL% > $out\exit.txt
"@ | Set-Content C:\poc\run-pw.cmd -Encoding ascii
  $task = 'poc05-playwright'
  Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
  Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute cmd.exe -Argument '/c C:\poc\run-pw.cmd') -User "$env:COMPUTERNAME\$user" -Password $pw `
    -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 30)) | Out-Null
  Start-ScheduledTask $task
  Start-Sleep 5
  $deadline = (Get-Date).AddMinutes(25)
  while ((Get-ScheduledTask $task).State -eq 'Running' -and (Get-Date) -lt $deadline) { Start-Sleep 10 }
  Unregister-ScheduledTask $task -Confirm:$false
  Stop-Process -Id $serve.Id -Force -ErrorAction SilentlyContinue
  Get-Process Poc.Events -ErrorAction SilentlyContinue | Stop-Process -Force
  Log ((Get-Content "$out\exit.txt" -ErrorAction SilentlyContinue) -join ' ')
  (Get-Content "$out\playwright.txt" -ErrorAction SilentlyContinue | Select-String '(passed|failed|flaky)\b') | ForEach-Object { Log ($_.Line -replace '\x1b\[[0-9;]*m', '') }
}

Import-Module WebAdministration
function IisVariant($v) {
  # Cumulative: ARR defaults -> bufferChunkedResponses off -> plus responseBufferLimit 0 -> plus dynamic
  # compression -> plus text/event-stream excluded from compression.
  $apphost = 'MACHINE/WEBROOT/APPHOST'
  $appcmd = "$env:windir\system32\inetsrv\appcmd.exe"
  & $appcmd set config -section:system.webServer/proxy /bufferChunkedResponses:$(if ($v -eq 'default') { 'true' } else { 'false' }) /commit:apphost | Out-Null
  if ($v -in 'default', 'chunked-off') { Remove-WebConfigurationProperty -PSPath $apphost -Filter 'system.webServer/proxy' -Name responseBufferLimit -ErrorAction SilentlyContinue }
  else { Set-WebConfigurationProperty -PSPath $apphost -Filter 'system.webServer/proxy' -Name responseBufferLimit -Value 0 }
  Set-WebConfigurationProperty -PSPath $apphost -Location automatrpa -Filter 'system.webServer/urlCompression' -Name doDynamicCompression -Value ($v -like 'compression*')
  $f = 'system.webServer/httpCompression/dynamicTypes'
  Remove-WebConfigurationProperty -PSPath $apphost -Filter $f -Name '.' -AtElement @{ mimeType = 'text/event-stream' } -ErrorAction SilentlyContinue
  if ($v -eq 'compression-excluded') { Add-WebConfigurationProperty -PSPath $apphost -Filter $f -Name '.' -AtIndex 0 -Value @{ mimeType = 'text/event-stream'; enabled = 'False' } }
  Restart-WebAppPool DefaultAppPool -ErrorAction SilentlyContinue
  Start-Sleep 3
  $p = Get-WebConfiguration -PSPath $apphost -Filter 'system.webServer/proxy'
  Log "iis variant $v bufferChunkedResponses=$($p.bufferChunkedResponses) responseBufferLimit=$($p.responseBufferLimit) dynamic=$($v -like 'compression*')"
  (Get-WebConfiguration -PSPath $apphost -Filter "$f/add" | ForEach-Object { "$($_.mimeType)=$($_.enabled)" }) -join ' ' | Set-Content "$R\iis-$v-dynamicTypes.txt"
}

Log 'suite start'
Bench 'kestrel' @('--seconds', '{{SECONDS}}', '--scenarios', 'latency,reconnect,restart,slow,auth,injection,logs,idle')
Browsers 'browser-kestrel' 'https://127.0.0.1:5443' 'msedge,firefox'
foreach ($v in 'default', 'chunked-off', 'chunked-off-limit0', 'compression', 'compression-excluded') {
  IisVariant $v
  Bench "iis-$v" @('--base', 'https://localhost:8443', '--seconds', '60', '--streams', '20', '--idle-seconds', '100', '--scenarios', 'latency,idle')
}
Bench 'iis-compression-excluded-noheartbeat' @('--base', 'https://localhost:8443', '--heartbeat', '300', '--idle-seconds', '150', '--scenarios', 'idle')
Browsers 'browser-iis' 'https://localhost:8443' 'msedge'
Bench 'memory' @('--minutes', '{{MINUTES}}', '--streams', '50', '--scenarios', 'memory')
Log 'suite done'
'done' | Set-Content C:\poc-results\done.txt
'@
$body | Set-Content C:\poc\suite-run.ps1 -Encoding UTF8
Remove-Item C:\poc-results\done.txt -ErrorAction SilentlyContinue
$task = 'poc05-suite'
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\poc\suite-run.ps1') -User SYSTEM -RunLevel Highest `
  -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 4)) | Out-Null
Start-ScheduledTask $task
"suite started on {{VM}}"
