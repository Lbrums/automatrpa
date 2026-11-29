# arp-a, scenario W-4 (RF-019, CA-019.8, DEC-137): the core logs people in from Active Directory over LDAPS. The
# administrator grants the operator role to the group "ARP Operators"; arp-alice is in it only through the nested
# group "ARP Night Shift", so her role comes from tokenGroups. arp-bob is in no product group, and a wrong password
# is refused. The passwords come from the private drop container and are never printed. Set $Version before this script.
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Root = "C:\Program Files\AutomatRPA\$Version"
$Cli = "$Root\cli\AutomatRpa.Cli.exe"
$ApiBase = "https://$($Fqdn):8443/api/v1"
Clear-DnsClientCache

$local = Get-DropJson "secrets/$Name.json"
$ad = Get-DropJson 'secrets/ad-users.json'

Step 'directory set'
Assert-Cli (Invoke-Cli @('directory', 'set', '--host', 'arp-dc.arp.test', '--base-dn', 'DC=arp,DC=test', '--domain', 'arp.test')) 'directory set'
Assert-Cli (Invoke-Cli @('directory', 'show')) 'directory show'

Step 'grant the operator role to ARP Operators'
$admin = Open-ApiSession $local.admin $local.adminPassword
"admin login -> $($admin.Status)"
if ($admin.Status -ne 200) { throw 'the administrator could not log in' }
$grant = Invoke-Api 'POST' 'role-grants' @{ groupSid = $ad.operators_sid; role = 'operator' } $admin.Session $admin.Csrf
"role grant -> $($grant.Status) $($grant.Body | ConvertTo-Json -Compress)"
if ($grant.Status -notin 201, 409) { throw 'the grant was refused' }

Step 'arp-alice, operator through the nested group'
$alice = Open-ApiSession 'arp-alice' $ad.'arp-alice'
"arp-alice login -> $($alice.Status), roles $($alice.Body.roles | ConvertTo-Json -Compress), second factor '$($alice.Body.secondFactor)'"
$runs = Invoke-Api 'GET' 'runs?limit=1' $null $alice.Session
"arp-alice GET /runs -> $($runs.Status)"
$users = Invoke-Api 'GET' 'users' $null $alice.Session
"arp-alice GET /users -> $($users.Status) (an operator does not manage people)"

Step 'arp-bob, in no product group'
$bob = Open-ApiSession 'arp-bob' $ad.'arp-bob'
"arp-bob login -> $($bob.Status), roles $($bob.Body.roles | ConvertTo-Json -Compress) $($bob.Body.code)"
if ($bob.Status -eq 200) { "arp-bob GET /runs -> $((Invoke-Api 'GET' 'runs?limit=1' $null $bob.Session).Status)" }

Step 'wrong password'
$wrong = Open-ApiSession 'arp-alice' ('x' + $ad.'arp-alice')
"arp-alice with a wrong password -> $($wrong.Status) $($wrong.Body.code)"
if ($wrong.Status -eq 200) { throw 'a wrong password logged in' }

Step 'audit'
$audit = Invoke-Api 'GET' 'audit/events?limit=12' $null $admin.Session
foreach ($row in $audit.Body.items) { "$($row.at) $($row.action) $($row.result) $($row.actor.label) $($row.target.id)" }
