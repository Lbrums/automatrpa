# PoC-08 phase 2: restore on a clean server (CA-018.4, RNF-015). This VM restores the vault backup another VM
# made in phase 1, with that VM's recovery file and passphrase, as the local administrator; then the core's
# service must open it and see the same values (compared by SHA-256), and a standard user must not.
$VM = '{{VM}}'; $ResultsUrl = '{{RESULTS_URL}}'; $ExchangeUrl = '{{EXCHANGE_URL}}'; $From = '{{FROM}}'
. C:\poc\scripts\common.ps1
$R = "C:\poc-results\$VM-restore"; New-Item -ItemType Directory -Force $R | Out-Null
Remove-Item "$R\*" -Recurse -Force -ErrorAction SilentlyContinue
$pwA = Set-PocUser 'pocadm' $true
$pwU = Set-PocUser 'pocuser' $false
$d = "C:\poc\inst\restored-$From"
if (Test-Path $d) { Remove-Item -Recurse -Force $d }
New-Item -ItemType Directory -Force $d | Out-Null
Get-Blob $ExchangeUrl "vault-$From.db" "$d\vault.db"
Get-Blob $ExchangeUrl "recovery-$From.pem" "C:\poc\out\pocadm\recovery-$From.pem"
Get-Blob $ExchangeUrl "hashes-$From.json" "$R\origin-hashes.json"
Log "restoring the vault of $From on $VM"

Invoke-Service "probe --dir $d" 'probe-before-restore' | Out-Null
Invoke-As pocadm $pwA $true "restore --dir $d --recovery-key C:\poc\out\pocadm\recovery-$From.pem --protector cng --service PocCore" 'adm-restore-wrong-pass' 'wrong-passphrase-poc08-x' | Out-Null
Invoke-As pocadm $pwA $true "restore --dir $d --recovery-key C:\poc\out\pocadm\recovery-$From.pem --protector cng --service PocCore" 'adm-restore' $FakePass | Out-Null
Invoke-Service "hashes --dir $d" 'hashes-restored' | Out-Null
Invoke-As pocuser $pwU $false "probe --dir $d" 'probe-restored-user' | Out-Null
Invoke-Service "rotate --dir $d" 'rotate-restored' | Out-Null

$origin = (Get-Content "$R\origin-hashes.json" -Raw | ConvertFrom-Json).hashes
$restored = (Get-Content "$R\hashes-restored.json" -Raw | ConvertFrom-Json).hashes
$same = ($origin | ConvertTo-Json -Compress) -eq ($restored | ConvertTo-Json -Compress)
[ordered]@{ from = $From; to = $VM; same_values = $same; count = @($origin.PSObject.Properties).Count } | ConvertTo-Json | Set-Content "$R\restore-compare.json"
Log "restore compare: same=$same"
$zip = "C:\poc-results\$VM-restore.zip"; Compress-Archive "$R\*" $zip -Force; Put-Blob $ResultsUrl "$VM-restore.zip" $zip
Get-Content "$R\run.log"
