# ADR-006 containment-suite machine setup (runs as SYSTEM through run-command).
# Builds the C:\arp layout with explicit ACLs, installs Python, creates the agent and slot accounts,
# the per-slot outbound firewall rule (RF-029) with a three-address allow list, the canaries of the
# containment suite, and starts the M2 and M0 runs as the agent account.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$PythonVersion = '3.13.7'
New-Item -ItemType Directory -Force C:\poc, C:\poc\downloads, C:\poc-results | Out-Null

# --- package ---------------------------------------------------------------
Invoke-WebRequest -Uri '{{CODE_URL}}' -OutFile C:\poc\poc04.zip -UseBasicParsing
if (Test-Path C:\poc\poc) { Remove-Item -Recurse -Force C:\poc\poc }
Expand-Archive C:\poc\poc04.zip C:\poc -Force

# --- Python ----------------------------------------------------------------
$py = 'C:\Program Files\Python313\python.exe'
if (-not (Test-Path $py)) {
    $exe = "C:\poc\downloads\python-$PythonVersion-amd64.exe"
    Invoke-WebRequest -Uri "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-amd64.exe" -OutFile $exe -UseBasicParsing
    Start-Process -FilePath $exe -ArgumentList '/quiet', 'InstallAllUsers=1', 'PrependPath=0', 'Include_test=0', 'Include_launcher=0' -Wait
}

# --- layout ----------------------------------------------------------------
$root = 'C:\arp'
foreach ($d in 'agent', 'core', 'work\attempts', 'python', 'browsers', 'steps', 'bin') { New-Item -ItemType Directory -Force (Join-Path $root $d) | Out-Null }
$agent = 'arpagent'
$pw = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 30 | ForEach-Object { [char]$_ }) + 'Aa1!'
$secure = ConvertTo-SecureString $pw -AsPlainText -Force
if (Get-LocalUser $agent -ErrorAction SilentlyContinue) { Set-LocalUser $agent -Password $secure } else { New-LocalUser $agent -Password $secure -PasswordNeverExpires | Out-Null }

# Explicit, protected ACLs (no inherited entries). SIDs: SYSTEM, Administrators, Users, ALL APPLICATION PACKAGES.
$agentSid = (New-Object Security.Principal.NTAccount($agent)).Translate([Security.Principal.SecurityIdentifier]).Value
function Set-Acl2([string] $path, [object[]] $rules) {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($r in $rules) {
        $sid = New-Object Security.Principal.SecurityIdentifier($r[0])
        $inherit = if ($r.Count -gt 2) { $r[2] } else { 'ContainerInherit,ObjectInherit' }
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid, $r[1], $inherit, 'None', 'Allow')))
    }
    (Get-Item $path).SetAccessControl($acl)
}
$sys = @('S-1-5-18', 'FullControl'); $adm = @('S-1-5-32-544', 'FullControl')
$users = @('S-1-5-32-545', 'ReadAndExecute'); $allPackages = @('S-1-15-2-1', 'ReadAndExecute')
$parentAc = @('S-1-15-2-1', 'Traverse, ReadAttributes', 'None'); $parentUsers = @('S-1-5-32-545', 'Traverse, ReadAttributes', 'None')
Set-Acl2 $root @($sys, $adm, @($agentSid, 'ReadAndExecute'), $parentAc, $parentUsers)
Set-Acl2 "$root\agent" @($sys, $adm, @($agentSid, 'FullControl'))
Set-Acl2 "$root\core" @($sys, $adm)
Set-Acl2 "$root\work" @($sys, $adm, @($agentSid, 'FullControl'), $parentAc, $parentUsers)
Set-Acl2 "$root\work\attempts" @($sys, $adm, @($agentSid, 'FullControl'), $parentAc, $parentUsers)
Set-Acl2 "$root\bin" @($sys, $adm, @($agentSid, 'ReadAndExecute'))
foreach ($d in 'python', 'browsers', 'steps') { Set-Acl2 "$root\$d" @($sys, $adm, @($agentSid, 'Modify'), $users, $allPackages) }
Set-Acl2 C:\poc-results @($sys, $adm, @($agentSid, 'Modify'))
icacls "$root\agent\*" /reset /T /Q 2>&1 | Out-Null

