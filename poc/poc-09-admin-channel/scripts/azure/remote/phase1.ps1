# PoC-09 phase 1 on each VM (ADR-013 "Validação"): who the core accepts on the admin pipe, under the narrow
# DACL (Administrators and SYSTEM) and the wide one (any authenticated user, the core decides and audits);
# the integrity label against a Low process; a WinRM session; exclusive commands; a secret payload; latency;
# the core stopped. The remote-client case runs in phase 2, from another VM.
$VM = '{{VM}}'; $ResultsUrl = '{{RESULTS_URL}}'
New-Item -ItemType Directory -Force C:\poc-dl, C:\poc-results | Out-Null
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc09.zip -UseBasicParsing
if (Get-Service PocAdminCore -ErrorAction SilentlyContinue) { Stop-Service PocAdminCore -Force -ErrorAction SilentlyContinue; sc.exe delete PocAdminCore | Out-Null; Start-Sleep 2 }
if (Test-Path C:\poc) { Remove-Item -Recurse -Force C:\poc }
Expand-Archive C:\poc-dl\poc09.zip -DestinationPath C:\ -Force
. C:\poc\scripts\common.ps1
Remove-Item "$R\*" -Recurse -Force -ErrorAction SilentlyContinue
Log 'phase 1 on {{VM}}'

# The core stand-in: a service under its virtual account, like the product's core (ADR-012 uses the same).
sc.exe create PocAdminCore binPath= "C:\poc\cli\arp-admin-poc.exe service --endpoint $Pipe --dacl narrow --audit C:\poc\audit\audit-narrow.jsonl" obj= "NT SERVICE\PocAdminCore" start= demand type= own | Out-Null
New-Item -ItemType Directory -Force C:\poc\audit | Out-Null
icacls C:\poc\audit /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "NT SERVICE\PocAdminCore:(OI)(CI)M" /Q | Out-Null
$pwA = Set-PocUser 'pocadm' $true '{{ADM_PW}}'
$pwU = Set-PocUser 'pocuser' $false
# A copy of the CLI whose executable carries the Low mandatory label: started by an elevated administrator,
# it runs at Low integrity, like a slot account's process (ADR-006).
Copy-Item C:\poc\cli C:\poc\low -Recurse
icacls $lowCli /setintegritylevel Low | Out-Null
icacls C:\poc\low /grant "Users:(OI)(CI)RX" /Q | Out-Null

$uac = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' | Select-Object EnableLUA, ConsentPromptBehaviorAdmin, FilterAdministratorToken, LocalAccountTokenFilterPolicy
$uac | ConvertTo-Json | Set-Content "$R\uac.json"
Log "UAC: $($uac | ConvertTo-Json -Compress)"

$c = "client whoami --endpoint $Pipe"
# Non-administrators cannot query the service's status in the SCM, so their CLI cannot run the server check
# (it fails closed); --no-verify lets the call reach the core to see what the core does with it.
$cu = "$c --no-verify"
foreach ($dacl in 'narrow', 'wide') {
  Set-ServiceDacl $dacl $dacl
  Invoke-System $c "$dacl-system" | Out-Null
  Invoke-As pocadm $pwA $true $c "$dacl-admin-elevated" | Out-Null
  Invoke-As pocadm $pwA $false $c "$dacl-admin-batch-limited" | Out-Null
  Invoke-As pocadm $pwA $true $cu "$dacl-admin-filtered" -basicUser | Out-Null
  Invoke-As pocuser $pwU $false $c "$dacl-user-verify" | Out-Null
  Invoke-As pocuser $pwU $false $cu "$dacl-user" | Out-Null
  Invoke-As pocadm $pwA $true $c "$dacl-admin-low-integrity" $lowCli | Out-Null
  Invoke-As pocuser $pwU $false $cu "$dacl-user-low-integrity" $lowCli | Out-Null
  # The impersonation level the CLI asks for, as the core sees it.
  Invoke-As pocadm $pwA $true "$c --level impersonation" "$dacl-admin-level-impersonation" | Out-Null
}

# Narrow again for the rest.
Set-ServiceDacl 'narrow' 'narrow2'

# Phase 2 runs the CLI here from another VM over WinRM: enable remoting (the rule admits the local subnet).
Enable-PSRemoting -Force -SkipNetworkProfileCheck | Out-Null
# Phase 2 connects to this VM over SMB and WinRM as pocadm with a full token (UAC remote restrictions filter a
# local administrator's network logon unless LocalAccountTokenFilterPolicy=1); open SMB.
Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name LocalAccountTokenFilterPolicy -Value 1 -Type DWord
Enable-NetFirewallRule -DisplayGroup 'File and Printer Sharing' -ErrorAction SilentlyContinue

# Exclusive command: two rotations at once, the second refused; progress streamed.
$first = Start-Process cmd.exe -ArgumentList "/c `"$cli`" client rotate --endpoint $Pipe > $R\rotate-first.json 2>&1" -PassThru -WindowStyle Hidden
Start-Sleep -Milliseconds 800
Invoke-System "client rotate --endpoint $Pipe" 'rotate-second' | Out-Null
$first.WaitForExit()
Log "rotate-first status=$(Status (Get-Content "$R\rotate-first.json" -Raw))"

# A payload marked secret (obviously fake), from stdin; the audit must not contain it.
Invoke-System "client submit --endpoint $Pipe" 'submit' 'FAKE-SECRET-poc09-{{VM}}' | Out-Null
Invoke-System "client bench --endpoint $Pipe" 'bench' | Out-Null

# The core stopped: the CLI must say so and never fall back to the files.
Stop-Service PocAdminCore -Force; Start-Sleep 2
Invoke-System "client whoami --endpoint $Pipe --timeout-ms 2000" 'core-stopped' | Out-Null
Start-Service PocAdminCore

Copy-Item C:\poc\audit\*.jsonl $R -ErrorAction SilentlyContinue
Copy-Item C:\poc\audit\*.txt $R -ErrorAction SilentlyContinue
$hits = (Select-String -Path C:\poc\audit\*.jsonl -Pattern 'FAKE-SECRET' -SimpleMatch | Measure-Object).Count
Log "audit lines with the fake secret: $hits"
$os = Get-CimInstance Win32_OperatingSystem
[ordered]@{ vm = '{{VM}}'; os = "$($os.Caption) $($os.Version)"; cpus = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors;
  ip = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -like '10.*' }).IPAddress } | ConvertTo-Json | Set-Content "$R\environment.json"
Upload-Results 'phase1'
Get-Content "$R\run.log"
