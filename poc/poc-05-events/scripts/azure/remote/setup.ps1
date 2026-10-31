# PoC-05 VM setup: code, Node and browsers for the Playwright tests, IIS with URL Rewrite + ARR as the
# optional reverse proxy (ADR-008 Q-08.3) on https://localhost:8443 -> http://127.0.0.1:5080.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$env:PLAYWRIGHT_BROWSERS_PATH = 'C:\pw-browsers'
[Environment]::SetEnvironmentVariable('PLAYWRIGHT_BROWSERS_PATH', 'C:\pw-browsers', 'Machine')
New-Item -ItemType Directory -Force C:\poc-dl, C:\poc-results | Out-Null
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc05.zip -UseBasicParsing
if (Test-Path C:\poc) { Remove-Item -Recurse -Force C:\poc }
Expand-Archive C:\poc-dl\poc05.zip -DestinationPath C:\ -Force
New-Item -ItemType Directory -Force C:\poc\data | Out-Null

$node = "C:\tools\node-v{{NODE_VERSION}}-win-x64"
if (-not (Test-Path $node)) {
  Invoke-WebRequest "https://nodejs.org/dist/v{{NODE_VERSION}}/node-v{{NODE_VERSION}}-win-x64.zip" -OutFile C:\poc-dl\node.zip -UseBasicParsing
  Expand-Archive C:\poc-dl\node.zip -DestinationPath C:\tools -Force
}
$env:Path = "$node;$env:Path"
Set-Location C:\poc\browser-tests
cmd /c "npm ci --no-audit --no-fund 2>&1" | Select-Object -Last 1
cmd /c "npx playwright install firefox 2>&1" | Select-Object -Last 1
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
if (-not (Test-Path $edge)) { cmd /c "npx playwright install msedge 2>&1" | Select-Object -Last 2 }

Install-WindowsFeature Web-Server, Web-Dyn-Compression -IncludeManagementTools | Select-Object -ExpandProperty ExitCode
$msis = @{
  rewrite = 'https://download.microsoft.com/download/1/2/8/128E2E22-C1B9-44A4-BE2A-5859ED1D4592/rewrite_amd64_en-US.msi'
  arr = 'https://download.microsoft.com/download/E/9/8/E9849D6A-020E-47E4-9FD0-A023E99B54EB/requestRouter_amd64.msi'
}
foreach ($k in 'rewrite', 'arr') {
  if (-not (Test-Path "C:\poc-dl\$k.msi")) { Invoke-WebRequest $msis[$k] -OutFile "C:\poc-dl\$k.msi" -UseBasicParsing }
  $p = Start-Process msiexec.exe -ArgumentList "/i C:\poc-dl\$k.msi /qn /norestart /l*v C:\poc-dl\$k.log" -Wait -PassThru
  "$k msiexec exit $($p.ExitCode)"
}
Import-Module WebAdministration
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/proxy' -Name enabled -Value $true
New-Item -ItemType Directory -Force C:\inetpub\automatrpa | Out-Null
@'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <system.webServer>
    <rewrite>
      <rules>
        <rule name="core" stopProcessing="true">
          <match url="(.*)" />
          <action type="Rewrite" url="http://127.0.0.1:5080/{R:1}" />
        </rule>
      </rules>
    </rewrite>
    <httpProtocol>
      <customHeaders>
        <remove name="X-Powered-By" />
      </customHeaders>
    </httpProtocol>
  </system.webServer>
</configuration>
'@ | Set-Content C:\inetpub\automatrpa\web.config -Encoding UTF8
Get-Website automatrpa -ErrorAction SilentlyContinue | Remove-Website
Get-Website 'Default Web Site' -ErrorAction SilentlyContinue | Stop-Website
# Throwaway certificate created on the VM, never exported; the VM is deleted after the run.
$cert = New-SelfSignedCertificate -DnsName localhost -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(3)
New-Website -Name automatrpa -Port 8443 -Ssl -PhysicalPath C:\inetpub\automatrpa -Force | Out-Null
(Get-WebBinding -Name automatrpa -Protocol https).AddSslCertificate($cert.Thumbprint, 'My')
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location automatrpa -Filter 'system.webServer/urlCompression' -Name doDynamicCompression -Value $false

$os = Get-CimInstance Win32_OperatingSystem
[ordered]@{
  vm = '{{VM}}'; os = "$($os.Caption) $($os.Version)"; cpus = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
  memory_gb = [math]::Round($os.TotalVisibleMemorySize / 1MB, 1); node = (node --version)
  edge = (Get-Item $edge -ErrorAction SilentlyContinue).VersionInfo.ProductVersion
  iis = (Get-ItemProperty HKLM:\SOFTWARE\Microsoft\InetStp).VersionString
  arr = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\IIS Extensions\Application Request Routing' -ErrorAction SilentlyContinue).Version
} | ConvertTo-Json | Tee-Object C:\poc-results\environment.json