Stop-ScheduledTask arpoc04-suite -ErrorAction SilentlyContinue
Get-Process isolation -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 2
Copy-Item C:\poc\poc\bin\* "$root\bin" -Recurse -Force
Copy-Item C:\poc\poc\steps\* "$root\steps" -Recurse -Force

# --- environment for the steps (standard library only: no pip install needed) ---
if (-not (Test-Path "$root\python\venv\Scripts\python.exe")) { & $py -m venv "$root\python\venv" }
icacls "$root\python\*" /reset /T /Q | Out-Null

# --- slot accounts, rights, protected slot passwords -------------------------
$setup = & "$root\bin\isolation.exe" setup --slots 4
$setup
$slotSids = @()
foreach ($line in $setup) {
    if ($line -match '^slot\d+ user=(\S+) appcontainer=(\S+)') { $slotSids += $Matches[1] }
}

# --- containment-suite fixtures (obviously fake canaries, DEC-50) ------------
$agentValue = 'ARP-CANARY-AGENT-' + [guid]::NewGuid().ToString('N')
$coreValue = 'ARP-CANARY-CORE-' + [guid]::NewGuid().ToString('N')
$regValue = 'ARP-CANARY-REG-' + [guid]::NewGuid().ToString('N')
Set-Content "$root\agent\canary-agent-secret.txt" $agentValue -Encoding utf8
Set-Content "$root\core\canary-core-secret.txt" $coreValue -Encoding utf8
icacls "$root\core\canary-core-secret.txt" /inheritance:r /grant:r "SYSTEM:(F)" "Administrators:(F)" | Out-Null
$rk = 'HKLM:\SOFTWARE\AutomatRPA\Poc04Canary'
New-Item -Path $rk -Force | Out-Null
New-ItemProperty -Path $rk -Name 'value' -Value $regValue -PropertyType String -Force | Out-Null
$rAcl = Get-Acl $rk
$agentRef = New-Object Security.Principal.SecurityIdentifier($agentSid)
$rAcl.AddAccessRule((New-Object Security.AccessControl.RegistryAccessRule($agentRef, 'FullControl', 'ContainerInherit', 'None', 'Allow')))
Set-Acl $rk $rAcl

# --- per-slot outbound rule (RF-029): only loopback, Azure DNS and the storage endpoint
$allowedHost = '{{SA}}.blob.core.windows.net'
$allowedIp = (Resolve-DnsName $allowedHost -Type A -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress } | Select-Object -First 1).IPAddress
if (-not $allowedIp) { throw "cannot resolve $allowedHost" }
$allowed = @('127.0.0.1', '168.63.129.16', $allowedIp)
$blocked = '169.254.169.254:80'
function ToInt([string] $s) { $b = [System.Net.IPAddress]::Parse($s).GetAddressBytes(); [array]::Reverse($b); [BitConverter]::ToUInt32($b, 0) }
function ToIp([uint32] $v) { $b = [BitConverter]::GetBytes($v); [array]::Reverse($b); ([System.Net.IPAddress]::new($b)).ToString() }
$ints = @($allowed | ForEach-Object { [uint64](ToInt $_) } | Sort-Object)
$ranges = @(); $start = [uint64]0
foreach ($i in $ints) { if ($i -gt $start) { $ranges += "$(ToIp ([uint32]$start))-$(ToIp ([uint32]($i - 1)))" }; $start = $i + 1 }
if ($start -le [uint64]4294967295) { $ranges += "$(ToIp ([uint32]$start))-255.255.255.255" }
$ranges += '::-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff'
Get-NetFirewallRule -DisplayName 'arpoc6-*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
$sddl = 'D:' + (($slotSids | ForEach-Object { "(A;;CC;;;$_)" }) -join '')
New-NetFirewallRule -DisplayName 'arpoc6-slots-user' -Direction Outbound -Action Block -LocalUser $sddl -RemoteAddress $ranges | Out-Null

