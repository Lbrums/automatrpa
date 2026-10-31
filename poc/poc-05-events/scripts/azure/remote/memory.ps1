# Replaces the suite's last step (memory) with the corrected bench: waits for the suite to reach it, stops
# the suite, swaps in the new bench and host, runs the one-hour memory scenario and marks the run done.
$ErrorActionPreference = 'Stop'
$body = @'
$ErrorActionPreference = 'Continue'; $ProgressPreference = 'SilentlyContinue'
$R = 'C:\poc-results\{{VM}}'
function Log($m) { "$(Get-Date -Format o) $m" | Add-Content "$R\suite.log" }
while (-not (Select-String -Path "$R\suite.log" -Pattern 'bench memory' -Quiet)) { Start-Sleep 10 }
Stop-ScheduledTask poc05-suite
Get-Process bench, Poc.Events -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 3
Log 'memory step replaced by the corrected bench (session kept alive by user activity)'
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc05.zip -UseBasicParsing
Remove-Item -Recurse -Force C:\poc-dl\new -ErrorAction SilentlyContinue
Expand-Archive C:\poc-dl\poc05.zip -DestinationPath C:\poc-dl\new -Force
foreach ($d in 'host', 'bench') { Remove-Item -Recurse -Force "C:\poc\$d"; Copy-Item -Recurse "C:\poc-dl\new\poc\$d" "C:\poc\$d" }
Remove-Item -Recurse -Force "$R\memory", "$R\memory.txt" -ErrorAction SilentlyContinue
Log 'bench memory (corrected)'
& C:\poc\bench\bench.exe --host C:\poc\host\Poc.Events.exe --web C:\poc\web --db C:\poc\data\poc05.db --out "$R\memory" --label "{{VM}}-memory" --minutes {{MINUTES}} --streams 50 --scenarios memory *>> "$R\memory.txt"
Get-Content "$R\memory.txt" | Select-String '^(PASS|FAIL)' | ForEach-Object { Log $_.Line }
Log 'suite done'
'done' | Set-Content C:\poc-results\done.txt
'@
$body | Set-Content C:\poc\memory-run.ps1 -Encoding UTF8
$task = 'poc05-memory'
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\poc\memory-run.ps1') -User SYSTEM -RunLevel Highest `
  -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 3)) | Out-Null
Start-ScheduledTask $task
"memory watcher started on {{VM}}"
