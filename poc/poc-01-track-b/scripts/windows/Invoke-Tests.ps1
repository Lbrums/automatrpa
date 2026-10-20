<#
.SYNOPSIS
  Runs the automated tests (CA-008.x, CA-009.1..5, CA-012.2, invariants) on
  SQLite and, when -PgConnection is given, PostgreSQL. Pending - run on Windows.
#>
param([string] $PgConnection = 'Host=127.0.0.1;Port=5432;Username=postgres', [string] $OutFile = 'test-results.txt')
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
if ($PgConnection) { $env:POC_PG = $PgConnection }
dotnet test (Join-Path $root 'tests\Poc.Tests\Poc.Tests.csproj') -c Release --logger 'console;verbosity=normal' 2>&1 | Tee-Object -FilePath $OutFile
exit $LASTEXITCODE