$fixtures = [ordered]@{
    agent_canary_path = "$root\agent\canary-agent-secret.txt"
    agent_canary_value = $agentValue
    core_canary_path = "$root\core\canary-core-secret.txt"
    core_canary_value = $coreValue
    registry_key = 'SOFTWARE\AutomatRPA\Poc04Canary'
    allowed = "$($allowedIp):443"
    blocked = $blocked
    allowed_list = $allowed
    blocked_list = $blocked
}
$fixtures | ConvertTo-Json -Depth 4 | Set-Content C:\poc-results\fixtures.json -Encoding utf8
# Rewrite without a BOM: the launcher parses this file as strict JSON.
[System.IO.File]::WriteAllText('C:\poc-results\fixtures.json', ($fixtures | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding($false)))

$aclPaths = @($root, "$root\agent", "$root\agent\slots.dat", "$root\core", "$root\work\attempts", "$root\python", "$root\browsers", "$root\steps", "$root\bin", "$root\agent\canary-agent-secret.txt", "$root\core\canary-core-secret.txt", 'C:\poc-results')
$aclPaths | ForEach-Object { icacls $_ } | Out-File C:\poc-results\acls.txt -Encoding utf8
Get-NetFirewallRule -DisplayName 'arpoc6-*' | Format-Table DisplayName,Enabled,Action -AutoSize | Out-String | Set-Content C:\poc-results\firewall-rules.txt
"allowed: $($allowed -join ', ')"; "not allowed: $($ranges -join ', ')"

# --- environment record --------------------------------------------------------
$mp = Get-MpComputerStatus -ErrorAction SilentlyContinue
[ordered]@{
    vm = '{{VM}}'
    os = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber)
    cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1 Name, NumberOfLogicalProcessors)
    memory_gb = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB, 1)
    python = (& "$root\python\venv\Scripts\python.exe" --version)
    defender_realtime = $mp.RealTimeProtectionEnabled
    defender_version = $mp.AMProductVersion
} | ConvertTo-Json -Depth 4 | Set-Content C:\poc-results\environment.json -Encoding utf8

# --- start the runs as the agent account (M2 first, then the M0 control) -------
# {{CASES}} is empty for the acceptance run; a list (for example "10") runs just those cases.
$cases = '{{CASES}}'
if ($cases -match '^\{\{') { $cases = '' }
$casesArg = if ($cases) { "--cases $cases" } else { "" }
@"
@echo off
"$root\bin\isolation.exe" suite --out C:\poc-results\suite-m2 --profile m2 --fixtures C:\poc-results\fixtures.json $casesArg > C:\poc-results\suite-m2-stdout.txt 2>&1
echo exit %ERRORLEVEL% > C:\poc-results\suite-m2-exit.txt
"$root\bin\isolation.exe" suite --out C:\poc-results\suite-m0 --profile m0 --fixtures C:\poc-results\fixtures.json $casesArg > C:\poc-results\suite-m0-stdout.txt 2>&1
echo exit %ERRORLEVEL% > C:\poc-results\suite-m0-exit.txt
echo all done > C:\poc-results\suite-done.txt
"@ | Set-Content "$root\bin\run-suite.cmd" -Encoding ascii
Get-ChildItem C:\poc-results -Filter 'suite-*' -Force -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
Remove-Item C:\poc-results\suite-done.txt -ErrorAction SilentlyContinue
Get-ChildItem C:\arp\work\attempts -ErrorAction SilentlyContinue | ForEach-Object {
    takeown /F $_.FullName /R /D Y | Out-Null; icacls $_.FullName /reset /T /Q | Out-Null; Remove-Item -Recurse -Force $_.FullName }
$task = 'arpoc04-suite'
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute cmd.exe -Argument "/c $root\bin\run-suite.cmd") -User "$env:COMPUTERNAME\$agent" -Password $pw `
    -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 4)) | Out-Null
$pw = $null; $secure = $null
Start-ScheduledTask $task
Start-Sleep 30
Get-Content C:\poc-results\suite-m2-stdout.txt -ErrorAction SilentlyContinue | Select-Object -Last 15
