<#
.SYNOPSIS
  Builds the AutomatRPA installers (ADR-014) from the release ZIPs of eng/release.py.

.DESCRIPTION
  Stages the core, the agent and the CLI of one release, the pinned prerequisites (prerequisites.json, each checked
  against its hash), the setup interface and the assets, then builds:

    AutomatRPA-Server-x64.msi     the server: core service, web console, API and CLI
    AutomatRPA-Runtime-x64.msi    the runtime: agent service, private Python and CLI
    AutomatRPA-Setup-x64.exe      the setup program: both packages, the .NET runtimes and the wizard, offline
    AutomatRPA-Portable-x64.zip   the same files without an installer, for the CLI's install commands

  With a signing certificate (-CertificateThumbprint, or ARP_SIGN_THUMBPRINT), every executable file of the
  packages, the packages and the setup program are signed with signtool and timestamped (RFC 3161). The setup
  program's engine is detached, signed and reattached first, as WiX requires. Without one, nothing is signed and
  the script says so. -TestCertificate makes a throwaway self-signed certificate in the current user's store, for the
  installation tests only (never for a release).

  Runs on Windows with the .NET SDK of installer/global.json. Nothing here needs administrator rights.

.EXAMPLE
  python eng/release.py build --out out/release --version 1.1.0
  pwsh installer/build.ps1 -Version 1.1.0 -ReleaseDir out/release -OutDir out/installers
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $ReleaseDir,
    [Parameter(Mandatory)] [string] $OutDir,
    [string] $CacheDir = (Join-Path ([IO.Path]::GetTempPath()) 'automatrpa-prerequisites'),
    [string] $CertificateThumbprint = $env:ARP_SIGN_THUMBPRINT,
    [string] $TimestampUrl = $(if ($env:ARP_SIGN_TIMESTAMP_URL) { $env:ARP_SIGN_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }),
    [switch] $TestCertificate
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$installer = $PSScriptRoot
$root = Split-Path $installer -Parent

if ($Version -notmatch '^(\d+\.\d+\.\d+)(-[0-9A-Za-z.]+)?$') { throw "$Version is not a version x.y.z[-label]" }
# Windows Installer and Burn take numbers only; the label stays in the file versions of the release ZIPs.
$numeric = $Matches[1]
$parts = $numeric.Split('.') | ForEach-Object { [int]$_ }
if ($parts[0] -gt 255 -or $parts[1] -gt 255 -or $parts[2] -gt 65535) { throw "$numeric is out of the range of a Windows Installer version" }

function Invoke-Checked([string] $File, [string[]] $Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File $($Arguments -join ' ') exited with $LASTEXITCODE" }
}

function Get-Prerequisite([pscustomobject] $Entry) {
    New-Item -ItemType Directory -Force $CacheDir | Out-Null
    $path = Join-Path $CacheDir $Entry.name
    $algorithm = if ($Entry.PSObject.Properties.Name -contains 'sha512') { 'SHA512' } else { 'SHA256' }
    $expected = if ($algorithm -eq 'SHA512') { $Entry.sha512 } else { $Entry.sha256 }
    if (-not (Test-Path $path) -or (Get-FileHash $path -Algorithm $algorithm).Hash -ne $expected.ToUpperInvariant()) {
        Write-Host "downloading $($Entry.url)"
        $partial = "$path.partial"
        Invoke-WebRequest -Uri $Entry.url -OutFile $partial -UseBasicParsing
        $actual = (Get-FileHash $partial -Algorithm $algorithm).Hash
        if ($actual -ne $expected.ToUpperInvariant()) {
            Remove-Item $partial
            throw "$($Entry.name): $algorithm $actual is not the pinned $expected (installer/prerequisites.json)"
        }
        Move-Item -Force $partial $path
    }
    return $path
}

function Expand-Release([string] $Name, [string] $Target) {
    $zip = Join-Path $ReleaseDir "$Name-$Version-win-x64.zip"
    if (-not (Test-Path $zip)) { throw "missing $($zip): build the release first (eng/release.py build)" }
    Expand-Archive -Path $zip -DestinationPath $Target
}

New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

# --- Signing -------------------------------------------------------------------------------------------------------
$signtool = $null
if ($TestCertificate) {
    # A throwaway code-signing certificate for the installation tests: the tests trust it on their own machine only.
    $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=AutomatRPA Test Signing (not trusted)' `
        -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -NotAfter (Get-Date).AddDays(2)
    $CertificateThumbprint = $certificate.Thumbprint
    $TimestampUrl = ''
    Export-Certificate -Cert $certificate -FilePath (Join-Path $OutDir 'test-signing.cer') | Out-Null
}
if ($CertificateThumbprint) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $signtool = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (-not $signtool) { throw 'signtool.exe not found: install the Windows SDK signing tools' }
    Write-Host "signing with the certificate $CertificateThumbprint"
} else {
    Write-Warning 'no signing certificate: the installers are not signed (ARP_SIGN_THUMBPRINT, docs/operations/code-signing.md)'
}

function Invoke-Sign([string[]] $Files) {
    if (-not $signtool -or $Files.Count -eq 0) { return }
    $arguments = @('sign', '/sha1', $CertificateThumbprint, '/fd', 'SHA256', '/d', 'AutomatRPA', '/du', 'https://automatrpa.org')
    if ($TimestampUrl) { $arguments += @('/tr', $TimestampUrl, '/td', 'SHA256') }
    # signtool takes many files at once; batches keep the command line short.
    for ($i = 0; $i -lt $Files.Count; $i += 50) {
        Invoke-Checked $signtool ($arguments + $Files[$i..([Math]::Min($i + 49, $Files.Count - 1))])
    }
}

