# arp-b (or arp-a), finding V-3 (RF-018, RNF-002): the core takes a TLS certificate from a PFX that Export-PfxCertificate
# wrote from the machine store, signed by a throwaway CA trusted on this server only, and serves the API with it.
# Run after srv-9 or any scenario that left the installation set up. Set $Version before this script.
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Cli = "C:\Program Files\AutomatRPA\$Version\cli\AutomatRpa.Cli.exe"
$pfx = "$Work\v3-server.pfx"

Step 'a PFX of the test CA, set as the core certificate'
$password = New-ServerPfx $Name $Fqdn $pfx
$set = Invoke-Cli @('tls', 'set-certificate', '--tls-pfx', $pfx) @($password)
Remove-Item $pfx
Assert-Cli $set 'tls set-certificate --tls-pfx'
# The core serves a new certificate from its next start.
Restart-Service AutomatRpaCore
Start-Sleep -Seconds 20
Assert-Cli (Invoke-Cli @('admin', 'status')) 'admin status'
$request = [Net.HttpWebRequest]::Create("https://$($Fqdn):8443/api/v1/health/live")
$response = $request.GetResponse()
"GET /health/live -> $([int]$response.StatusCode), certificate issued by $($request.ServicePoint.Certificate.Issuer)"
if ($request.ServicePoint.Certificate.Issuer -notlike "*ARP $Name Test Server CA*") { throw 'the core does not serve the certificate of the PFX' }
$response.Close()
