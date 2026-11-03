# Shared PoC-08 helpers, dot-sourced by phase1.ps1 and phase2.ps1. Every CLI call runs as the identity that
# would run it in the product: the core's service (virtual account NT SERVICE\PocCore) uses the vault, a local
# administrator (pocadm, elevated) runs setup, protector changes and restore (RF-018), and a standard user
# (pocuser) stands for any other account on the server (a slot account, ADR-006) and must be refused.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$cli = 'C:\poc\cli\arp-vault-poc.exe'
# Obviously fake test values (PoC only). The passphrase protects only throwaway recovery files on throwaway VMs.
$FakePass = 'fake-recovery-passphrase-poc08'
$R = "C:\poc-results\$VM"
New-Item -ItemType Directory -Force $R | Out-Null
function Log($m) { $l = "$(Get-Date -Format 'HH:mm:ss') $m"; Add-Content "$R\run.log" $l; Write-Host $l }

function Set-PocUser($name, $admin) {
  $pw = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 28 | ForEach-Object { [char]$_ }) + 'Aa1!'
  $secure = ConvertTo-SecureString $pw -AsPlainText -Force
  if (Get-LocalUser $name -ErrorAction SilentlyContinue) { Set-LocalUser $name -Password $secure } else { New-LocalUser $name -Password $secure -PasswordNeverExpires | Out-Null }
  if ($admin) { Add-LocalGroupMember -Group Administrators -Member $name -ErrorAction SilentlyContinue }
  else { Add-LocalGroupMember -Group 'Performance Log Users' -Member $name -ErrorAction SilentlyContinue }
  New-Item -ItemType Directory -Force "C:\poc\out\$name" | Out-Null
  icacls "C:\poc\out\$name" /grant "${name}:(OI)(CI)M" /Q | Out-Null
  return $pw
}

# A one-line stdin file readable by one identity, deleted after use (PoC only, see --stdin-file).
function New-StdinFile($owner, $text) {
  $f = "C:\poc\out\$owner\stdin-$([guid]::NewGuid().ToString('N')).txt"
  Set-Content $f $text -NoNewline
  return $f
}

function Invoke-As($user, $pw, $highest, $argline, $label, $stdin = $null) {
  $outFile = "C:\poc\out\$user\$label.json"
  Remove-Item $outFile -ErrorAction SilentlyContinue
  $sf = $null
  if ($null -ne $stdin) { $sf = New-StdinFile $user $stdin; $argline = "$argline --stdin-file $sf" }
  $name = "poc08-$user"
  Unregister-ScheduledTask $name -Confirm:$false -ErrorAction SilentlyContinue
  $act = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c `"$cli $argline > $outFile 2>&1`""
  $lvl = if ($highest) { 'Highest' } else { 'Limited' }
  Register-ScheduledTask $name -Action $act -User $user -Password $pw -RunLevel $lvl -Force | Out-Null
  Start-ScheduledTask $name
  Start-Sleep 2
  for ($i = 0; $i -lt 600 -and (Get-ScheduledTask $name).State -eq 'Running'; $i++) { Start-Sleep 1 }
  $code = (Get-ScheduledTaskInfo $name).LastTaskResult
  Unregister-ScheduledTask $name -Confirm:$false
  if ($sf) { Remove-Item $sf -ErrorAction SilentlyContinue }
  $text = if (Test-Path $outFile) { Get-Content $outFile -Raw } else { '' }
  Set-Content "$R\$label.json" $text
  Log "as $user ($lvl) $label exit=$code"
  return $text
}

function Invoke-Service($argline, $label, $stdin = $null) {
  $outFile = "C:\poc\out\svc\$label.json"
  Remove-Item $outFile -ErrorAction SilentlyContinue
  $sf = $null
  if ($null -ne $stdin) { $sf = New-StdinFile 'svc' $stdin; $argline = "$argline --stdin-file $sf" }
  $start = & sc.exe start PocCore $outFile @($argline -split ' ')
  Start-Sleep 1
  for ($i = 0; $i -lt 600 -and (Get-Service PocCore).Status -ne 'Stopped'; $i++) { Start-Sleep 1 }
  if ($sf) { Remove-Item $sf -ErrorAction SilentlyContinue }
  $text = if (Test-Path $outFile) { Get-Content $outFile -Raw } else { "sc start: $($start -join ' ')" }
  Set-Content "$R\$label.json" $text
  Log "as NT SERVICE\PocCore $label"
  return $text
}

function Invoke-System($argline, $label, $stdin = $null) {
  $sf = $null
  if ($null -ne $stdin) { $sf = New-StdinFile 'svc' $stdin; $argline = "$argline --stdin-file $sf" }
  $text = (& $cli @($argline -split ' ')) -join "`n"
  if ($sf) { Remove-Item $sf -ErrorAction SilentlyContinue }
  Set-Content "$R\$label.json" $text
  Log "as SYSTEM $label"
  return $text
}

function Put-Blob($baseUrl, $name, $file) {
  $i = $baseUrl.IndexOf('?')
  Invoke-WebRequest -Method Put -Uri ($baseUrl.Substring(0, $i) + '/' + $name + $baseUrl.Substring($i)) -InFile $file -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -UseBasicParsing | Out-Null
}
function Get-Blob($baseUrl, $name, $file) {
  $i = $baseUrl.IndexOf('?')
  Invoke-WebRequest -Uri ($baseUrl.Substring(0, $i) + '/' + $name + $baseUrl.Substring($i)) -OutFile $file -UseBasicParsing
}
function Upload-Results($suffix) {
  $zip = "C:\poc-results\$VM-$suffix.zip"
  Compress-Archive "$R\*" $zip -Force
  Put-Blob $ResultsUrl "$VM-$suffix.zip" $zip
  Log "uploaded $VM-$suffix.zip"
}
