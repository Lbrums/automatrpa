# Reports run progress; once the run finished, zips the results and uploads them as {{VM}}.zip.
$ProgressPreference = 'SilentlyContinue'
$done = Test-Path C:\poc-results\run-exit.txt
"state: $((Get-ScheduledTask arpoc04-run -ErrorAction SilentlyContinue).State) done=$done"
Get-Content C:\poc-results\run-stdout.txt -ErrorAction SilentlyContinue | Select-Object -Last 12
if ($done) {
    Get-Content C:\poc-results\run-exit.txt
    Get-NetFirewallRule -DisplayName 'arpoc04-*' | Select-Object DisplayName, Enabled, Action | Format-Table | Out-String | Set-Content C:\poc-results\firewall-rules.txt
    Get-ChildItem C:\arp\work\attempts -ErrorAction SilentlyContinue | Measure-Object | ForEach-Object { "attempt dirs left: $($_.Count)" } | Tee-Object C:\poc-results\leftovers.txt
    Compress-Archive C:\poc-results\* "C:\poc\{{VM}}.zip" -Force
    $u = '{{RESULTS_URL}}'; $i = $u.IndexOf('?')
    Invoke-WebRequest -Method Put -Uri ($u.Substring(0, $i) + '/{{VM}}.zip' + $u.Substring($i)) -InFile "C:\poc\{{VM}}.zip" `
        -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -UseBasicParsing | Out-Null
    'uploaded'
}
