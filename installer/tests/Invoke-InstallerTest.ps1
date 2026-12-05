<#
.SYNOPSIS
  One installation test scenario of the AutomatRPA installers (ADR-014, RNF-010), on a disposable Windows Server.

.DESCRIPTION
  -Scenario:
    standalone   the setup program unattended on a server without the .NET runtime (it installs it), initial setup
                 and enrollment with the CLI, a real automation, then repair, uninstall (data kept), reinstall on the
                 kept data and a second run, then uninstall
    split        AutomatRPA-Server-x64.msi, then AutomatRPA-Runtime-x64.msi with msiexec, the runtime enrolled with
                 the server's runtime port as a remote server, a real automation, then removal of each package
    upgrade      the setup program of an earlier version (-PreviousDir), setup and a run, then this version's setup
                 program over it: the version, the data, the run history, the settings and the enrollment are kept
    takeover     the release ZIPs of an earlier version installed by hand with the CLI, as the 1.0 guide says
                 (-PreviousZipDir), then this version's setup program takes the installation over and keeps it
    failures     a busy port (the installation fails, rolls back and leaves nothing), the same setup after the port is
                 freed, an installation by a user who is not an administrator (refused, nothing changed), and an
                 older setup program over a newer installation (refused)
    signature    the Authenticode signatures of the installers and of the product's binaries inside them
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('standalone', 'split', 'upgrade', 'takeover', 'failures', 'signature')] [string] $Scenario,
    [Parameter(Mandatory)] [string] $InstallersDir,
    [Parameter(Mandatory)] [string] $Version,
    [string] $PreviousDir,
    [string] $PreviousVersion,
    [string] $PreviousZipDir
)

. (Join-Path $PSScriptRoot 'common.ps1')
$InstallersDir = (Resolve-Path $InstallersDir).Path
$Bundle = Join-Path $InstallersDir 'AutomatRPA-Setup-x64.exe'
$ServerMsi = Join-Path $InstallersDir 'AutomatRPA-Server-x64.msi'
$RuntimeMsi = Join-Path $InstallersDir 'AutomatRPA-Runtime-x64.msi'

