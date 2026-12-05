# Helpers of the installation tests (ADR-014, installer/tests/README.md). They run in PowerShell 7 on a disposable
# Windows Server (a GitHub-hosted runner or an Azure VM), as an administrator unless a scenario says otherwise.
# Every password here is random, made for the run, used only on that machine and never printed.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$script:Work = Join-Path $env:RUNNER_TEMP 'arp-installer-tests'
if (-not $env:RUNNER_TEMP) { $script:Work = 'C:\arp-installer-tests' }
New-Item -ItemType Directory -Force $script:Work | Out-Null
$script:Logs = Join-Path $script:Work 'logs'
New-Item -ItemType Directory -Force $script:Logs | Out-Null
$script:ProgramRoot = Join-Path $env:ProgramFiles 'AutomatRPA'
$script:DataRoot = Join-Path $env:ProgramData 'AutomatRpa'
$script:Failures = [Collections.Generic.List[string]]::new()

function Step([string] $What) { Write-Host "`n== $What" -ForegroundColor Cyan }

function Check([bool] $Condition, [string] $What) {
    if ($Condition) { Write-Host "  ok   $What" -ForegroundColor Green }
    else { Write-Host "  FAIL $What" -ForegroundColor Red; $script:Failures.Add($What) }
}

function Complete-Scenario([string] $Name) {
    if ($script:Failures.Count -gt 0) {
        Write-Host "`n$Name failed $($script:Failures.Count) check(s):" -ForegroundColor Red
        $script:Failures | ForEach-Object { Write-Host "  - $_" }
        exit 1
    }
    Write-Host "`n$Name passed" -ForegroundColor Green
    exit 0
}

function New-TestPassword {
    $bytes = [byte[]]::new(24)
    [Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    'Arp!' + [Convert]::ToBase64String($bytes).Replace('+', 'x').Replace('/', 'y').TrimEnd('=') + '9a'
}

# Runs a program and returns its exit code; the program's own log goes to $Logs.
function Invoke-Program([string] $File, [string[]] $Arguments, [int] $TimeoutMinutes = 20) {
    Write-Host "  > $(Split-Path $File -Leaf) $($Arguments -join ' ')"
    # Waits for this process only (Start-Process -Wait also waits for every process it started), and never forever.
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru -NoNewWindow
    $null = $process.Handle   # keeps the handle open, so the exit code stays readable
    if (-not $process.WaitForExit($TimeoutMinutes * 60 * 1000)) {
        Write-Host "  < still running after $TimeoutMinutes minutes: stopped"
        Get-CimInstance Win32_Process | Where-Object { $_.ParentProcessId -eq $process.Id } | ForEach-Object { Write-Host "    child: $($_.Name) $($_.CommandLine)" }
        $process.Kill($true)
        return -1
    }
    Write-Host "  < exit $($process.ExitCode)"
    $process.ExitCode
}

# The setup program, unattended, with its log.
function Invoke-Setup([string] $Bundle, [string] $Action, [string] $Log, [string[]] $Variables = @()) {
    $arguments = @()
    if ($Action -ne 'install') { $arguments += "/$Action" }
    $arguments += @('/quiet', '/norestart', '/log', "`"$(Join-Path $script:Logs $Log)`"") + $Variables
    Invoke-Program $Bundle $arguments
}

# A package, unattended, with its verbose log.
function Invoke-Msi([string] $Action, [string] $Package, [string] $Log, [string[]] $Properties = @()) {
    $switch = @{ install = '/i'; uninstall = '/x'; repair = '/fa' }[$Action]
    Invoke-Program 'msiexec.exe' (@($switch, "`"$Package`"", '/qn', '/norestart', '/l*v', "`"$(Join-Path $script:Logs $Log)`"") + $Properties)
}