# --- Stage ---------------------------------------------------------------------------------------------------------
$ReleaseDir = (Resolve-Path $ReleaseDir).Path
$work = Join-Path $installer 'obj'
$stage = Join-Path $work 'stage'
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Force $stage | Out-Null

Expand-Release 'automatrpa-core' (Join-Path $stage 'core')
Expand-Release 'automatrpa-agent' (Join-Path $stage 'agent')
Expand-Release 'automatrpa-cli' (Join-Path $stage 'cli')
# The CLI's name in the guides and on the PATH. The app host finds AutomatRpa.Cli.dll by the name inside it.
Copy-Item (Join-Path $stage 'cli\AutomatRpa.Cli.exe') (Join-Path $stage 'cli\automatrpa.exe')

$prerequisites = Get-Content -Raw (Join-Path $installer 'prerequisites.json') | ConvertFrom-Json
$dotnetVersion = $prerequisites.dotnet.version
New-Item -ItemType Directory -Force (Join-Path $stage 'prerequisites') | Out-Null
foreach ($file in $prerequisites.dotnet.files) {
    Copy-Item (Get-Prerequisite $file) (Join-Path $stage "prerequisites\$($file.name)")
}
$python = Get-Prerequisite $prerequisites.python.files[0]
Expand-Archive -Path $python -DestinationPath (Join-Path $stage 'python')

Copy-Item -Recurse (Join-Path $installer 'assets') (Join-Path $stage 'assets')
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
Copy-Item (Join-Path $installer 'THIRD-PARTY-NOTICES.txt') (Join-Path $stage 'THIRD-PARTY-NOTICES.txt')
Copy-Item (Join-Path $installer 'components.json') (Join-Path $stage 'components.json')

# Our own binaries inside the packages (not Microsoft's or Python's, which come signed by their publishers).
Invoke-Sign @(Get-ChildItem $stage\core, $stage\agent, $stage\cli -Recurse -Include 'AutomatRpa*.dll', 'AutomatRpa*.exe', 'automatrpa.exe' | ForEach-Object FullName)

# --- Setup interface, packages, setup program -----------------------------------------------------------------------
$common = @('-c', 'Release', '--nologo', '--no-incremental', "-p:ProductVersion=$numeric", "-p:StageDir=$stage")
Invoke-Checked dotnet (@('build', (Join-Path $installer 'SetupUI\AutomatRpa.Setup.csproj'), '-o', (Join-Path $stage 'ui')) + $common)
Invoke-Sign @((Join-Path $stage 'ui\AutomatRpa.Setup.exe'))

$packages = Join-Path $work 'packages'
foreach ($project in 'Server\AutomatRpa.Server.wixproj', 'Runtime\AutomatRpa.Runtime.wixproj') {
    Invoke-Checked dotnet (@('build', (Join-Path $installer $project), "-p:OutputPath=$packages\") + $common)
}
$msis = @(Get-ChildItem $packages -Filter '*.msi' | ForEach-Object FullName)
Invoke-Sign $msis

$bundleOut = Join-Path $work 'bundle'
Invoke-Checked dotnet (@('build', (Join-Path $installer 'Bundle\AutomatRpa.Bundle.wixproj'), "-p:OutputPath=$bundleOut\",
    "-p:PackagesDir=$packages", "-p:DotNetVersion=$dotnetVersion") + $common)
$bundle = Join-Path $bundleOut 'AutomatRPA-Setup-x64.exe'
if ($signtool) {
    # The engine is signed inside the bundle, then the bundle (WiX: burn detach and reattach).
    $wix = Join-Path $work 'wix'
    Invoke-Checked dotnet @('tool', 'install', 'wix', '--version', '7.0.1', '--tool-path', $wix)
    $engine = Join-Path $work 'engine.exe'
    Invoke-Checked (Join-Path $wix 'wix.exe') @('burn', 'detach', $bundle, '-engine', $engine, '-acceptEula', 'wix7')
    Invoke-Sign @($engine)
    Invoke-Checked (Join-Path $wix 'wix.exe') @('burn', 'reattach', $bundle, '-engine', $engine, '-o', $bundle, '-acceptEula', 'wix7')
    Invoke-Sign @($bundle)
}

Copy-Item $msis $OutDir
Copy-Item $bundle $OutDir

# --- Portable ZIP --------------------------------------------------------------------------------------------------
$portable = Join-Path $work 'portable\AutomatRPA'
New-Item -ItemType Directory -Force $portable | Out-Null
foreach ($part in 'core', 'agent', 'cli', 'python') { Copy-Item -Recurse (Join-Path $stage $part) (Join-Path $portable $part) }
Copy-Item (Join-Path $stage 'LICENSE.txt'), (Join-Path $stage 'THIRD-PARTY-NOTICES.txt') $portable
Copy-Item (Join-Path $installer 'PORTABLE.txt') (Join-Path $portable 'README.txt')
Compress-Archive -Path $portable -DestinationPath (Join-Path $OutDir 'AutomatRPA-Portable-x64.zip') -CompressionLevel Optimal

Get-ChildItem $OutDir -File | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name }
