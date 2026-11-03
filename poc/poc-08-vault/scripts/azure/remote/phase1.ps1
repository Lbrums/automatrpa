# PoC-08 phase 1 on each VM (ADR-012 "Validação"): who can unwrap the master key under each protector (CNG,
# TPM, DPAPI machine, DPAPI user of the service), export attempts, rotation by the core, moving to the TPM,
# then the suite with a CNG and a TPM protector. A backup and its recovery file go to the exchange container,
# to be restored on another VM in phase 2 (a clean server, CA-018.4).
$VM = '{{VM}}'; $ResultsUrl = '{{RESULTS_URL}}'; $ExchangeUrl = '{{EXCHANGE_URL}}'
New-Item -ItemType Directory -Force C:\poc-dl, C:\poc-results | Out-Null
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc08.zip -UseBasicParsing
if (Get-Service PocCore -ErrorAction SilentlyContinue) { sc.exe delete PocCore | Out-Null; Start-Sleep 2 }
if (Test-Path C:\poc) { Remove-Item -Recurse -Force C:\poc }
Expand-Archive C:\poc-dl\poc08.zip -DestinationPath C:\ -Force
. C:\poc\scripts\common.ps1
Remove-Item "$R\*" -Recurse -Force -ErrorAction SilentlyContinue
Log 'phase 1 on {{VM}}'

sc.exe create PocCore binPath= "C:\poc\cli\arp-vault-poc.exe service" obj= "NT SERVICE\PocCore" start= demand type= own | Out-Null
# Vault directory deliberately writable by Users (SQLite in WAL mode needs to write -shm even to read), so
# that each refusal below comes from the protector and not from the file ACL. The product restricts the
# file to the service and SYSTEM too: defense in depth.
New-Item -ItemType Directory -Force C:\poc\inst, C:\poc\out\svc | Out-Null
icacls C:\poc\inst /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "NT SERVICE\PocCore:(OI)(CI)M" "Users:(OI)(CI)M" /Q | Out-Null
icacls C:\poc\out\svc /grant "NT SERVICE\PocCore:(OI)(CI)M" /Q | Out-Null
$pwA = Set-PocUser 'pocadm' $true
$pwU = Set-PocUser 'pocuser' $false

function Probe-All($dir, $tag) {
  Invoke-Service "probe --dir $dir" "probe-$tag-service" | Out-Null
  Invoke-As pocuser $pwU $false "probe --dir $dir" "probe-$tag-user" | Out-Null
  Invoke-As pocadm $pwA $true "probe --dir $dir" "probe-$tag-admin" | Out-Null
  Invoke-System "probe --dir $dir" "probe-$tag-system" | Out-Null
}
function Fill($dir, $n) {
  for ($i = 1; $i -le $n; $i++) { Invoke-System "put --dir $dir --id s-$i --env production --kind text" "put-$i" "FAKE-SECRET-{{VM}}-$i-$([guid]::NewGuid().ToString('N'))" | Out-Null }
}

# ---- A: CNG software KSP (recommended option), set up by the administrator's CLI
Invoke-As pocadm $pwA $true "init --dir C:\poc\inst\cng --protector cng --service PocCore --recovery-out C:\poc\out\pocadm\recovery-cng.pem" 'adm-init-cng' $FakePass | Out-Null
Fill 'C:\poc\inst\cng' 5
Probe-All 'C:\poc\inst\cng' 'cng'
Invoke-Service 'get --dir C:\poc\inst\cng --id s-1' 'get-cng-service' | Out-Null
Invoke-As pocuser $pwU $false 'get --dir C:\poc\inst\cng --id s-1' 'get-cng-user' | Out-Null
Invoke-System 'exports --dir C:\poc\inst\cng' 'exports-cng' | Out-Null
& certutil -csp "Microsoft Software Key Storage Provider" -key 2>&1 | Select-String 'AutomatRPA' | Set-Content "$R\certutil-keys.txt"
Invoke-Service 'hashes --dir C:\poc\inst\cng' 'hashes-before-rotation' | Out-Null
Invoke-Service 'rotate --dir C:\poc\inst\cng' 'rotate-cng-service' | Out-Null
Invoke-As pocadm $pwA $true 'rotate --dir C:\poc\inst\cng' 'rotate-cng-admin' | Out-Null
Invoke-Service 'hashes --dir C:\poc\inst\cng' 'hashes-after-rotation' | Out-Null

