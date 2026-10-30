# Runs the Playwright suite (and the unit tests) on the VM and uploads the results as {{LABEL}}.zip.
#   BASE_URL, BROWSERS (chromium|msedge|firefox, comma separated), SPECS (optional filter), LABEL
$ProgressPreference = 'SilentlyContinue'
$env:Path = "C:\tools\node-v{{NODE_VERSION}}-win-x64;$env:Path"
$env:PLAYWRIGHT_BROWSERS_PATH = 'C:\pw-browsers'
$env:FLOWC = 'C:\poc\flowc\flowc.exe'
$env:BASE_URL = '{{BASE_URL}}'; $env:BROWSERS = '{{BROWSERS}}'; $env:RUNS = '{{RUNS}}'; $env:THROTTLE = '{{THROTTLE}}'
$web = 'C:\poc\poc-03-web-ui\web'; $res = 'C:\poc\poc-03-web-ui\results'; $out = "C:\poc-results\{{LABEL}}"
Set-Location $web
if (Test-Path $res) { Remove-Item -Recurse -Force $res }
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory -Force $out | Out-Null
cmd /c "npx vitest run 2>&1" | Out-File "$out\vitest.txt" -Encoding utf8
# Browsers run as a standard local user, as they would on a workstation: Edge does not start as SYSTEM
# (exit code 1002), and run-command runs as SYSTEM. The user gets a fresh random password that is never stored.
$user = 'pocrunner'
$pw = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 28 | ForEach-Object { [char]$_ }) + 'Aa1!'
$secure = ConvertTo-SecureString $pw -AsPlainText -Force
if (Get-LocalUser $user -ErrorAction SilentlyContinue) { Set-LocalUser $user -Password $secure } else { New-LocalUser $user -Password $secure -PasswordNeverExpires | Out-Null }
# Standard user; this built-in group holds "Log on as a batch job", needed for a scheduled task with a password.
Add-LocalGroupMember -Group 'Performance Log Users' -Member $user -ErrorAction SilentlyContinue
icacls C:\poc /grant "${user}:(OI)(CI)M" /T /Q | Out-Null
icacls C:\pw-browsers /grant "${user}:(OI)(CI)RX" /T /Q | Out-Null
icacls $out /grant "${user}:(OI)(CI)M" /Q | Out-Null
@"
@echo off
set PATH=C:\tools\node-v{{NODE_VERSION}}-win-x64;%PATH%
set PLAYWRIGHT_BROWSERS_PATH=C:\pw-browsers
set FLOWC=C:\poc\flowc\flowc.exe
set BASE_URL={{BASE_URL}}
set BROWSERS={{BROWSERS}}
set RUNS={{RUNS}}
set THROTTLE={{THROTTLE}}
cd /d $web
call npx playwright test {{SPECS}} > $out\playwright.txt 2>&1
echo playwright exit %ERRORLEVEL% > $out\exit.txt
"@ | Set-Content C:\poc\run-pw.cmd -Encoding ascii
$task = 'poc03-playwright'
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute cmd.exe -Argument '/c C:\poc\run-pw.cmd') -User "$env:COMPUTERNAME\$user" -Password $pw `
  -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 2)) | Out-Null
$pw = $null; $secure = $null
Start-ScheduledTask $task
Start-Sleep 5
$deadline = (Get-Date).AddMinutes(85)
while ((Get-ScheduledTask $task).State -eq 'Running' -and (Get-Date) -lt $deadline) { Start-Sleep 10 }
Unregister-ScheduledTask $task -Confirm:$false
Get-Content "$out\exit.txt" -ErrorAction SilentlyContinue
Copy-Item "$res\*" $out -ErrorAction SilentlyContinue
Copy-Item "$web\test-results\report-*.json" $out -ErrorAction SilentlyContinue
Copy-Item C:\poc\environment.json $out -ErrorAction SilentlyContinue
Compress-Archive "$out\*" "C:\poc-results\{{LABEL}}.zip" -Force
$u = '{{RESULTS_URL}}'; $i = $u.IndexOf('?')
Invoke-WebRequest -Method Put -Uri ($u.Substring(0, $i) + '/{{LABEL}}.zip' + $u.Substring($i)) -InFile "C:\poc-results\{{LABEL}}.zip" `
  -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -UseBasicParsing | Out-Null
(Get-Content "$out\vitest.txt" | Select-String 'Tests ') -replace '\x1b\[[0-9;]*m', ''
(Get-Content "$out\playwright.txt" | Select-String -NotMatch '^\s+(ok|✓)' | Select-Object -Last 25) -replace '\x1b\[[0-9;]*m', ''
