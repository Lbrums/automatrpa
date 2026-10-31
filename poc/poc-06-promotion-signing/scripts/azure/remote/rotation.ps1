# PoC-06 rotation follow-up: phase 1 showed that the administrator's CLI cannot delete the retired key,
# because the key's DACL does not let it open the key. Tries DACL variants to find who can delete a retired
# key without being able to sign with it: an Administrators ACE with delete only, or delete for the service.
$VM = '{{VM}}'; $ResultsUrl = '{{RESULTS_URL}}'
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc06.zip -UseBasicParsing
Remove-Item C:\poc-new -Recurse -Force -ErrorAction SilentlyContinue
Expand-Archive C:\poc-dl\poc06.zip -DestinationPath C:\poc-new -Force
Copy-Item C:\poc-new\poc\cli\* C:\poc\cli -Recurse -Force
Copy-Item C:\poc-new\poc\scripts\* C:\poc\scripts -Recurse -Force
. C:\poc\scripts\common.ps1
$R = "C:\poc-results\$VM\rotation{{ROUND}}"; New-Item -ItemType Directory -Force $R | Out-Null
Log "rotation on $VM"
$pwA = Set-PocUser 'pocadm' $true
# Round 1: default (service GR), admin-delete (Administrators SD), service-delete (service GR+SD).
# Round 2: service full control, Administrators delete + read control + write DAC.
# Round 3: service full control only, with the export-policy change attempted by the probe.
$variants = if ('{{ROUND}}' -eq '3') { @(
  @{ n = 'service-full-policy'; svc = 'GA'; adm = '' }
) } elseif ('{{ROUND}}' -eq '2') { @(
  @{ n = 'service-full'; svc = 'GA'; adm = '' },
  @{ n = 'admin-sd-rc-wd'; svc = 'GR'; adm = 'SDRCWD' }
) } else { @(
  @{ n = 'default'; svc = 'GR'; adm = '' },
  @{ n = 'admin-delete'; svc = 'GR'; adm = 'SD' },
  @{ n = 'service-delete'; svc = 'GRSD'; adm = '' }
) }
foreach ($v in $variants) {
  $inst = "C:\poc\inst\rot-$($v.n)"
  Remove-Item $inst -Recurse -Force -ErrorAction SilentlyContinue
  $rights = "--service-rights $($v.svc)" + $(if ($v.adm) { " --admin-rights $($v.adm)" } else { '' })
  Invoke-As pocadm $pwA $true "init --inst $inst --name rot-$($v.n) --mode development" "rot-$($v.n)-init" | Out-Null
  Invoke-As pocadm $pwA $true "key create --inst $inst --provider cng $rights" "rot-$($v.n)-create" | Out-Null
  Invoke-As pocadm $pwA $true "key probe --inst $inst" "rot-$($v.n)-probe-admin" | Out-Null
  Invoke-Service "key probe --inst $inst" "rot-$($v.n)-probe-service" | Out-Null
  Invoke-As pocadm $pwA $true "key rotate --inst $inst $rights" "rot-$($v.n)-rotate" | Out-Null
  Invoke-Service "key delete-retired --inst $inst" "rot-$($v.n)-delete-by-service" | Out-Null
  Invoke-As pocadm $pwA $true "key delete-retired --inst $inst" "rot-$($v.n)-delete-by-admin" | Out-Null
  Invoke-Service "key probe --inst $inst" "rot-$($v.n)-probe-service-new" | Out-Null
}
& certutil -csp "Microsoft Software Key Storage Provider" -key 2>&1 | Select-String 'AutomatRPA' | Set-Content "$R\certutil-keys-after.txt"
Get-ChildItem C:\poc\inst\rot-*\installation.json | ForEach-Object { Copy-Item $_ "$R\$($_.Directory.Name)-installation.json" }
$R = "C:\poc-results\$VM"
Upload-Results 'rotation{{ROUND}}'
