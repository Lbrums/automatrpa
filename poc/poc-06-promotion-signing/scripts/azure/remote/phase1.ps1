# PoC-06 phase 1 on each VM, as an origin (development) installation: ADR-010 validation items 2 and 7.
# CNG machine key created by the local administrator's CLI, used by the core's service account, refused to a
# standard user; export attempts; packages signed by the service; rotation; TPM when the VM has one; then the
# suite (items 1, 3, 4, 5, 8) with a CNG key. Packages and public keys go to the exchange container.
$VM = '{{VM}}'; $ResultsUrl = '{{RESULTS_URL}}'; $ExchangeUrl = '{{EXCHANGE_URL}}'
New-Item -ItemType Directory -Force C:\poc-dl, C:\poc-results | Out-Null
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc06.zip -UseBasicParsing
if (Get-Service PocCore -ErrorAction SilentlyContinue) { sc.exe delete PocCore | Out-Null; Start-Sleep 2 }
if (Test-Path C:\poc) { Remove-Item -Recurse -Force C:\poc }
Expand-Archive C:\poc-dl\poc06.zip -DestinationPath C:\ -Force
. C:\poc\scripts\common.ps1
Remove-Item "$R\*" -Recurse -Force -ErrorAction SilentlyContinue
Log "phase 1 on {{VM}}"

# The core's service: a virtual account (NT SERVICE\PocCore), no password, not an administrator.
sc.exe create PocCore binPath= "C:\poc\cli\arp-poc.exe service" obj= "NT SERVICE\PocCore" start= demand type= own | Out-Null
# Installation data: SYSTEM and Administrators full, the service modify, users read (so that a standard
# user's refusal below comes from the key's DACL, not from the files).
New-Item -ItemType Directory -Force C:\poc\inst, C:\poc\out\svc | Out-Null
icacls C:\poc\inst /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "NT SERVICE\PocCore:(OI)(CI)M" "Users:(OI)(CI)RX" /Q | Out-Null
icacls C:\poc\out\svc /grant "NT SERVICE\PocCore:(OI)(CI)M" /Q | Out-Null
$pwA = Set-PocUser 'pocadm' $true
$pwU = Set-PocUser 'pocuser' $false

# Origin installation and key, by the administrator's CLI (RF-018).
Invoke-As pocadm $pwA $true "init --inst C:\poc\inst\dev --name dev-{{VM}} --mode development" 'adm-init' | Out-Null
Invoke-As pocadm $pwA $true "project --out C:\poc\src3 --flow-version 3" 'adm-project3' | Out-Null
Invoke-As pocadm $pwA $true "project --out C:\poc\src4 --flow-version 4" 'adm-project4' | Out-Null
Invoke-As pocadm $pwA $true "key create --inst C:\poc\inst\dev --provider cng" 'adm-key-create'
Invoke-As pocadm $pwA $true "key export-public --inst C:\poc\inst\dev --out C:\poc\out\pocadm\origin-{{VM}}-k1.json" 'adm-export-public-k1' | Out-Null

# Who can use the key (item 2).
Invoke-Service "key probe --inst C:\poc\inst\dev" 'probe-service'
Invoke-As pocuser $pwU $false "key probe --inst C:\poc\inst\dev" 'probe-user'
Invoke-As pocadm $pwA $true "key probe --inst C:\poc\inst\dev" 'probe-admin'
& $cli key probe --inst C:\poc\inst\dev | Set-Content "$R\probe-system.json"; Log 'as SYSTEM probe-system'
& certutil -csp "Microsoft Software Key Storage Provider" -key 2>&1 | Select-String 'AutomatRPA' | Set-Content "$R\certutil-keys.txt"

# Signing is the service's job; the others must fail to sign.
Invoke-Service "export --inst C:\poc\inst\dev --src C:\poc\src3 --out C:\poc\out\svc\pkg-{{VM}}-k1.zip" 'export-service-k1'
Invoke-As pocuser $pwU $false "export --inst C:\poc\inst\dev --src C:\poc\src3 --out C:\poc\out\pocuser\pkg.zip" 'export-user'
Invoke-As pocadm $pwA $true "export --inst C:\poc\inst\dev --src C:\poc\src3 --out C:\poc\out\pocadm\pkg.zip" 'export-admin'

