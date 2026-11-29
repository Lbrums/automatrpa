# arp-a, scenario W-6 (RNF-010, DEC-149, DEC-159): update the core and the agent from $Version to $NewVersion as
# docs/operations/installation.md section 5 says, then take the documented path back to $Version: maintenance mode,
# the backup made by the update restored with --replace, and the previous binary installed again. Set $Version and
# $NewVersion before this script.
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Old = "C:\Program Files\AutomatRPA\$Version"
$New = "C:\Program Files\AutomatRPA\$NewVersion"
$ApiBase = "https://$($Fqdn):8443/api/v1"
Clear-DnsClientCache
function Show-Services {
    Get-CimInstance Win32_Service -Filter "Name='AutomatRpaCore' or Name='AutomatRpaAgent'" | ForEach-Object { "$($_.Name) $($_.State): $($_.PathName)" }
}

Step "release files $NewVersion"
Install-ReleaseFiles $NewVersion $New
$Cli = "$New\cli\AutomatRpa.Cli.exe"
Show-Services

Step 'update core'
$before = "$Work\before-$NewVersion.zip"
Remove-Item -ErrorAction SilentlyContinue $before
Assert-Cli (Invoke-Cli @('update', 'core', '--binary', "$New\core\AutomatRpa.Core.Host.exe", '--backup-out', $before)) 'update core'
Step 'update agent'
Assert-Cli (Invoke-Cli @('update', 'agent', '--binary', "$New\agent\AutomatRpa.Agent.exe", '--drain-wait-min', '5')) 'update agent'
Start-Sleep -Seconds 15
Show-Services
Assert-Cli (Invoke-Cli @('admin', 'status')) 'admin status'
Assert-Cli (Invoke-Cli @('slot', 'status')) 'slot status'
$local = Get-DropJson "secrets/$Name.json"
$admin = Open-ApiSession $local.admin $local.adminPassword
"admin login after the update -> $($admin.Status)"
"GET /health -> $((Invoke-Api 'GET' 'health' $null $admin.Session).Status)"

Step "rollback to $Version"
Get-DropFile "secrets/$Name-recovery.key" "$Work\recovery.key"
Assert-Cli (Invoke-Cli @('maintenance', 'on')) 'maintenance on'
Assert-Cli (Invoke-Cli @('backup', 'restore', '--from', $before, '--recovery-key', "$Work\recovery.key", '--replace') @($local.recoveryPassphrase)) 'backup restore --replace'
Remove-Item "$Work\recovery.key"
$Cli = "$Old\cli\AutomatRpa.Cli.exe"
Assert-Cli (Invoke-Cli @('install', 'core', '--binary', "$Old\core\AutomatRpa.Core.Host.exe")) 'install core (previous binary)'
Start-Sleep -Seconds 10
Show-Services
Assert-Cli (Invoke-Cli @('admin', 'status')) 'admin status'
$admin = Open-ApiSession $local.admin $local.adminPassword
"admin login after the rollback -> $($admin.Status)"
"GET /health -> $((Invoke-Api 'GET' 'health' $null $admin.Session).Status)"
Remove-Item $before

Step "agent back to $Version"
Assert-Cli (Invoke-Cli @('update', 'agent', '--binary', "$Old\agent\AutomatRpa.Agent.exe", '--drain-wait-min', '5')) 'update agent (previous binary)'
Start-Sleep -Seconds 15
Assert-Cli (Invoke-Cli @('slot', 'status')) 'slot status'
Show-Services