# The installed CLI of the newest version folder.
function Get-Cli {
    $folder = Get-ChildItem $script:ProgramRoot -Directory -ErrorAction SilentlyContinue | Where-Object { Test-Path (Join-Path $_.FullName 'cli\automatrpa.exe') } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (-not $folder) { throw "no installed CLI under $script:ProgramRoot" }
    Join-Path $folder.FullName 'cli\automatrpa.exe'
}

# The CLI with secrets on its standard input, one per line (never as arguments).
function Invoke-Cli([string[]] $Arguments, [string[]] $Lines = @(), [string] $Cli = (Get-Cli)) {
    $info = [Diagnostics.ProcessStartInfo]::new($Cli)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.RedirectStandardInput = $true; $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $process = [Diagnostics.Process]::Start($info)
    foreach ($line in $Lines) { $process.StandardInput.WriteLine($line) }
    $process.StandardInput.Close()
    $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    [pscustomobject]@{ Code = $process.ExitCode; Out = $out.Result.Trim(); Err = $err.Result.Trim() }
}

function Assert-Cli($Result, [string] $What, [switch] $Quiet) {
    Check ($Result.Code -eq 0) "$What (exit $($Result.Code))"
    # Written to the host, never to the pipeline: a function that calls this returns only its own value.
    if (-not $Quiet -and $Result.Out) { $Result.Out -split "`n" | ForEach-Object { Write-Host "    $_" } }
    if ($Result.Err) { $Result.Err -split "`n" | ForEach-Object { Write-Host "    stderr: $_" } }
    if ($Result.Code -ne 0) { throw "$What failed" }
}

function Wait-Until([scriptblock] $Condition, [int] $Seconds = 180) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) {
        if (& $Condition) { return $true }
        Start-Sleep -Seconds 3
    }
    $false
}

# The core's administration channel answers.
function Wait-Core { Wait-Until { (Invoke-Cli @('admin', 'status')).Code -eq 0 } }

# The agent's administration channel answers.
function Wait-Agent { Wait-Until { (Invoke-Cli @('slot', 'status')).Code -eq 0 } }

# --- The public API (self-signed certificate of the test installation: not checked, on this machine only) ----------
$script:ApiBase = 'https://localhost:8443/api/v1'

function Invoke-Api([string] $Method, [string] $Path, $Body, $Session, [string] $Csrf) {
    $headers = @{}
    if ($Csrf) { $headers['X-CSRF-Token'] = $Csrf }
    $call = @{ Uri = "$script:ApiBase/$Path"; Method = $Method; WebSession = $Session; Headers = $headers; ContentType = 'application/json'; SkipCertificateCheck = $true; SkipHttpErrorCheck = $true }
    if ($null -ne $Body) { $call.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10 -Compress)) }
    $answer = Invoke-WebRequest @call
    $text = $answer.Content
    if ($text -is [byte[]]) { $text = [Text.Encoding]::UTF8.GetString($text) }
    [pscustomobject]@{ Status = [int]$answer.StatusCode; Body = $(if ($text) { try { $text | ConvertFrom-Json } catch { $text } }) }
}

function Open-ApiSession([string] $User, [string] $Password) {
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $login = Invoke-Api 'POST' 'session' @{ username = $User; password = $Password } $session
    [pscustomobject]@{ Status = $login.Status; Session = $session; Csrf = $login.Body.csrfToken; Body = $login.Body }
}

# --- What an installation must look like ----------------------------------------------------------------------------

function Get-ServiceCommandLine([string] $Name) {
    (Get-CimInstance Win32_Service -Filter "Name='$Name'").PathName
}

