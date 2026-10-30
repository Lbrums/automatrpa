# IIS in front of the host (ADR-008 Q-08.3 option): URL Rewrite + ARR reverse proxy on port 8080 -> 127.0.0.1:5080.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
Install-WindowsFeature Web-Server -IncludeManagementTools | Select-Object -ExpandProperty ExitCode
$msis = @{
  rewrite = 'https://download.microsoft.com/download/1/2/8/128E2E22-C1B9-44A4-BE2A-5859ED1D4592/rewrite_amd64_en-US.msi'
  arr = 'https://download.microsoft.com/download/E/9/8/E9849D6A-020E-47E4-9FD0-A023E99B54EB/requestRouter_amd64.msi'
}
foreach ($k in 'rewrite', 'arr') {
  Invoke-WebRequest $msis[$k] -OutFile "C:\poc-dl\$k.msi" -UseBasicParsing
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
New-Website -Name automatrpa -Port 8080 -PhysicalPath C:\inetpub\automatrpa -Force | Out-Null
Start-Sleep 2
$r = Invoke-WebRequest http://localhost:8080/runs -UseBasicParsing
"status $($r.StatusCode)"
$r.Headers.GetEnumerator() | Sort-Object Key | ForEach-Object { "$($_.Key): $($_.Value)" }