function Test-Standalone {
    Step 'a server without the .NET runtime'
    # The runner's own .NET goes aside, so the setup program must install the runtimes it carries (offline: they are
    # inside it, nothing is downloaded).
    $dotnet = Join-Path $env:ProgramFiles 'dotnet'
    # Some runner images register .NET 10 (and later) runtime packages with Windows Installer: they are removed first, or the
    # setup program would see them installed while their files are aside.
    $keys = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    $removed = @(Get-ItemProperty $keys -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -match '^Microsoft (\.NET|ASP\.NET Core) .*(Runtime|Host|Host FX Resolver).* 1\d\.' -and $_.PSChildName -match '^\{' } |
        ForEach-Object {
            Write-Host "  removing $($_.DisplayName) from the runner"
            [void](Invoke-Program 'msiexec.exe' @('/x', $_.PSChildName, '/qn', '/norestart'))
            $_.PSChildName
        })
    # Visual Studio on the runner holds a reference on those packages' dependency providers, so the providers outlive
    # the removal; the providers of the packages removed above go too (each names its package's product code).
    Get-ChildItem 'HKLM:\SOFTWARE\Classes\Installer\Dependencies' -ErrorAction SilentlyContinue |
        Where-Object { $removed -contains $_.GetValue('') } |
        ForEach-Object {
            Write-Host "  removing the dependency provider $($_.PSChildName) of a removed package"
            Remove-Item $_.PSPath -Recurse -Force
        }
    # Windows Installer's own record covers every context (per machine and per user), which the Uninstall keys above
    # do not: a .NET runtime product still recorded there is removed too, and listed.
    Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\*\Products\*\InstallProperties' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -match '\.NET' } |
        ForEach-Object {
            $sid = Split-Path (Split-Path (Split-Path $_.PSParentPath -Parent) -Parent) -Leaf
            Write-Host "  still recorded by Windows Installer: $($_.DisplayName) $($_.DisplayVersion) ($sid)"
            if ($_.DisplayName -match '^Microsoft (\.NET|ASP\.NET Core) .*(Runtime|Host|Host FX Resolver).* 1\d\.' -and
                $_.PSObject.Properties['UninstallString'] -and $_.UninstallString -match '(\{[0-9A-Fa-f-]{36}\})') {
                [void](Invoke-Program 'msiexec.exe' @('/x', $Matches[1], '/qn', '/norestart'))
            }
        }
    if (Test-Path $dotnet) { Rename-Item $dotnet 'dotnet-runner-aside' }
    $env:DOTNET_ROOT = $null
    Check (-not (Test-Path (Join-Path $dotnet 'shared\Microsoft.AspNetCore.App'))) 'no ASP.NET Core runtime before the setup'

    Step 'install, unattended'
    $code = Invoke-Setup $Bundle 'install' 'standalone-install.log' @('Mode=Standalone')
    Check ($code -in 0, 3010) "the setup program succeeded ($code)"
    Check (Test-Path (Join-Path $dotnet 'shared\Microsoft.AspNetCore.App')) 'the setup program installed the ASP.NET Core runtime'
    Check (Wait-Core) 'the core answers'
    Assert-Server $Version -Unconfigured
    Assert-Runtime $Version

    Step 'initial setup, enrollment and a real automation'
    $admin = Initialize-Installation
    Register-Runtime
    $developer = New-Developer $admin
    $flow = Publish-CheckFlow $developer
    $first = Invoke-Automation $developer $flow

    Step 'repair'
    $code = Invoke-Setup $Bundle 'repair' 'standalone-repair.log'
    Check ($code -in 0, 3010) "the repair succeeded ($code)"
    Check (Wait-Core) 'the core answers after the repair'
    Assert-Server $Version
    Assert-Runtime $Version
    [void](Invoke-Automation $developer $flow)

    Step 'uninstall: the data stays'
    $code = Invoke-Setup $Bundle 'uninstall' 'standalone-uninstall.log'
    Check ($code -in 0, 3010) "the removal succeeded ($code)"
    Assert-Removed
    Check (Test-Path (Join-Path $script:DataRoot 'core')) 'the data folder of the server is kept'
    Check (Test-Path (Join-Path $dotnet 'shared\Microsoft.AspNetCore.App')) 'the .NET runtime stays (other programs may use it)'

    Step 'install again on the kept data'
    $code = Invoke-Setup $Bundle 'install' 'standalone-reinstall.log' @('Mode=Standalone')
    Check ($code -in 0, 3010) "the second installation succeeded ($code)"
    Check (Wait-Core) 'the core answers'
    Check ((Invoke-Cli @('admin', 'status')).Out -match 'configured: yes') 'the installation is configured from its kept data'
    # The agent's state was kept too: its enrollment survives.
    Check (Wait-Agent) 'the agent answers'
    $runs = Get-RunIds $developer
    Check ($runs -contains $first) 'the run history is kept'
    [void](Invoke-Automation $developer $flow)

    Step 'uninstall'
    Check ((Invoke-Setup $Bundle 'uninstall' 'standalone-uninstall-2.log') -in 0, 3010) 'the final removal succeeded'
    Assert-Removed
}

