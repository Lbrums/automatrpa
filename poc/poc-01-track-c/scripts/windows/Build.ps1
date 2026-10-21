<#
.SYNOPSIS
  Restores (locked), builds and publishes the PoC into .\out. PoC-only (DEC-50).
  Pending - run on Windows.
#>
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
# On a machine's first dotnet run the CLI prints a first-use notice to stderr;
# Windows PowerShell 5.1 under 'Stop' with redirected output turns that into a
# terminating error (seen on Azure; Track B D-6/D-7). Silence the notice and
# judge native commands by their exit codes only.
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$ErrorActionPreference = 'Continue'
Push-Location $root
try {
    dotnet restore Poc.sln --locked-mode
    if ($LASTEXITCODE -ne 0) { throw 'restore failed (locked mode)' }
    foreach ($p in 'Poc.Core', 'Poc.Agent', 'Poc.Harness', 'Poc.Verifier') {
        dotnet publish "src\$p\$p.csproj" -c Release -o "out\$p" --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "publish failed: $p" }
    }
    dotnet build tests\Poc.Tests\Poc.Tests.csproj -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'test build failed' }
    Write-Host "published to $root\out"
} finally { Pop-Location }
