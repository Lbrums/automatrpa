# arp-a and arp-b, step 1: the runtimes the product needs (DEC-154). The .NET 10 runtime and ASP.NET Core runtime
# (the binaries are framework-dependent, eng/release.py) and Python 3.12 for every user, readable by the slot
# accounts. The DNS client points at the test domain controller, which forwards everything else to Azure DNS.
Step '.NET 10'
Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile "$Work\dotnet-install.ps1"
& "$Work\dotnet-install.ps1" -Channel 10.0 -Runtime dotnet -InstallDir 'C:\Program Files\dotnet' -NoPath | Out-Null
& "$Work\dotnet-install.ps1" -Channel 10.0 -Runtime aspnetcore -InstallDir 'C:\Program Files\dotnet' -NoPath | Out-Null
[Environment]::SetEnvironmentVariable('Path', [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';C:\Program Files\dotnet', 'Machine')
& 'C:\Program Files\dotnet\dotnet.exe' --list-runtimes
Step 'Python 3.12'
# The python.org NuGet package: the full interpreter and standard library, unpacked with no installer (the
# per-machine installer ended with 1603 on these images).
if (-not (Test-Path 'C:\Program Files\Python312\python.exe')) {
    Invoke-WebRequest -UseBasicParsing -Uri 'https://www.nuget.org/api/v2/package/python/3.12.10' -OutFile "$Work\python.nupkg.zip"
    Expand-Archive -Path "$Work\python.nupkg.zip" -DestinationPath "$Work\python-package" -Force
    New-Item -ItemType Directory -Force -Path 'C:\Program Files\Python312' | Out-Null
    Copy-Item -Recurse -Force "$Work\python-package\tools\*" 'C:\Program Files\Python312'
}
& 'C:\Program Files\Python312\python.exe' --version
Step 'TPM'
Get-Tpm | Select-Object TpmPresent, TpmReady, ManufacturerIdTxt | Format-List | Out-String
Step 'OS'
(Get-CimInstance Win32_OperatingSystem) | Select-Object Caption, Version | Format-List | Out-String
Step 'dns'
$nic = Get-NetAdapter | Where-Object Status -eq 'Up' | Select-Object -First 1
Set-DnsClientServerAddress -InterfaceIndex $nic.ifIndex -ServerAddresses '10.42.1.10', '168.63.129.16'
