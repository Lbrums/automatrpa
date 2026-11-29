# arp-b, scenario W-5 part 2 and W-7 (RNF-015, CA-018.4, ADR-012 decision 6, ADR-013 rule 7, ADR-010): restore the
# backup of arp-a on another server, as docs/operations/backup-restore.md section 2 says. The core is installed but
# never set up here; the restore runs with the core service in maintenance mode, with the recovery key of arp-a and
# its passphrase on the standard input. Then the TLS certificate of this server, a promotion key in the TPM, a
# rotation of the master key and an agent enrolled again. Set $Version before this script.
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Root = "C:\Program Files\AutomatRPA\$Version"
$Cli = "$Root\cli\AutomatRpa.Cli.exe"
$ApiBase = "https://$($Fqdn):8443/api/v1"
Clear-DnsClientCache

Step 'trust the test domain root'
Get-DropFile 'pki/arp-root.cer' "$Work\arp-root.cer"
Import-Certificate -FilePath "$Work\arp-root.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
Step "release files $Version"
Install-ReleaseFiles $Version $Root
Step 'TLS certificate of this server'
$pfxPassword = New-ServerPfx $Name $Fqdn "$Work\server.pfx"
@{ pfxPassword = $pfxPassword } | ConvertTo-Json | Set-Content -Encoding ascii "$Work\secrets.json"
Set-DropFile "secrets/$Name.json" "$Work\secrets.json"
Remove-Item "$Work\secrets.json"

Step 'install core (no setup)'
Assert-Cli (Invoke-Cli @('install', 'core', '--binary', "$Root\core\AutomatRpa.Core.Host.exe")) 'install core'
$status = Invoke-Cli @('admin', 'status'); "admin status before the restore -> exit $($status.Code) $($status.Out) $($status.Err)"

Step 'restore outside maintenance mode is refused'
$origin = Get-DropJson 'secrets/arp-a.json'
Get-DropFile 'secrets/arp-a-recovery.key' "$Work\arp-a-recovery.key"
Get-DropFile 'backups/arp-a.zip' "$Work\arp-a.zip"
$refused = Invoke-Cli @('backup', 'restore', '--from', "$Work\arp-a.zip", '--recovery-key', "$Work\arp-a-recovery.key") @($origin.recoveryPassphrase)
"restore in normal mode -> exit $($refused.Code) $($refused.Err)"
if ($refused.Code -eq 0) { throw 'a restore ran outside maintenance mode' }

Step 'wrong passphrase is refused'
$wrong = Invoke-Cli @('backup', 'restore', '--from', "$Work\arp-a.zip", '--recovery-key', "$Work\arp-a-recovery.key") @('x' + $origin.recoveryPassphrase)
"restore with a wrong passphrase -> exit $($wrong.Code) $($wrong.Err)"
if ($wrong.Code -eq 0) { throw 'a wrong passphrase restored' }

Step 'maintenance on, restore, maintenance off'
$timer = [Diagnostics.Stopwatch]::StartNew()
Assert-Cli (Invoke-Cli @('maintenance', 'on')) 'maintenance on'
(Get-CimInstance Win32_Service -Filter "Name='AutomatRpaCore'").PathName
Assert-Cli (Invoke-Cli @('backup', 'restore', '--from', "$Work\arp-a.zip", '--recovery-key', "$Work\arp-a-recovery.key") @($origin.recoveryPassphrase)) 'backup restore'
Remove-Item "$Work\arp-a-recovery.key", "$Work\arp-a.zip"
Assert-Cli (Invoke-Cli @('maintenance', 'off')) 'maintenance off'
(Get-CimInstance Win32_Service -Filter "Name='AutomatRpaCore'").PathName
Step 'TLS certificate, then restart'
Assert-Cli (Invoke-Cli @('tls', 'set-certificate', '--tls-pfx', "$Work\server.pfx") @($pfxPassword)) 'tls set-certificate'
Remove-Item "$Work\server.pfx"
Assert-Cli (Invoke-Cli @('maintenance', 'off')) 'maintenance off again'
"restore to operation took $([int]$timer.Elapsed.TotalSeconds) s"
Assert-Cli (Invoke-Cli @('admin', 'status')) 'admin status'

Step 'the restored installation answers'
$admin = Open-ApiSession $origin.admin $origin.adminPassword
"arp-admin of arp-a logs in on arp-b -> $($admin.Status)"
$check = Get-DropJson 'secrets/restore-check.json'
"arp-restore-check logs in on arp-b -> $((Open-ApiSession $check.username $check.password).Status)"
$ad = Get-DropJson 'secrets/ad-users.json'
$alice = Open-ApiSession 'arp-alice' $ad.'arp-alice'
"arp-alice (directory) logs in on arp-b -> $($alice.Status), roles $($alice.Body.roles | ConvertTo-Json -Compress)"
$audit = Invoke-Api 'GET' 'audit/events?action=admin.restore_backup&limit=5' $null $admin.Session
foreach ($row in $audit.Body.items) { "audit: $($row.at) $($row.action) $($row.result) $($row.actor.label) $($row.detail | ConvertTo-Json -Compress)" }

Step 'W-7 promotion key in the TPM'
Assert-Cli (Invoke-Cli @('promotion', 'key', 'create', '--provider', 'tpm')) 'promotion key create --provider tpm'
Assert-Cli (Invoke-Cli @('promotion', 'key', 'export', '--out', "$Work\promotion-$Name.pem")) 'promotion key export'
Get-Content "$Work\promotion-$Name.pem" | Select-Object -First 1

Step 'master key rotation on the restored vault'
Assert-Cli (Invoke-Cli @('vault', 'rotate-master-key')) 'vault rotate-master-key'

Step 'agent enrolled again'
$code = Invoke-Cli @('agent', 'enrollment-code', '--environment', 'production')
if ($code.Code -ne 0) { Assert-Cli $code 'enrollment code' }
"enrollment code issued ($($code.Err))"
Assert-Cli (Invoke-Cli @('install', 'agent', '--binary', "$Root\agent\AutomatRpa.Agent.exe", '--slots', '2', '--python', 'C:\Program Files\Python312\python.exe')) 'install agent'
Assert-Cli (Invoke-Cli @('agent', 'enroll', '--core', "https://$($Fqdn):7443", '--name', "agent-$Name") @($code.Out)) 'agent enroll'
Start-Sleep -Seconds 15
Assert-Cli (Invoke-Cli @('slot', 'status')) 'slot status'
$health = Invoke-Api 'GET' 'health' $null $admin.Session
"GET /health -> $($health.Status) $($health.Body | ConvertTo-Json -Depth 6 -Compress)"
Get-Service AutomatRpaCore, AutomatRpaAgent | Select-Object Name, Status | Format-Table | Out-String