# Only SYSTEM, Administrators and TrustedInstaller (and the owner, CREATOR OWNER) may change the folder (RNF-003).
function Test-AdminOnlyWrite([string] $Path) {
    $allowed = 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', 'S-1-3-0'
    $write = [Security.AccessControl.FileSystemRights]'Write, Delete, ChangePermissions, TakeOwnership, AppendData, CreateDirectories, CreateFiles'
    $acl = Get-Acl $Path
    $bad = $acl.Access | Where-Object {
        $_.AccessControlType -eq 'Allow' -and ($_.FileSystemRights -band $write) -ne 0 -and
        $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -notin $allowed
    }
    if ($bad) { $bad | ForEach-Object { Write-Host "    writable by $($_.IdentityReference): $($_.FileSystemRights)" } }
    -not $bad
}

function Assert-Server([string] $Version, [switch] $Unconfigured) {
    $service = Get-Service AutomatRpaCore -ErrorAction SilentlyContinue
    Check ($null -ne $service -and $service.Status -eq 'Running') 'AutomatRpaCore runs'
    $line = Get-ServiceCommandLine 'AutomatRpaCore'
    Check ($line -like "*\AutomatRPA\$Version\core\AutomatRpa.Core.Host.exe*") "the core service runs version $Version ($line)"
    $account = (Get-CimInstance Win32_Service -Filter "Name='AutomatRpaCore'").StartName
    Check ($account -like 'NT SERVICE\*') "the core runs under its virtual account ($account), not SYSTEM"
    Check (Test-AdminOnlyWrite (Join-Path $script:ProgramRoot $Version)) 'only administrators can change the program folder'
    if ($Unconfigured) {
        # The web console needs the TLS certificate of the initial setup: before it, only the local admin channel answers.
        Check ((Invoke-Cli @('admin', 'status')).Out -match 'configured: no') 'the installation waits for its initial setup'
    } else {
        Check ($null -ne (Get-NetTCPConnection -State Listen -LocalPort 8443 -ErrorAction SilentlyContinue)) 'the web console listens on 8443'
    }
    Check ($null -ne (Get-NetFirewallRule -DisplayName 'AutomatRPA core' -ErrorAction SilentlyContinue)) 'the inbound firewall rule exists'
    $ports = (Get-NetFirewallRule -DisplayName 'AutomatRPA core' -ErrorAction SilentlyContinue | Get-NetFirewallPortFilter).LocalPort
    Check (@($ports | Sort-Object) -join ',' -eq '7443,8443') "the rule opens only the two ports ($($ports -join ','))"
    if (-not $Unconfigured) {
        $page = Invoke-WebRequest -Uri 'https://localhost:8443/' -SkipCertificateCheck -SkipHttpErrorCheck
        Check ($page.StatusCode -eq 200) "the web console answers ($($page.StatusCode))"
    }
    $path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    Check ($path -like "*\AutomatRPA\$Version\cli*") 'the CLI is on the system PATH'
}

function Assert-Runtime([string] $Version) {
    $service = Get-Service AutomatRpaAgent -ErrorAction SilentlyContinue
    Check ($null -ne $service -and $service.Status -eq 'Running') 'AutomatRpaAgent runs'
    $line = Get-ServiceCommandLine 'AutomatRpaAgent'
    Check ($line -like "*\AutomatRPA\$Version\agent\AutomatRpa.Agent.exe*") "the agent service runs version $Version"
    Check ($line -like "*\AutomatRPA\$Version\python\python.exe*") 'the agent uses the private Python'
    $slots = @(Get-LocalUser -Name 'arp-slot-*' -ErrorAction SilentlyContinue)
    Check ($slots.Count -ge 1) "the slot accounts exist ($($slots.Count))"
    $admins = @(Get-LocalGroupMember -SID 'S-1-5-32-544' | Where-Object Name -like '*arp-slot-*')
    Check ($admins.Count -eq 0) 'no slot account is an administrator (ADR-006)'
}