function Test-Split {
    Step 'the server package'
    Check ((Invoke-Msi 'install' $ServerMsi 'server-install.log') -in 0, 3010) 'AutomatRPA-Server-x64.msi installed'
    Check (Wait-Core) 'the core answers'
    Assert-Server $Version -Unconfigured
    Check ($null -eq (Get-Service AutomatRpaAgent -ErrorAction SilentlyContinue)) 'the server package installs no agent'
    $admin = Initialize-Installation
    Assert-Server $Version

    Step 'the runtime package, enrolled with the server as a remote one'
    Check ((Invoke-Msi 'install' $RuntimeMsi 'runtime-install.log' @('SLOTS=3')) -in 0, 3010) 'AutomatRPA-Runtime-x64.msi installed'
    Assert-Runtime $Version
    Check (@(Get-LocalUser -Name 'arp-slot-*').Count -eq 3) 'the runtime has the three slots asked for'
    # Another machine reaches the server by its name; this test reaches it by this computer's name over TCP, the
    # same path a remote runtime takes (the core's certificate is pinned by the enrollment code).
    Register-Runtime 'development' "https://$($env:COMPUTERNAME.ToLowerInvariant()):7443"
    $developer = New-Developer $admin
    [void](Invoke-Automation $developer (Publish-CheckFlow $developer))

    Step 'remove each package'
    Check ((Invoke-Msi 'uninstall' $RuntimeMsi 'runtime-uninstall.log') -in 0, 3010) 'the runtime package removed'
    Check ($null -eq (Get-Service AutomatRpaAgent -ErrorAction SilentlyContinue)) 'the agent service is gone'
    Check ((Get-Service AutomatRpaCore).Status -eq 'Running') 'the core keeps running'
    Check (Test-Path (Get-Cli)) 'the CLI stays with the server package'
    Check ((Invoke-Msi 'uninstall' $ServerMsi 'server-uninstall.log') -in 0, 3010) 'the server package removed'
    Assert-Removed
}

function Test-Upgrade {
    $previous = Join-Path (Resolve-Path $PreviousDir).Path 'AutomatRPA-Setup-x64.exe'
    Step "install $PreviousVersion"
    Check ((Invoke-Setup $previous 'install' 'upgrade-previous.log' @('Mode=Standalone', 'Slots=3')) -in 0, 3010) "the setup program of $PreviousVersion succeeded"
    Check (Wait-Core) 'the core answers'
    Assert-Server $PreviousVersion -Unconfigured
    $admin = Initialize-Installation
    Assert-Server $PreviousVersion
    Register-Runtime
    $developer = New-Developer $admin
    $flow = Publish-CheckFlow $developer
    $before = Invoke-Automation $developer $flow
    $fingerprint = ((Invoke-Cli @('admin', 'status')).Out -split "`n" | Where-Object { $_ -match 'fingerprint' })

    Step "upgrade to $Version"
    $code = Invoke-Setup $Bundle 'install' 'upgrade.log'
    Check ($code -in 0, 3010) "the upgrade succeeded ($code)"
    Check (Wait-Core) 'the core answers'
    Assert-Server $Version
    Assert-Runtime $Version
    Check (-not (Test-Path (Join-Path $script:ProgramRoot $PreviousVersion))) "the folder of $PreviousVersion is removed"
    Check (@(Get-LocalUser -Name 'arp-slot-*').Count -eq 3) 'the slots are kept'
    $status = (Invoke-Cli @('admin', 'status')).Out
    Check ($status -match 'configured: yes') 'the installation stays configured'
    Check ((($status -split "`n") | Where-Object { $_ -match 'fingerprint' }) -eq $fingerprint) 'the TLS certificate is kept (enrolled runtimes keep their pin)'
    Check ((Get-RunIds $developer) -contains $before) 'the run history is kept'
    Check (-not (Test-Path (Join-Path $script:DataRoot 'installer\core\journal.json'))) 'no upgrade journal is left'
    [void](Invoke-Automation $developer $flow)

    Step 'the same version again: nothing to do'
    Check ((Invoke-Setup $Bundle 'install' 'upgrade-again.log') -in 0, 3010) 'running the setup program again succeeds'
    Assert-Server $Version
}

