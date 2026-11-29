# arp-dc, step 2 (after the reboot of step 1): an enterprise root certification authority, whose domain controller
# certificate turns LDAPS on (RNF-002, DEC-137 item 1); host records for the two servers; test users and groups.
# The users' passwords are random and go only to the private drop container, for the scenario scripts of the
# servers (DEC-154 items 3 and 4); nothing here prints them.
Import-Module ActiveDirectory
Step 'certification authority'
Install-WindowsFeature ADCS-Cert-Authority -IncludeManagementTools | Select-Object Success | Format-List | Out-String
Install-AdcsCertificationAuthority -CAType EnterpriseRootCa -CACommonName 'ARP Test Root CA' -KeyLength 3072 -HashAlgorithmName SHA256 -ValidityPeriod Years -ValidityPeriodUnits 2 -Force | Select-Object ErrorString | Format-List | Out-String
Step 'domain controller certificate'
certutil.exe -pulse | Out-Null
$deadline = (Get-Date).AddMinutes(10)
do {
    Start-Sleep -Seconds 15
    $dcCert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.EnhancedKeyUsageList.ObjectId -contains '1.3.6.1.5.5.7.3.1' -and $_.Issuer -like '*ARP Test Root CA*' }
} until ($dcCert -or (Get-Date) -gt $deadline)
if (-not $dcCert) { throw 'no domain controller certificate was issued' }
$dcCert | Select-Object Subject, NotAfter | Format-List | Out-String
Step 'root certificate to the drop'
$root = Get-ChildItem Cert:\LocalMachine\Root | Where-Object Subject -like 'CN=ARP Test Root CA*' | Select-Object -First 1
Export-Certificate -Cert $root -FilePath "$Work\arp-root.cer" -Type CERT | Out-Null
Set-DropFile 'pki/arp-root.cer' "$Work\arp-root.cer"
Step 'host records'
Add-DnsServerResourceRecordA -ZoneName 'arp.test' -Name 'arp-a' -IPv4Address '10.42.1.11' -ErrorAction SilentlyContinue
Add-DnsServerResourceRecordA -ZoneName 'arp.test' -Name 'arp-b' -IPv4Address '10.42.1.12' -ErrorAction SilentlyContinue
Resolve-DnsName arp-b.arp.test | Select-Object Name, IPAddress | Format-Table | Out-String
Step 'users and groups'
$ou = New-ADOrganizationalUnit -Name 'AutomatRPA Test' -Path 'DC=arp,DC=test' -PassThru -ErrorAction SilentlyContinue
if (-not $ou) { $ou = Get-ADOrganizationalUnit -Filter "Name -eq 'AutomatRPA Test'" }
$outer = New-ADGroup -Name 'ARP Operators' -GroupScope Global -Path $ou.DistinguishedName -PassThru
$inner = New-ADGroup -Name 'ARP Night Shift' -GroupScope Global -Path $ou.DistinguishedName -PassThru
Add-ADGroupMember -Identity $outer -Members $inner
$users = [ordered]@{}
foreach ($name in 'arp-alice', 'arp-bob') {
    $password = New-TestPassword
    New-ADUser -Name $name -SamAccountName $name -UserPrincipalName "$name@arp.test" -GivenName $name -Path $ou.DistinguishedName `
        -AccountPassword (ConvertTo-SecureString $password -AsPlainText -Force) -Enabled $true -PasswordNeverExpires $true
    $users[$name] = $password
}
# arp-alice is an operator through a nested group (tokenGroups, DEC-137 item 3); arp-bob is in no product group.
Add-ADGroupMember -Identity $inner -Members 'arp-alice'
$users['operators_sid'] = $outer.SID.Value
$users | ConvertTo-Json | Set-Content -Encoding ascii "$Work\ad-users.json"
Set-DropFile 'secrets/ad-users.json' "$Work\ad-users.json"
Remove-Item "$Work\ad-users.json"
Get-ADUser -Filter * -SearchBase $ou.DistinguishedName | Select-Object SamAccountName, Enabled | Format-Table | Out-String
"operators group SID: $($outer.SID.Value)"
Step 'LDAPS'
$client = [Net.Sockets.TcpClient]::new('arp-dc.arp.test', 636)
$ssl = [Net.Security.SslStream]::new($client.GetStream(), $false)
$ssl.AuthenticateAsClient('arp-dc.arp.test')
"LDAPS: $($ssl.SslProtocol), certificate $($ssl.RemoteCertificate.Subject)"
$ssl.Dispose(); $client.Dispose()
