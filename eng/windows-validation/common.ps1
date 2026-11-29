# Helpers shared by the Windows validation scripts on the Azure VMs (DEC-154). Each script is sent through Azure Run
# Command with this file in front of it. The VM reaches the private drop container with its own managed identity:
# no key, password or connection string is ever written here.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$Drop = 'https://arpdropsciqqb4w7s.blob.core.windows.net/drop'
$Work = 'C:\arp-validation'
New-Item -ItemType Directory -Force -Path $Work | Out-Null

function Get-StorageToken {
    $uri = 'http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fstorage.azure.com%2F'
    (Invoke-RestMethod -Uri $uri -Headers @{ Metadata = 'true' }).access_token
}

function Get-DropFile([string] $Name, [string] $Path) {
    $headers = @{ Authorization = "Bearer $(Get-StorageToken)"; 'x-ms-version' = '2023-11-03' }
    Invoke-WebRequest -UseBasicParsing -Uri "$Drop/$Name" -Headers $headers -OutFile $Path
}

function Set-DropFile([string] $Name, [string] $Path) {
    $headers = @{ Authorization = "Bearer $(Get-StorageToken)"; 'x-ms-version' = '2023-11-03'; 'x-ms-blob-type' = 'BlockBlob' }
    Invoke-WebRequest -UseBasicParsing -Method Put -Uri "$Drop/$Name" -Headers $headers -InFile $Path -ContentType 'application/octet-stream' | Out-Null
}

# A random password for a test-only account; it is never printed.
function New-TestPassword {
    $bytes = [byte[]]::new(24)
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    'Arp!' + [Convert]::ToBase64String($bytes).Replace('+', 'x').Replace('/', 'y').TrimEnd('=') + '9a'
}

function Step([string] $What) { Write-Output "== $What" }
