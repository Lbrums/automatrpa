# arp-a, scenario W-5 part 1 (RNF-015, CA-018.4): a local person made only to be found after the restore, then a
# backup of the running core into the private drop container. Set $Version before this script.
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Root = "C:\Program Files\AutomatRPA\$Version"
$Cli = "$Root\cli\AutomatRpa.Cli.exe"
$ApiBase = "https://$($Fqdn):8443/api/v1"
Clear-DnsClientCache

$local = Get-DropJson "secrets/$Name.json"
Step 'a person to find after the restore'
$admin = Open-ApiSession $local.admin $local.adminPassword
"admin login -> $($admin.Status)"
$check = [ordered]@{ username = 'arp-restore-check'; password = (New-TestPassword) }
$created = Invoke-Api 'POST' 'users' @{ username = $check.username; displayName = 'Restore check'; password = $check.password } $admin.Session $admin.Csrf
"create arp-restore-check -> $($created.Status)"
if ($created.Status -notin 201, 409) { throw 'the person was not created' }
$check | ConvertTo-Json | Set-Content -Encoding ascii "$Work\restore-check.json"
Set-DropFile 'secrets/restore-check.json' "$Work\restore-check.json"
Remove-Item "$Work\restore-check.json"

Step 'backup create'
$file = "$Work\backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.zip'
$timer = [Diagnostics.Stopwatch]::StartNew()
Assert-Cli (Invoke-Cli @('backup', 'create', '--out', $file)) 'backup create'
"backup took $([int]$timer.Elapsed.TotalSeconds) s, $((Get-Item $file).Length) bytes"
Set-DropFile 'backups/arp-a.zip' $file
Remove-Item $file
