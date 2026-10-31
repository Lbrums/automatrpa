# Reports suite progress; once both profiles finished, zips the results and uploads them as {{VM}}.zip.
$ProgressPreference = 'SilentlyContinue'
$done = Test-Path C:\poc-results\suite-done.txt
"state: $((Get-ScheduledTask arpoc04-suite -ErrorAction SilentlyContinue).State) done=$done"
Get-Content C:\poc-results\suite-m2-stdout.txt -ErrorAction SilentlyContinue | Select-Object -Last 10
Get-Content C:\poc-results\suite-m0-stdout.txt -ErrorAction SilentlyContinue | Select-Object -Last 4
if ($done) {
    Get-Content C:\poc-results\suite-m2-exit.txt, C:\poc-results\suite-m0-exit.txt -ErrorAction SilentlyContinue
    Get-ChildItem C:\arp\work\attempts -ErrorAction SilentlyContinue | Measure-Object | ForEach-Object { "attempt dirs left: $($_.Count)" } | Tee-Object C:\poc-results\leftovers.txt
    Get-Process -IncludeUserName -ErrorAction SilentlyContinue | Where-Object { $_.UserName -like '*arpslot*' } | Select-Object Id,ProcessName,UserName | Out-String | Set-Content C:\poc-results\slot-processes.txt
    Compress-Archive C:\poc-results\* "C:\poc\{{VM}}.zip" -Force
    $u = '{{RESULTS_URL}}'; $i = $u.IndexOf('?')
    Invoke-WebRequest -Method Put -Uri ($u.Substring(0, $i) + '/{{VM}}.zip' + $u.Substring($i)) -InFile "C:\poc\{{VM}}.zip" `
        -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -UseBasicParsing | Out-Null
    'uploaded'
}
