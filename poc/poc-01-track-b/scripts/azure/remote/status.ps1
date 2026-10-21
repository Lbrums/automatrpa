# Prints the state of every job and of the reboot series.
$os = Get-CimInstance Win32_OperatingSystem
"$($os.Caption) build $($os.BuildNumber); up since $($os.LastBootUpTime.ToUniversalTime().ToString('u'))"
foreach ($log in Get-ChildItem C:\poc\jobs\*.log -ErrorAction SilentlyContinue) {
    $name = $log.BaseName
    $exit = if (Test-Path "C:\poc\jobs\$name.exit") { "exit=$((Get-Content "C:\poc\jobs\$name.exit").Trim())" } else { 'running' }
    "== $name ($exit)"
    Get-Content $log -Tail {{TAIL}} | ForEach-Object { if ($_.Length -gt 220) { $_.Substring(0, 220) } else { $_ } }
}
$task = Get-ScheduledTask -TaskName 'AutomatOS-PoC-RebootCycle' -ErrorAction SilentlyContinue
"reboot task: $(if ($task) { $task.State } else { 'not registered' })"
foreach ($csv in Get-ChildItem C:\poc\runs\*\reboot.csv -ErrorAction SilentlyContinue) {
    "== $($csv.FullName): $((Get-Content $csv).Count - 1) rows"
    Get-Content $csv -Tail 2 | ForEach-Object { $_.Substring(0, [Math]::Min(220, $_.Length)) }
}
