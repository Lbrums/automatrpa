# Shared PoC-09 helpers, dot-sourced by phase1.ps1 and phase2.ps1. The core stand-in runs as the service
# PocAdminCore under its virtual account (NT SERVICE\PocAdminCore) and serves the admin pipe. Each client call
# runs as the identity under test: SYSTEM, a local administrator (pocadm) elevated or with its filtered
# token, a standard user (pocuser), and an elevated administrator lowered to Low integrity (the integrity
# level of a slot account, ADR-006).
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$cli = 'C:\poc\cli\arp-admin-poc.exe'
$lowCli = 'C:\poc\low\arp-admin-poc.exe'
$Pipe = 'automatrpa-admin-poc'
$R = "C:\poc-results\$VM"
New-Item -ItemType Directory -Force $R | Out-Null
function Log($m) { $l = "$(Get-Date -Format 'HH:mm:ss') $m"; Add-Content "$R\run.log" $l; Write-Host $l }

function Set-PocUser($name, $admin, $pw) {
  if (-not $pw) { $pw = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 28 | ForEach-Object { [char]$_ }) + 'Aa1!' }
  $secure = ConvertTo-SecureString $pw -AsPlainText -Force
  if (Get-LocalUser $name -ErrorAction SilentlyContinue) { Set-LocalUser $name -Password $secure } else { New-LocalUser $name -Password $secure -PasswordNeverExpires | Out-Null }
  if ($admin) { Add-LocalGroupMember -Group Administrators -Member $name -ErrorAction SilentlyContinue }
  else { Add-LocalGroupMember -Group 'Performance Log Users' -Member $name -ErrorAction SilentlyContinue }
  New-Item -ItemType Directory -Force "C:\poc\out\$name" | Out-Null
  icacls "C:\poc\out\$name" /grant "${name}:(OI)(CI)M" /Q | Out-Null
  return $pw
}

# Runs one client command as a user through a scheduled task (batch logon), Highest = elevated token,
# Limited = the filtered token UAC gives an administrator. $exe lets a case use the Low-labeled copy.
# $basicUser: the task starts the CLI through "runas /trustlevel:0x20000", which gives the administrator a
# token with the Administrators group deny-only and medium integrity, the same shape as the filtered token
# UAC gives an administrator who did not elevate. (Batch logons, which scheduled tasks use, get no split
# token: "Limited" alone still yields a full administrator.)
function Invoke-As($user, $pw, $highest, $argline, $label, $exe = $cli, $stdin = $null, [switch]$basicUser) {
  $outFile = "C:\poc\out\$user\$label.json"
  Remove-Item $outFile -ErrorAction SilentlyContinue
  $name = "poc09-$user"
  Unregister-ScheduledTask $name -Confirm:$false -ErrorAction SilentlyContinue
  $cmd = if ($stdin) { "echo $stdin| `"$exe`" $argline > $outFile 2>&1" } else { "`"$exe`" $argline > $outFile 2>&1" }
  if ($basicUser) {
    $inner = "C:\poc\out\$user\$label.cmd"
    Set-Content $inner "@$cmd" -Encoding ASCII
    $cmd = "runas /trustlevel:0x20000 $inner && ping -n 6 127.0.0.1 > nul"
  }
  $act = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c `"$cmd`""
  $lvl = if ($highest) { 'Highest' } else { 'Limited' }
  Register-ScheduledTask $name -Action $act -User $user -Password $pw -RunLevel $lvl -Force | Out-Null
  Start-ScheduledTask $name
  Start-Sleep 2
  for ($i = 0; $i -lt 300 -and (Get-ScheduledTask $name).State -eq 'Running'; $i++) { Start-Sleep 1 }
  $code = (Get-ScheduledTaskInfo $name).LastTaskResult
  Unregister-ScheduledTask $name -Confirm:$false
  $text = if (Test-Path $outFile) { Get-Content $outFile -Raw } else { '' }
  Set-Content "$R\$label.json" $text
  Log "as $user ($lvl) $label exit=$code status=$(Status $text)"
  return $text
}

function Invoke-System($argline, $label, $stdin = $null) {
  $text = if ($stdin) { (cmd /c "echo $stdin| `"$cli`" $argline 2>&1") -join "`n" } else { (& $cli @($argline -split ' ') 2>&1) -join "`n" }
  Set-Content "$R\$label.json" $text
  Log "as SYSTEM $label status=$(Status $text)"
  return $text
}

function Status($text) { if ($text -match '"status":\s*"([^"]+)"') { $Matches[1] } else { 'no-output' } }

function Set-ServiceDacl($dacl, $tag) {
  if ((Get-Service PocAdminCore).Status -ne 'Stopped') { Stop-Service PocAdminCore -Force; Start-Sleep 2 }
  sc.exe config PocAdminCore binPath= "C:\poc\cli\arp-admin-poc.exe service --endpoint $Pipe --dacl $dacl --audit C:\poc\audit\audit-$tag.jsonl" | Out-Null
  Start-Service PocAdminCore
  for ($i = 0; $i -lt 30 -and -not (Test-Path "\\.\pipe\$Pipe"); $i++) { Start-Sleep 1 }
  try { (Get-Acl "\\.\pipe\$Pipe").Sddl | Set-Content "$R\pipe-sddl-$tag.txt" } catch { "Get-Acl failed: $_" | Set-Content "$R\pipe-sddl-$tag.txt" }
  Log "service started with dacl=$dacl, pid=$((Get-CimInstance Win32_Service -Filter "Name='PocAdminCore'").ProcessId)"
}

function Put-Blob($baseUrl, $name, $file) {
  $i = $baseUrl.IndexOf('?')
  Invoke-WebRequest -Method Put -Uri ($baseUrl.Substring(0, $i) + '/' + $name + $baseUrl.Substring($i)) -InFile $file -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -UseBasicParsing | Out-Null
}
function Upload-Results($suffix) {
  $zip = "C:\poc-results\$VM-$suffix.zip"
  Compress-Archive "$R\*" $zip -Force
  Put-Blob $ResultsUrl "$VM-$suffix.zip" $zip
  Log "uploaded $VM-$suffix.zip"
}
