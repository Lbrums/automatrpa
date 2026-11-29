# arp-a or arp-b, step 2: install one version of the release files from the drop, the way docs/operations/installation.md
# says (RNF-010): the core as a service, the initial setup, an agent with two slots enrolled with a one-time code.
# Set $Version before this script. The TLS certificate comes from a test authority made on this server and trusted
# here only; the administrator password, the recovery passphrase and the PFX password are random, go to the CLI on
# its standard input, and are kept only in the private drop container for the later scenarios (DEC-154 item 4).
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Root = "C:\Program Files\AutomatRPA\$Version"
$Cli = "$Root\cli\AutomatRpa.Cli.exe"

Clear-DnsClientCache

Step 'trust the test domain root'
Get-DropFile 'pki/arp-root.cer' "$Work\arp-root.cer"
Import-Certificate -FilePath "$Work\arp-root.cer" -CertStoreLocation Cert:\LocalMachine\Root | Select-Object Subject | Format-List | Out-String

Step "release files $Version"
Install-ReleaseFiles $Version $Root

Step 'TLS certificate'
$pfxPassword = New-ServerPfx $Name $Fqdn "$Work\server.pfx"

Step 'install core'
Assert-Cli (Invoke-Cli @('install', 'core', '--binary', "$Root\core\AutomatRpa.Core.Host.exe")) 'install core'
Step 'setup'
$secrets = [ordered]@{ admin = 'arp-admin'; adminPassword = (New-TestPassword); recoveryPassphrase = (New-TestPassword); pfxPassword = $pfxPassword }
$secrets | ConvertTo-Json | Set-Content -Encoding ascii "$Work\secrets.json"
Set-DropFile "secrets/$Name.json" "$Work\secrets.json"
Remove-Item "$Work\secrets.json"
Remove-Item -ErrorAction SilentlyContinue "$Work\recovery.key"
$setup = Invoke-Cli @('setup', '--name', "arp-$Name", '--mode', 'production', '--admin', 'arp-admin', '--tls-pfx', "$Work\server.pfx", '--recovery-key-out', "$Work\recovery.key") `
    @($secrets.adminPassword, $secrets.recoveryPassphrase, $pfxPassword)
Assert-Cli $setup 'setup'
Set-DropFile "secrets/$Name-recovery.key" "$Work\recovery.key"
# The recovery key leaves the server once (ADR-012): only the private container keeps it.
Remove-Item "$Work\recovery.key"
Assert-Cli (Invoke-Cli @('admin', 'status')) 'admin status'

Step 'agent'
$code = Invoke-Cli @('agent', 'enrollment-code', '--environment', 'production')
if ($code.Code -ne 0) { Assert-Cli $code 'enrollment code' }
"enrollment code issued ($($code.Err))"
Assert-Cli (Invoke-Cli @('install', 'agent', '--binary', "$Root\agent\AutomatRpa.Agent.exe", '--slots', '2', '--python', 'C:\Program Files\Python312\python.exe')) 'install agent'
Assert-Cli (Invoke-Cli @('agent', 'enroll', '--core', "https://$($Fqdn):7443", '--name', "agent-$Name") @($code.Out)) 'agent enroll'
Start-Sleep -Seconds 15
Assert-Cli (Invoke-Cli @('slot', 'status')) 'slot status'
Get-Service AutomatRpaCore, AutomatRpaAgent | Select-Object Name, Status | Format-Table | Out-String
