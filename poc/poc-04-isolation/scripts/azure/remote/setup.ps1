# PoC-04 machine setup (runs as SYSTEM through run-command). Installs Python and the pinned Playwright,
# builds the C:\arp layout with explicit ACLs, creates the agent and slot accounts, the per-slot
# firewall rules (RF-029 check), and starts the measurement run as the agent account.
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
# Parents of what the steps use: traverse plus read attributes, this folder only, never list. AppContainer
# tokens have no bypass-traverse; Node.js (Playwright driver) resolves real paths and needs the attributes.
$parentAc = @('S-1-15-2-1', 'Traverse, ReadAttributes', 'None'); $parentUsers = @('S-1-5-32-545', 'Traverse, ReadAttributes', 'None')
Set-Acl2 $root @($sys, $adm, @($agentSid, 'ReadAndExecute'), $parentAc, $parentUsers)
Set-Acl2 "$root\agent" @($sys, $adm, @($agentSid, 'FullControl'))
Set-Acl2 "$root\core" @($sys, $adm)
Set-Acl2 "$root\work" @($sys, $adm, @($agentSid, 'FullControl'), $parentAc, $parentUsers)
Set-Acl2 "$root\work\attempts" @($sys, $adm, @($agentSid, 'FullControl'), $parentAc, $parentUsers)
Set-Acl2 "$root\bin" @($sys, $adm, @($agentSid, 'ReadAndExecute'))
# The agent manages the Python environments and browsers (RF-012); steps only read them.
foreach ($d in 'python', 'browsers', 'steps') { Set-Acl2 "$root\$d" @($sys, $adm, @($agentSid, 'Modify'), $users, $allPackages) }
Set-Acl2 C:\poc-results @($sys, $adm, @($agentSid, 'Modify'))
icacls "$root\agent\*" /reset /T /Q 2>&1 | Out-Null

Stop-ScheduledTask arpoc04-run -ErrorAction SilentlyContinue
Get-Process isolation -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 2
Copy-Item C:\poc\poc\bin\* "$root\bin" -Recurse -Force
Copy-Item C:\poc\poc\steps\* "$root\steps" -Recurse -Force

# --- environment for the steps -----------------------------------------------
if (-not (Test-Path "$root\python\venv\Scripts\python.exe")) { & $py -m venv "$root\python\venv" }
& "$root\python\venv\Scripts\python.exe" -m pip install --disable-pip-version-check --quiet --require-hashes -r "$root\steps\requirements.txt"
$env:PLAYWRIGHT_BROWSERS_PATH = "$root\browsers"
& "$root\python\venv\Scripts\python.exe" -m playwright install chromium 2>&1 | Select-Object -Last 2
# Children inherit the directory ACLs set above.
icacls "$root\python\*" /reset /T /Q | Out-Null
icacls "$root\browsers\*" /reset /T /Q | Out-Null
icacls "$root\steps\*" /reset /T /Q | Out-Null
$aclPaths = @($root, "$root\agent", "$root\agent\slots.dat", "$root\core", "$root\work\attempts", "$root\python", "$root\python\venv\pyvenv.cfg", "$root\browsers", "$root\steps", "$root\bin")

# --- slot accounts, rights, protected slot passwords -------------------------
Stop-ScheduledTask arpoc04-run -ErrorAction SilentlyContinue
Get-Process isolation -ErrorAction SilentlyContinue | Stop-Process -Force
Copy-Item C:\poc\poc\bin\* "$root\bin" -Recurse -Force
$setup = & "$root\bin\isolation.exe" setup --slots 4
$setup
$slotSids = @(); $acSids = @()
foreach ($line in $setup) {
    if ($line -match '^slot\d+ user=(\S+) appcontainer=(\S+)') { $slotSids += $Matches[1]; $acSids += $Matches[2] }
}

# --- per-slot outbound rule (RF-029 check): slots may reach only 1.1.1.1 ------
Get-NetFirewallRule -DisplayName 'arpoc04-*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
$notAllowed = @('0.0.0.0-1.1.1.0', '1.1.1.2-255.255.255.255', '::-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')
$sddl = 'D:' + (($slotSids | ForEach-Object { "(A;;CC;;;$_)" }) -join '')
New-NetFirewallRule -DisplayName 'arpoc04-slots-user' -Direction Outbound -Action Block -LocalUser $sddl -RemoteAddress $notAllowed | Out-Null
$i = 0
foreach ($ac in $acSids) { $i++; New-NetFirewallRule -DisplayName "arpoc04-slot$i-package" -Direction Outbound -Action Block -Package $ac -RemoteAddress $notAllowed | Out-Null }

$aclPaths | ForEach-Object { icacls $_ } | Out-File C:\poc-results\acls.txt -Encoding utf8

# --- environment record --------------------------------------------------------
$mp = Get-MpComputerStatus -ErrorAction SilentlyContinue
[ordered]@{
    vm = '{{VM}}'
    os = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber)
    cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1 Name, NumberOfLogicalProcessors)
    memory_gb = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB, 1)
    python = (& "$root\python\venv\Scripts\python.exe" --version)
    playwright = (& "$root\python\venv\Scripts\python.exe" -m playwright --version)
    defender_realtime = $mp.RealTimeProtectionEnabled
    defender_version = $mp.AMProductVersion
} | ConvertTo-Json -Depth 4 | Set-Content C:\poc-results\environment.json -Encoding utf8

# --- start the run as the agent account ----------------------------------------
@"
@echo off
"$root\bin\isolation.exe" run --out C:\poc-results\run --hello {{HELLO}} --browser {{BROWSER}} --concurrent 2 --net 1.1.1.1:443,9.9.9.9:443 > C:\poc-results\run-stdout.txt 2>&1
echo exit %ERRORLEVEL% > C:\poc-results\run-exit.txt
"@ | Set-Content "$root\bin\run.cmd" -Encoding ascii
Remove-Item C:\poc-results\run-exit.txt -ErrorAction SilentlyContinue
# Attempt directories left by earlier runs (an administrator takes ownership first).
Get-ChildItem C:\arp\work\attempts | ForEach-Object {
    takeown /F $_.FullName /R /D Y | Out-Null; icacls $_.FullName /reset /T /Q | Out-Null; Remove-Item -Recurse -Force $_.FullName }
$task = 'arpoc04-run'
Stop-ScheduledTask $task -ErrorAction SilentlyContinue
Get-Process isolation -ErrorAction SilentlyContinue | Stop-Process -Force
Unregister-ScheduledTask $task -Confirm:$false -ErrorAction SilentlyContinue
if (Test-Path C:\poc-results\run) { Remove-Item -Recurse -Force C:\poc-results\run }
Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute cmd.exe -Argument "/c $root\bin\run.cmd") -User "$env:COMPUTERNAME\$agent" -Password $pw `
    -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 3)) | Out-Null
$pw = $null; $secure = $null
Start-ScheduledTask $task
Start-Sleep 20
Get-Content C:\poc-results\run-stdout.txt -ErrorAction SilentlyContinue | Select-Object -Last 15