function Assert-Removed {
    Check ($null -eq (Get-Service AutomatRpaCore -ErrorAction SilentlyContinue)) 'the core service is gone'
    Check ($null -eq (Get-Service AutomatRpaAgent -ErrorAction SilentlyContinue)) 'the agent service is gone'
    Check ($null -eq (Get-NetFirewallRule -DisplayName 'AutomatRPA core' -ErrorAction SilentlyContinue)) 'the firewall rule is gone'
    Check (@(Get-LocalUser -Name 'arp-slot-*' -ErrorAction SilentlyContinue).Count -eq 0) 'the slot accounts are gone'
    $left = @(Get-ChildItem $script:ProgramRoot -Recurse -File -ErrorAction SilentlyContinue)
    Check ($left.Count -eq 0) "no program file is left ($($left.Count))"
}

# --- A real automation ------------------------------------------------------------------------------------------------

# The initial setup through the CLI, as the guide shows, with a development environment so a developer can run a
# flow (DEC-27). Returns the administrator's name and password.
function Initialize-Installation([string] $Mode = 'development') {
    $admin = [pscustomobject]@{ User = 'arp-admin'; Password = (New-TestPassword) }
    $recovery = Join-Path $script:Work ("recovery-" + [Guid]::NewGuid().ToString('n') + '.key')
    Assert-Cli (Invoke-Cli @('setup', '--name', 'arp-installer-test', '--mode', $Mode, '--admin', $admin.User,
        '--tls-self-signed', "localhost,$($env:COMPUTERNAME.ToLowerInvariant())", '--recovery-key-out', $recovery) @($admin.Password, (New-TestPassword))) 'initial setup'
    Check (Test-Path $recovery) 'the recovery key was written to its new file'
    Remove-Item $recovery
    $admin
}

function Register-Runtime([string] $Environment = 'development', [string] $Core = 'https://localhost:7443') {
    $code = Invoke-Cli @('agent', 'enrollment-code', '--environment', $Environment)
    Assert-Cli $code 'enrollment code' -Quiet
    Check (Wait-Agent) 'the agent administration channel answers'
    Assert-Cli (Invoke-Cli @('agent', 'enroll', '--core', $Core, '--name', "agent-$($env:COMPUTERNAME.ToLowerInvariant())") @($code.Out)) 'agent enroll'
}

# A developer in the environment, made once per test (DEC-27: in development a developer writes and runs flows).
function New-Developer($Admin, [string] $Environment = 'development') {
    $session = Open-ApiSession $Admin.User $Admin.Password
    Check ($session.Status -eq 200) "the administrator signs in ($($session.Status))"
    $developer = [pscustomobject]@{ User = 'arp-dev'; Password = (New-TestPassword) }
    $created = Invoke-Api 'POST' 'users' @{ username = $developer.User; displayName = 'Installer test developer'; password = $developer.Password } $session.Session $session.Csrf
    Check ($created.Status -eq 201) "create the developer ($($created.Status))"
    $grant = Invoke-Api 'POST' 'role-grants' @{ userId = $created.Body.id; role = 'developer'; environment = $Environment } $session.Session $session.Csrf
    Check ($grant.Status -in 200, 201) "grant the developer role ($($grant.Status))"
    $developer
}

