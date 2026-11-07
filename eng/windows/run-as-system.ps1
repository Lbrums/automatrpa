# Runs a command as SYSTEM through a one-off scheduled task and returns its output and exit code. The CI uses it
# for the tests that start attempts under slot accounts (ADR-006, rule 2): they need the right to replace a process
# token, which SYSTEM holds and the runner's administrator does not (F-2 of PoC-04). The runner's PATH and the
# variables in -Environment are passed on; nothing secret is.
param(
    [Parameter(Mandatory)] [string] $Command,
    [string[]] $Environment = @()
)
$ErrorActionPreference = 'Stop'

$name = 'arp-ci-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$log = Join-Path $env:RUNNER_TEMP "$name.log"
$code = Join-Path $env:RUNNER_TEMP "$name.code"
$script = Join-Path $env:RUNNER_TEMP "$name.cmd"

$lines = @('@echo off', "cd /d `"$((Get-Location).Path)`"")
foreach ($variable in 'PATH', 'DOTNET_ROOT', 'DOTNET_NOLOGO', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'TESTINGPLATFORM_TELEMETRY_OPTOUT', 'CI') {
    $value = [Environment]::GetEnvironmentVariable($variable)
    if ($value) { $lines += "set $variable=$value" }
}
foreach ($pair in $Environment) { $lines += "set $pair" }
$lines += "$Command > `"$log`" 2>&1"
# Redirection first: "echo 1> file" would read as a redirection of stream 1.
$lines += "> `"$code.tmp`" echo %ERRORLEVEL%"
$lines += "move /y `"$code.tmp`" `"$code`" > nul"
Set-Content -Path $script -Value $lines -Encoding ascii

$action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c `"$script`""
Register-ScheduledTask -TaskName $name -Action $action -User 'NT AUTHORITY\SYSTEM' -RunLevel Highest | Out-Null
try {
    Start-ScheduledTask -TaskName $name
    $deadline = (Get-Date).AddMinutes(20)
    while (-not (Test-Path $code)) {
        if ((Get-Date) -gt $deadline) { throw "the command did not finish in 20 minutes" }
        Start-Sleep -Seconds 2
    }
}
finally {
    Unregister-ScheduledTask -TaskName $name -Confirm:$false
    if (Test-Path $log) { Get-Content $log }
}
exit [int](Get-Content $code).Trim()