# Backup by the core and recovery file for phase 2 on another VM.
Invoke-Service 'backup --dir C:\poc\inst\cng --out C:\poc\out\svc\backup' 'backup-cng' | Out-Null
Put-Blob $ExchangeUrl "vault-{{VM}}.db" 'C:\poc\out\svc\backup\vault.db'
Put-Blob $ExchangeUrl "recovery-{{VM}}.pem" 'C:\poc\out\pocadm\recovery-cng.pem'
Copy-Item "C:\poc\out\svc\hashes-after-rotation.json" "C:\poc\out\svc\hashes-{{VM}}.json"
Put-Blob $ExchangeUrl "hashes-{{VM}}.json" "C:\poc\out\svc\hashes-{{VM}}.json"
Log 'exchange uploaded'

# ---- Moving the vault to the TPM: the administrator adds a pending protector, the core activates it and
# deletes the old CNG key.
$tpm = Get-Tpm
$tpm | Select-Object TpmPresent, TpmReady, ManufacturerIdTxt, ManufacturerVersion | ConvertTo-Json | Set-Content "$R\tpm.json"
if ($tpm.TpmPresent -and $tpm.TpmReady) {
  Invoke-As pocadm $pwA $true 'protector-add --dir C:\poc\inst\cng --protector tpm --service PocCore' 'adm-protector-add-tpm' | Out-Null
  Invoke-Service 'protector-activate --dir C:\poc\inst\cng --retire-others' 'protector-activate-service' | Out-Null
  Probe-All 'C:\poc\inst\cng' 'tpm'
  Invoke-Service 'hashes --dir C:\poc\inst\cng' 'hashes-on-tpm' | Out-Null
  & certutil -csp "Microsoft Software Key Storage Provider" -key 2>&1 | Select-String 'AutomatRPA' | Set-Content "$R\certutil-keys-after-tpm.txt"
}

# ---- B: DPAPI machine scope (control): any local account that can read the file unwraps the key
Invoke-System "init --dir C:\poc\inst\dpapim --protector dpapi-machine --recovery-out C:\poc\out\svc\recovery-dpapim.pem" 'init-dpapi-machine' $FakePass | Out-Null
Probe-All 'C:\poc\inst\dpapim' 'dpapi-machine'

# ---- C: DPAPI user scope of the service's virtual account (set up inside the service)
Invoke-Service "init --dir C:\poc\inst\dpapiu --protector dpapi-user --recovery-out C:\poc\out\svc\recovery-dpapiu.pem" 'init-dpapi-user' $FakePass | Out-Null
Probe-All 'C:\poc\inst\dpapiu' 'dpapi-user'

# ---- Suite as SYSTEM, which the key's DACL admits
cmd /c "$cli suite --protector cng --service PocCore --work C:\poc\work-cng --secrets 1000 > $R\suite-cng.json 2> $R\suite-cng.log"
Log "suite cng: $((Get-Content "$R\suite-cng.log" | Select-String '^FAIL').Count) failures"
cmd /c "$cli suite --protector cng --service PocCore --work C:\poc\work-cng10k --secrets 10000 > $R\suite-cng-10000.json 2> $R\suite-cng-10000.log"
Log "suite cng 10000: $((Get-Content "$R\suite-cng-10000.log" | Select-String '^FAIL').Count) failures"
if ($tpm.TpmPresent -and $tpm.TpmReady) {
  cmd /c "$cli suite --protector tpm --service PocCore --work C:\poc\work-tpm --secrets 1000 > $R\suite-tpm.json 2> $R\suite-tpm.log"
  Log "suite tpm: $((Get-Content "$R\suite-tpm.log" | Select-String '^FAIL').Count) failures"
}

$os = Get-CimInstance Win32_OperatingSystem
[ordered]@{
  vm = '{{VM}}'; os = "$($os.Caption) $($os.Version)"; cpus = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
  memory_gb = [math]::Round($os.TotalVisibleMemorySize / 1MB, 1); tpm = "$($tpm.ManufacturerIdTxt) $($tpm.ManufacturerVersion)"
} | ConvertTo-Json | Set-Content "$R\environment.json"
Upload-Results 'phase1'
Get-Content "$R\run.log"
