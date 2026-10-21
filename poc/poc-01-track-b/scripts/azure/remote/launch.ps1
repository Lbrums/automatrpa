# Starts a long job (jobs\{{JOB}}.ps1) as a one-time SYSTEM scheduled task so it
# survives the end of the run-command call. Output: C:\poc\jobs\{{JOB}}.log,
# exit code: C:\poc\jobs\{{JOB}}.exit.
$ErrorActionPreference = 'Stop'
$job = '{{JOB}}'
$script = "C:\poc\src\scripts\azure\remote\jobs\$job.ps1"
if (-not (Test-Path $script)) { throw "missing $script" }
Remove-Item -ErrorAction SilentlyContinue "C:\poc\jobs\$job.exit", "C:\poc\jobs\$job.log"
$wrapper = "C:\poc\jobs\$job-run.ps1"
@"
`$ErrorActionPreference = 'Continue'
# A terminating error (e.g. native stderr turned into an error by PowerShell 5.1
# under 'Stop') must still be logged and must still produce an exit file.
try {
    & '$script' -Version {{VERSION}} {{ARGS}} *>&1 | Out-File -FilePath 'C:\poc\jobs\$job.log' -Encoding utf8 -Append
    `$code = if (`$?) { 0 } else { 1 }
    if (`$LASTEXITCODE) { `$code = `$LASTEXITCODE }
} catch {
    "TERMINATING ERROR: `$(`$_ | Out-String)`n`$(`$_.ScriptStackTrace)" | Out-File -FilePath 'C:\poc\jobs\$job.log' -Encoding utf8 -Append
    `$code = 1
}
Set-Content -Path 'C:\poc\jobs\$job.exit' -Value `$code
"@ | Set-Content -Path $wrapper -Encoding utf8
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$wrapper`""
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 20) -AllowStartIfOnBatteries
Register-ScheduledTask -TaskName "poc-job-$job" -Action $action -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName "poc-job-$job"
"started poc-job-$job"