# A flow with the standard step std.data.csv_sum (standard library of Python only). Returns its id.
function Publish-CheckFlow($Developer, [string] $Environment = 'development') {
    $dev = Open-ApiSession $Developer.User $Developer.Password
    Check ($dev.Status -eq 200) "the developer signs in ($($dev.Status))"
    $content = @"
schema: automatrpa/flow/v1
id: arp_installer_check
steps:
  - id: total
    uses: std.data.csv_sum@1.0.0
    with:
      csv: "item,amount\nfake-a,10.50\nfake-b,99.99\nfake-c,0.01\n"
      column: amount
    timeout: 120s
  - id: exact
    choose:
      - when: `${{ steps.total.outputs.total != decimal("110.50") || steps.total.outputs.rows != 3 }}
        steps:
          - id: wrong_total
            stop: { status: failed, message: "the step computed a wrong total" }
"@
    $folders = Invoke-Api 'GET' "folders?environment=$Environment" $null $dev.Session
    $created = Invoke-Api 'POST' 'flows' @{ environment = $Environment; folderId = $folders.Body.items[0].id; content = $content; message = 'installer test' } $dev.Session $dev.Csrf
    Check ($created.Status -eq 201) "publish the flow ($($created.Status)) $(if ($created.Status -ne 201) { $created.Body | ConvertTo-Json -Depth 8 -Compress })"
    $created.Body.id
}

# A property of an API object, or null when the object has none (the scripts run in strict mode).
function Get-Field($Object, [string] $Name) {
    if ($null -ne $Object -and $Object.PSObject.Properties[$Name]) { $Object.$Name } else { $null }
}

# What the services say about themselves, after a failed run: their channels and the end of their logs.
function Show-Diagnostics {
    foreach ($command in @(@('admin', 'status'), @('slot', 'status'))) {
        $result = Invoke-Cli $command
        Write-Host "    automatrpa $($command -join ' '): exit $($result.Code)"
        "$($result.Out)`n$($result.Err)" -split "`n" | Where-Object { $_ } | ForEach-Object { Write-Host "      $_" }
    }
    Get-ChildItem $script:DataRoot -Recurse -File -Filter '*.log' -ErrorAction SilentlyContinue | Where-Object FullName -notlike '*\installer\*' |
        Sort-Object LastWriteTime -Descending | Select-Object -First 4 | ForEach-Object {
            Write-Host "    --- $($_.FullName)"
            Get-Content $_.FullName -Tail 60 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "      $_" }
        }
}

# Runs the flow: the run must succeed with the exact total, computed by the step in an isolated slot. Returns the
# run's id.
function Invoke-Automation($Developer, [string] $FlowId) {
    $dev = Open-ApiSession $Developer.User $Developer.Password
    Check ($dev.Status -eq 200) "the developer signs in ($($dev.Status))"
    $run = Invoke-Api 'POST' 'runs' @{ flow = @{ id = $FlowId } } $dev.Session $dev.Csrf
    Check ($run.Status -in 200, 201, 202) "start the run ($($run.Status)) $(if ($run.Status -ge 300) { $run.Body | ConvertTo-Json -Depth 6 -Compress })"
    $runId = $run.Body.id
    $script:RunState = $null
    [void](Wait-Until { $script:RunState = Invoke-Api 'GET' "runs/$runId" $null $dev.Session; $script:RunState.Body.state -notin 'queued', 'running' } 600)
    $state = $script:RunState
    # The flow stops as failed unless the step computed exactly 110.50 over 3 rows, so success proves the total.
    Check ($state.Body.state -eq 'succeeded') "the run $runId succeeded with the exact total ($($state.Body.state) $(Get-Field $state.Body failureCategory))"
    if ($state.Body.state -ne 'succeeded') {
        $steps = Invoke-Api 'GET' "runs/$runId/step-runs" $null $dev.Session
        foreach ($step in @($steps.Body.items)) {
            $detail = Invoke-Api 'GET' "step-runs/$($step.id)" $null $dev.Session
            Write-Host "    step $($step.nodeId) $($step.state) $(Get-Field $step failureCategory) $(Get-Field $step pendingReason)"
            foreach ($attempt in @(Get-Field $detail.Body attempts | Where-Object { $_ })) { Write-Host "      attempt $($attempt.number) $($attempt.state) $(Get-Field $attempt error | ConvertTo-Json -Compress -Depth 6)" }
        }
        Show-Diagnostics
    }
    $runId
}

# The ids of the runs the installation remembers (history kept by an upgrade).
function Get-RunIds($Developer, [string] $Environment = 'development') {
    $session = Open-ApiSession $Developer.User $Developer.Password
    $runs = Invoke-Api 'GET' "runs?environment=$Environment&limit=200" $null $session.Session
    @($runs.Body.items | ForEach-Object id)
}
