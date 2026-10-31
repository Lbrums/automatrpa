# Shared PoC-06 helpers, dot-sourced by phase1.ps1 and phase2.ps1. Every CLI call runs as the identity that
# would run it in the product: the core's service (virtual account NT SERVICE\PocCore) for signing and
# importing, a local administrator (pocadm, elevated) for the RF-018 commands, and a standard user (pocuser)
# as the account that must be refused.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$cli = 'C:\poc\cli\arp-poc.exe'
# $VM, $ResultsUrl and $ExchangeUrl are set by the calling phase script (rendered by remote.sh).
$R = "C:\poc-results\$VM"
New-Item -ItemType Directory -Force $R | Out-Null
function Log($m) { $l = "$(Get-Date -Format 'HH:mm:ss') $m"; Add-Content "$R\run.log" $l; Write-Host $l }

# Fresh random passwords on every run, kept only in this process; nobody logs on interactively.
function Set-PocUser($name, $admin) {
  $pw = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 28 | ForEach-Object { [char]$_ }) + 'Aa1!'
  $secure = ConvertTo-SecureString $pw -AsPlainText -Force
  if (Get-LocalUser $name -ErrorAction SilentlyContinue) { Set-LocalUser $name -Password $secure } else { New-LocalUser $name -Password $secure -PasswordNeverExpires | Out-Null }
  if ($admin) { Add-LocalGroupMember -Group Administrators -Member $name -ErrorAction SilentlyContinue }
  # Batch logon right for the scheduled task (standard users lack it); this group grants nothing else used here.
  else { Add-LocalGroupMember -Group 'Performance Log Users' -Member $name -ErrorAction SilentlyContinue }
  New-Item -ItemType Directory -Force "C:\poc\out\$name" | Out-Null
  icacls "C:\poc\out\$name" /grant "${name}:(OI)(CI)M" /Q | Out-Null
  return $pw
}

# Runs one CLI command as a local user through a scheduled task and returns its output.
function Invoke-As($user, $pw, $highest, $argline, $label) {
  $outFile = "C:\poc\out\$user\$label.json"
  Remove-Item $outFile -ErrorAction SilentlyContinue
  $name = "poc06-$user"
  Unregister-ScheduledTask $name -Confirm:$false -ErrorAction SilentlyContinue
  $act = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c `"$cli $argline > $outFile 2>&1`""
  $lvl = if ($highest) { 'Highest' } else { 'Limited' }
  Register-ScheduledTask $name -Action $act -User $user -Password $pw -RunLevel $lvl -Force | Out-Null
  Start-ScheduledTask $name
  Start-Sleep 2
  for ($i = 0; $i -lt 240 -and (Get-ScheduledTask $name).State -eq 'Running'; $i++) { Start-Sleep 1 }
  $code = (Get-ScheduledTaskInfo $name).LastTaskResult
  Unregister-ScheduledTask $name -Confirm:$false
  $text = if (Test-Path $outFile) { Get-Content $outFile -Raw } else { '' }
  Set-Content "$R\$label.json" $text
  Log "as $user ($lvl) $label exit=$code"
  return $text
}

# Runs one CLI command inside the PocCore service (virtual account) and returns its output.
function Invoke-Service($argline, $label) {
  $outFile = "C:\poc\out\svc\$label.json"
  Remove-Item $outFile -ErrorAction SilentlyContinue
  $start = & sc.exe start PocCore $outFile @($argline -split ' ')
  Start-Sleep 1
  for ($i = 0; $i -lt 240 -and (Get-Service PocCore).Status -ne 'Stopped'; $i++) { Start-Sleep 1 }
  $text = if (Test-Path $outFile) { Get-Content $outFile -Raw } else { "sc start: $($start -join ' ')" }
  Set-Content "$R\$label.json" $text
  Log "as NT SERVICE\PocCore $label"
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
