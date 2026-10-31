# Quick check before the long suite: 15 s of latency direct, through IIS with the default ARR buffer and with it off.
$ProgressPreference = 'SilentlyContinue'
Import-Module WebAdministration
$o = 'C:\poc-results\smoke'
foreach ($case in @(@('direct', 'https://127.0.0.1:5443', 4194304), @('iis-default', 'https://localhost:8443', 4194304), @('iis-nobuffer', 'https://localhost:8443', 0))) {
  Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/proxy' -Name responseBufferLimit -Value $case[2]
  Restart-WebAppPool DefaultAppPool -ErrorAction SilentlyContinue; Start-Sleep 2
  & C:\poc\bench\bench.exe --host C:\poc\host\Poc.Events.exe --web C:\poc\web --db C:\poc\data\smoke.db --out "$o\$($case[0])" --base $case[1] --seconds 15 --streams 10 --scenarios latency 2>&1 | Select-Object -Last 1
}