function Test-Takeover {
    Step "install $PreviousVersion by hand from its release ZIPs"
    $root = Join-Path $script:ProgramRoot $PreviousVersion
    foreach ($part in 'core', 'agent', 'cli') {
        $zip = Get-ChildItem $PreviousZipDir -Filter "automatrpa-$part-$PreviousVersion-win-x64.zip" | Select-Object -First 1
        if (-not $zip) { throw "no automatrpa-$part-$PreviousVersion-win-x64.zip in $PreviousZipDir" }
        Expand-Archive -Path $zip.FullName -DestinationPath (Join-Path $root $part)
    }
    $oldCli = Join-Path $root 'cli\AutomatRpa.Cli.exe'
    $python = (Get-Command python -ErrorAction Stop).Source
    Assert-Cli (Invoke-Cli @('install', 'core', '--binary', (Join-Path $root 'core\AutomatRpa.Core.Host.exe')) -Cli $oldCli) 'install core (1.0)'
    Check (Wait-Until { (Invoke-Cli @('admin', 'status') -Cli $oldCli).Code -eq 0 }) 'the 1.0 core answers'
    $admin = [pscustomobject]@{ User = 'arp-admin'; Password = (New-TestPassword) }
    $recovery = Join-Path $script:Work 'takeover-recovery.key'
    Assert-Cli (Invoke-Cli @('setup', '--name', 'arp-takeover', '--mode', 'development', '--admin', $admin.User, '--tls-self-signed', 'localhost',
        '--recovery-key-out', $recovery) @($admin.Password, (New-TestPassword)) -Cli $oldCli) 'setup (1.0)'
    Remove-Item $recovery
    $code = Invoke-Cli @('agent', 'enrollment-code', '--environment', 'development') -Cli $oldCli
    Assert-Cli $code 'enrollment code (1.0)' -Quiet
    Assert-Cli (Invoke-Cli @('install', 'agent', '--binary', (Join-Path $root 'agent\AutomatRpa.Agent.exe'), '--slots', '2', '--python', $python) -Cli $oldCli) 'install agent (1.0)'
    Check (Wait-Until { (Invoke-Cli @('slot', 'status') -Cli $oldCli).Code -eq 0 }) 'the 1.0 agent answers'
    Assert-Cli (Invoke-Cli @('agent', 'enroll', '--core', 'https://localhost:7443', '--name', 'agent-takeover') @($code.Out) -Cli $oldCli) 'enroll (1.0)'
    $developer = New-Developer $admin
    $flow = Publish-CheckFlow $developer
    $before = Invoke-Automation $developer $flow

    Step "the setup program of $Version takes it over"
    $code = Invoke-Setup $Bundle 'install' 'takeover.log'
    Check ($code -in 0, 3010) "the setup program succeeded ($code)"
    Check (Wait-Core) 'the core answers'
    Assert-Server $Version
    $line = Get-ServiceCommandLine 'AutomatRpaAgent'
    Check ($line -like "*\AutomatRPA\$Version\agent\AutomatRpa.Agent.exe*") 'the agent runs the new version'
    Check ($line -like "*$python*") 'the agent keeps the interpreter it was installed with'
    Check ((Get-RunIds $developer) -contains $before) 'the run history is kept'
    [void](Invoke-Automation $developer $flow)
    Check ((Invoke-Setup $Bundle 'uninstall' 'takeover-uninstall.log') -in 0, 3010) 'the removal succeeded'
    # The folder of the 1.0 ZIP files is not the setup program's: the administrator deletes it (installer guide, 6).
    Check (Test-Path $root) "the hand-made folder of $PreviousVersion is left to the administrator"
    Remove-Item $root -Recurse -Force
    Assert-Removed
}

