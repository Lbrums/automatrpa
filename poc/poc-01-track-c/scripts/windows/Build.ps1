<#
.SYNOPSIS
  Restores (locked), builds and publishes the PoC into .\out. PoC-only (DEC-50).
  Pending - run on Windows.
#>
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
Push-Location $root
try {
    dotnet restore Poc.sln --locked-mode
    foreach ($p in 'Poc.Core', 'Poc.Agent', 'Poc.Harness', 'Poc.Verifier') {
        dotnet publish "src\$p\$p.csproj" -c Release -o "out\$p" --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "publish failed: $p" }
    }
    dotnet build tests\Poc.Tests\Poc.Tests.csproj -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'test build failed' }
    Write-Host "published to $root\out"
} finally { Pop-Location }
