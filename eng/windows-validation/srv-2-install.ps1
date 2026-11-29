# arp-a or arp-b, step 2: install one version of the release files from the drop, the way docs/operations/installation.md
# says (RNF-010): the core as a service, the initial setup, an agent with two slots enrolled with a one-time code.
# Set $Version before this script. The TLS certificate comes from a test authority made on this server and trusted
# here only; the administrator password, the recovery passphrase and the PFX password are random, go to the CLI on
# its standard input, and are kept only in the private drop container for the later scenarios (DEC-154 item 4).
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Root = "C:\Program Files\AutomatRPA\$Version"
$Cli = "$Root\cli\AutomatRpa.Cli.exe"

function Invoke-Cli([string[]] $Arguments, [string[]] $Lines = @()) {
    $info = [Diagnostics.ProcessStartInfo]::new($Cli)
    $info.Arguments = ($Arguments | ForEach-Object { if ($_ -match '[\s"]') { '"' + $_.Replace('"', '\"') + '"' } else { $_ } }) -join ' '
    $info.RedirectStandardInput = $true; $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $process = [Diagnostics.Process]::Start($info)
    foreach ($line in $Lines) { $process.StandardInput.WriteLine($line) }
    $process.StandardInput.Close()
    $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    [pscustomobject]@{ Code = $process.ExitCode; Out = $out.Result.Trim(); Err = $err.Result.Trim() }
}

function Assert-Cli($Result, [string] $What) {
    "$What -> exit $($Result.Code)"
    if ($Result.Out) { $Result.Out }
    if ($Result.Err) { "stderr: $($Result.Err)" }
    if ($Result.Code -ne 0) { throw "$What failed" }
}

Step 'trust the test domain root'
Get-DropFile 'pki/arp-root.cer' "$Work\arp-root.cer"
Import-Certificate -FilePath "$Work\arp-root.cer" -CertStoreLocation Cert:\LocalMachine\Root | Select-Object Subject | Format-List | Out-String

Step "release files $Version"
$drop = "$Work\drop-$Version"
New-Item -ItemType Directory -Force -Path $drop | Out-Null
Get-DropFile "$Version/SHA256SUMS" "$drop\SHA256SUMS"
foreach ($line in Get-Content "$drop\SHA256SUMS") {
    $hash, $file = $line -split '  ', 2
    if ($file -notlike '*.zip') { continue }
    Get-DropFile "$Version/$file" "$drop\$file"
    if ((Get-FileHash -Algorithm SHA256 "$drop\$file").Hash.ToLowerInvariant() -ne $hash) { throw "$file does not match SHA256SUMS" }
    $part = ($file -split '-')[1]
    Expand-Archive -Force -Path "$drop\$file" -DestinationPath "$Root\$part"
    "$file ok -> $Root\$part"
}

Step 'TLS certificate'
$ca = New-SelfSignedCertificate -Subject "CN=ARP $Name Test Server CA" -KeyUsage CertSign, CRLSign -TextExtension '2.5.29.19={critical}{text}ca=true' `
    -KeyAlgorithm ECDSA_nistP256 -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(30)
$server = New-SelfSignedCertificate -Subject "CN=$Fqdn" -DnsName $Fqdn, $Name -Signer $ca -KeyAlgorithm ECDSA_nistP256 -KeyExportPolicy Exportable `
    -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.1' -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(30)
Export-Certificate -Cert $ca -FilePath "$Work\server-ca.cer" -Type CERT | Out-Null
Import-Certificate -FilePath "$Work\server-ca.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
Set-DropFile "pki/$Name-server-ca.cer" "$Work\server-ca.cer"
$pfxPassword = New-TestPassword
Export-PfxCertificate -Cert $server -FilePath "$Work\server.pfx" -Password (ConvertTo-SecureString $pfxPassword -AsPlainText -Force) | Out-Null
"server certificate $($server.Thumbprint) for $Fqdn"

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
