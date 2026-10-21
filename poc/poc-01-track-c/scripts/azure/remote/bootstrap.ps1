# Rendered by remote.sh and run through "az vm run-command". Downloads the PoC
# archive (short-lived read SAS) and unpacks it to C:\poc\src.
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
New-Item -ItemType Directory -Force -Path C:\poc\downloads, C:\poc\jobs, C:\poc\runs | Out-Null
$zip = 'C:\poc\downloads\poc.zip'
Invoke-WebRequest -Uri '{{CODE_URL}}' -OutFile $zip -UseBasicParsing
if (Test-Path C:\poc\src) { Remove-Item -Recurse -Force C:\poc\src }
Expand-Archive -Path $zip -DestinationPath C:\poc\src
Remove-Item $zip
"unpacked: $((Get-ChildItem C:\poc\src).Name -join ', ')"
(Get-CimInstance Win32_OperatingSystem).Caption
