# arp-dc, step 1: a test forest arp.test with DNS, then a reboot (DEC-154). The directory services restore password
# is random and thrown away: the test domain is disposable.
Step 'features'
# The certification authority is added after the promotion: its role installed beforehand fails the prerequisites.
if ((Get-WindowsFeature ADCS-Cert-Authority).Installed) { Uninstall-WindowsFeature ADCS-Cert-Authority | Out-Null }
Install-WindowsFeature AD-Domain-Services -IncludeManagementTools | Select-Object Success, RestartNeeded | Format-List | Out-String
Step 'forest'
$dsrm = ConvertTo-SecureString (New-TestPassword) -AsPlainText -Force
Import-Module ADDSDeployment
Install-ADDSForest -DomainName 'arp.test' -DomainNetbiosName 'ARP' -SafeModeAdministratorPassword $dsrm -InstallDns -Force -NoRebootOnCompletion -WarningAction SilentlyContinue | Select-Object Status, Message | Format-List | Out-String
Step 'reboot in 20 s'
shutdown.exe /r /t 20 /c 'arp.test forest' /d p:4:2
