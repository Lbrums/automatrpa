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

# A JSON file of the drop's private secrets folder, read into memory and deleted from the disk at once.
function Get-DropJson([string] $Name) {
    $path = "$Work\" + [Guid]::NewGuid().ToString('n') + '.json'
    Get-DropFile $Name $path
    try { Get-Content -Raw $path | ConvertFrom-Json } finally { Remove-Item -Force $path }
}

# The product CLI ($Cli, set by the script), with the secrets on its standard input, one per line.
function Invoke-Cli([string[]] $Arguments, [string[]] $Lines = @()) {
    $info = [Diagnostics.ProcessStartInfo]::new($Cli)
    $info.Arguments = ($Arguments | ForEach-Object { if ($_ -match '[\s"]') { '"' + $_.Replace('"', '\"') + '"' } else { $_ } }) -join ' '
    $info.RedirectStandardInput = $true; $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $process = [Diagnostics.Process]::Start($info)
    foreach ($line in $Lines) { $process.StandardInput.WriteLine($line) }
    $process.StandardInput.Close()
    $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    [pscustomobject]@{ Code = $process.ExitCode; Out = $out.Result.Trim(); Err = $err.Result.Trim() }
}

function Assert-Cli($Result, [string] $What) {
    "$What -> exit $($Result.Code)"
    if ($Result.Out) { $Result.Out }
    if ($Result.Err) { "stderr: $($Result.Err)" }
    if ($Result.Code -ne 0) { throw "$What failed" }
}

# A call of the public API ($ApiBase, set by the script) in a cookie session; the status and the parsed body, also
# for an error answer.
function Invoke-Api([string] $Method, [string] $Path, $Body, $Session, [string] $Csrf) {
    $headers = @{}
    if ($Csrf) { $headers['X-CSRF-Token'] = $Csrf }
    $call = @{ Uri = "$ApiBase/$Path"; Method = $Method; WebSession = $Session; Headers = $headers; UseBasicParsing = $true; ContentType = 'application/json' }
    if ($null -ne $Body) { $call.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10 -Compress)) }
    try {
        $answer = Invoke-WebRequest @call
        $text = [Text.Encoding]::UTF8.GetString($answer.RawContentStream.ToArray())
        [pscustomobject]@{ Status = [int]$answer.StatusCode; Body = $(if ($text) { $text | ConvertFrom-Json }) }
    } catch [Net.WebException] {
        $response = $_.Exception.Response
        if (-not $response) { throw }
        $text = [IO.StreamReader]::new($response.GetResponseStream()).ReadToEnd()
        [pscustomobject]@{ Status = [int]$response.StatusCode; Body = $(if ($text) { try { $text | ConvertFrom-Json } catch { $text } }) }
    }
}

# Logs a person in and returns the session with its CSRF token; the password never leaves this process.
function Open-ApiSession([string] $User, [string] $Password) {
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $login = Invoke-Api 'POST' 'session' @{ username = $User; password = $Password } $session
    [pscustomobject]@{ Status = $login.Status; Session = $session; Csrf = $login.Body.csrfToken; Body = $login.Body }
}

# The release files of $Version from the drop, checked against SHA256SUMS and unpacked under $Root\{core,agent,cli}.
function Install-ReleaseFiles([string] $Version, [string] $Root) {
    $files = "$Work\drop-$Version"
    New-Item -ItemType Directory -Force -Path $files | Out-Null
    Get-DropFile "$Version/SHA256SUMS" "$files\SHA256SUMS"
    foreach ($line in Get-Content "$files\SHA256SUMS") {
        $hash, $file = $line -split '  ', 2
        if ($file -notlike '*.zip') { continue }
        Get-DropFile "$Version/$file" "$files\$file"
        if ((Get-FileHash -Algorithm SHA256 "$files\$file").Hash.ToLowerInvariant() -ne $hash) { throw "$file does not match SHA256SUMS" }
        $part = ($file -split '-')[1]
        Expand-Archive -Force -Path "$files\$file" -DestinationPath "$Root\$part"
        "$file ok -> $Root\$part"
    }
}

# A TLS server certificate for this host from a throwaway test CA trusted on this server only, as a PFX file with a
# random password; returns the password.
function New-ServerPfx([string] $Name, [string] $Fqdn, [string] $Path) {
    $ca = New-SelfSignedCertificate -Subject "CN=ARP $Name Test Server CA" -KeyUsage CertSign, CRLSign -TextExtension '2.5.29.19={critical}{text}ca=true' `
        -KeyAlgorithm ECDSA_nistP256 -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(30)
    $server = New-SelfSignedCertificate -Subject "CN=$Fqdn" -DnsName $Fqdn, $Name -Signer $ca -KeyAlgorithm ECDSA_nistP256 -KeyExportPolicy Exportable `
        -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.1' -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(30)
    Export-Certificate -Cert $ca -FilePath "$Work\$Name-server-ca.cer" -Type CERT | Out-Null
    Import-Certificate -FilePath "$Work\$Name-server-ca.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    Set-DropFile "pki/$Name-server-ca.cer" "$Work\$Name-server-ca.cer"
    $password = New-TestPassword
    Export-PfxCertificate -Cert $server -FilePath $Path -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null
    Write-Host "server certificate $($server.Thumbprint) for $Fqdn"
    $password
}