function Test-Failures {
    Step 'a busy port: the installation fails and rolls back'
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Any, 8443)
    $listener.Start()
    try {
        $code = Invoke-Setup $Bundle 'install' 'failure-port.log' @('Mode=Standalone')
        Check ($code -ne 0 -and $code -ne 3010) "the setup program reports the failure ($code)"
    } finally {
        $listener.Stop()
    }
    Check ($null -eq (Get-Service AutomatRpaCore -ErrorAction SilentlyContinue)) 'no core service is left'
    Check ($null -eq (Get-Service AutomatRpaAgent -ErrorAction SilentlyContinue)) 'no agent service is left'
    Check ($null -eq (Get-NetFirewallRule -DisplayName 'AutomatRPA core' -ErrorAction SilentlyContinue)) 'no firewall rule is left'
    Check (@(Get-ChildItem $script:ProgramRoot -Recurse -File -ErrorAction SilentlyContinue).Count -eq 0) 'no program file is left'

    Step 'the same setup once the port is free'
    $code = Invoke-Setup $Bundle 'install' 'failure-recovered.log' @('Mode=Server')
    Check ($code -in 0, 3010) "the installation succeeded ($code)"
    Check (Wait-Core) 'the core answers'
    Assert-Server $Version -Unconfigured
    Check ((Invoke-Setup $Bundle 'uninstall' 'failure-uninstall.log') -in 0, 3010) 'the removal succeeded'
    Assert-Removed

    Step 'a user who is not an administrator'
    $name = 'arp-standard-user'
    $password = New-TestPassword
    $secure = ConvertTo-SecureString $password -AsPlainText -Force
    New-LocalUser -Name $name -Password $secure -AccountNeverExpires -PasswordNeverExpires -Description 'AutomatRPA installer test (removed at the end)' | Out-Null
    try {
        $credential = [pscredential]::new("$env:COMPUTERNAME\$name", $secure)
        $log = Join-Path $script:Work 'nonadmin.log'
        $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/i', "`"$ServerMsi`"", '/qn', '/l*v', "`"$log`"") -Credential $credential -Wait -PassThru -WorkingDirectory $env:SystemRoot
        Check ($process.ExitCode -ne 0) "the package refuses a standard user ($($process.ExitCode))"
        Check ($null -eq (Get-Service AutomatRpaCore -ErrorAction SilentlyContinue)) 'nothing was installed'
    } finally {
        Remove-LocalUser -Name $name
        $profile = Get-CimInstance Win32_UserProfile | Where-Object { $_.LocalPath -like "*\$name" }
        if ($profile) { $profile | Remove-CimInstance }
    }

    if ($PreviousDir) {
        Step 'an older setup program over this version: refused'
        Check ((Invoke-Setup $Bundle 'install' 'failure-newer-base.log' @('Mode=Server')) -in 0, 3010) "this version ($Version) installed"
        $previous = Join-Path (Resolve-Path $PreviousDir).Path 'AutomatRPA-Setup-x64.exe'
        $code = Invoke-Setup $previous 'install' 'failure-downgrade.log' @('Mode=Server')
        Check ($code -ne 0) "the older setup program refuses to downgrade ($code)"
        Assert-Server $Version -Unconfigured
        Check ((Invoke-Setup $Bundle 'uninstall' 'failure-newer-uninstall.log') -in 0, 3010) 'the removal succeeded'
    }
}

function Test-Signature {
    Step 'Authenticode signatures'
    $files = @($Bundle, $ServerMsi, $RuntimeMsi)
    foreach ($file in $files) {
        $signature = Get-AuthenticodeSignature $file
        Check ($signature.Status -eq 'Valid') "$(Split-Path $file -Leaf) is signed ($($signature.Status), $($signature.SignerCertificate.Subject))"
    }
    $extract = Join-Path $script:Work 'admin-image'
    Check ((Invoke-Program 'msiexec.exe' @('/a', "`"$ServerMsi`"", '/qn', "TARGETDIR=`"$extract`"")) -eq 0) 'the server package unpacks (administrative image)'
    $ours = @(Get-ChildItem $extract -Recurse -Include 'AutomatRpa*.dll', 'AutomatRpa*.exe', 'automatrpa.exe')
    Check ($ours.Count -gt 0) "the package holds the product's binaries ($($ours.Count))"
    $unsigned = @($ours | Where-Object { (Get-AuthenticodeSignature $_.FullName).Status -ne 'Valid' })
    Check ($unsigned.Count -eq 0) "every product binary is signed ($($unsigned.Count) not)"
}

switch ($Scenario) {
    'standalone' { Test-Standalone }
    'split' { Test-Split }
    'upgrade' { Test-Upgrade }
    'takeover' { Test-Takeover }
    'failures' { Test-Failures }
    'signature' { Test-Signature }
}
Complete-Scenario $Scenario
