# Turns HTTP/2 off in http.sys (affects IIS only; Kestrel has its own HTTP/2) and restarts the VM.
New-ItemProperty -Path HKLM:\SYSTEM\CurrentControlSet\Services\HTTP\Parameters -Name EnableHttp2Tls -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path HKLM:\SYSTEM\CurrentControlSet\Services\HTTP\Parameters -Name EnableHttp2Cleartext -Value 0 -PropertyType DWord -Force | Out-Null
'http.sys HTTP/2 disabled; restarting'
Start-Process powershell.exe -ArgumentList '-NoProfile -Command "Start-Sleep 5; Restart-Computer -Force"' -WindowStyle Hidden