# Rotation (item 5 on CNG): new key by the administrator, old key deletion attempted by the same CLI.
Invoke-As pocadm $pwA $true "key rotate --inst C:\poc\inst\dev" 'adm-key-rotate'
Invoke-As pocadm $pwA $true "key export-public --inst C:\poc\inst\dev --out C:\poc\out\pocadm\origin-{{VM}}-k2.json" 'adm-export-public-k2' | Out-Null
Invoke-Service "export --inst C:\poc\inst\dev --src C:\poc\src4 --out C:\poc\out\svc\pkg-{{VM}}-k2.zip" 'export-service-k2'
Invoke-Service "key probe --inst C:\poc\inst\dev" 'probe-service-k2' | Out-Null

# TPM (optional): Trusted Launch VMs expose a vTPM.
$tpm = Get-Tpm
$tpm | Select-Object TpmPresent, TpmReady, ManufacturerIdTxt, ManufacturerVersion | ConvertTo-Json | Set-Content "$R\tpm.json"
if ($tpm.TpmPresent -and $tpm.TpmReady) {
  Invoke-As pocadm $pwA $true "init --inst C:\poc\inst\devtpm --name devtpm-{{VM}} --mode development" 'adm-init-tpm' | Out-Null
  Invoke-As pocadm $pwA $true "project --out C:\poc\src5 --flow-version 5" 'adm-project5' | Out-Null
  Invoke-As pocadm $pwA $true "key create --inst C:\poc\inst\devtpm --provider tpm" 'adm-key-create-tpm'
  Invoke-As pocadm $pwA $true "key export-public --inst C:\poc\inst\devtpm --out C:\poc\out\pocadm\origin-{{VM}}-tpm.json" 'adm-export-public-tpm' | Out-Null
  Invoke-Service "key probe --inst C:\poc\inst\devtpm" 'probe-service-tpm'
  Invoke-As pocuser $pwU $false "key probe --inst C:\poc\inst\devtpm" 'probe-user-tpm' | Out-Null
  Invoke-Service "export --inst C:\poc\inst\devtpm --src C:\poc\src5 --out C:\poc\out\svc\pkg-{{VM}}-tpm.zip" 'export-service-tpm'
}
Copy-Item C:\poc\inst\dev\audit.jsonl "$R\dev-audit.jsonl"

# Exchange: packages and public keys for the other VMs (phase 2) and for the external check on Linux.
foreach ($f in (Get-ChildItem C:\poc\out\svc\pkg-*.zip) + (Get-ChildItem C:\poc\out\pocadm\origin-*.json) + (Get-ChildItem C:\poc\out\pocadm\origin-*.pem)) {
  Put-Blob $ExchangeUrl $f.Name $f.FullName
}
Log 'exchange uploaded'

# Suite with a CNG key (as SYSTEM: the key's DACL grants SYSTEM), and with the TPM when present.
& C:\poc\suite\suite.exe --provider cng --work C:\poc\work-cng --out "$R\suite-cng" --measure-runs 5 --label '{{VM}}-cng' | Select-Object -Last 1 | ForEach-Object { Log "suite cng: $($_.Substring(0, [Math]::Min(60, $_.Length)))" }
if ($tpm.TpmPresent -and $tpm.TpmReady) {
  & C:\poc\suite\suite.exe --provider tpm --work C:\poc\work-tpm --out "$R\suite-tpm" --measure-runs 3 --label '{{VM}}-tpm' | Select-Object -Last 1 | ForEach-Object { Log "suite tpm: $($_.Substring(0, [Math]::Min(60, $_.Length)))" }
}

$os = Get-CimInstance Win32_OperatingSystem
[ordered]@{
  vm = '{{VM}}'; os = "$($os.Caption) $($os.Version)"; cpus = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
  memory_gb = [math]::Round($os.TotalVisibleMemorySize / 1MB, 1); tpm = "$($tpm.ManufacturerIdTxt) $($tpm.ManufacturerVersion)"
} | ConvertTo-Json | Set-Content "$R\environment.json"
Upload-Results 'phase1'
Get-Content "$R\run.log"
