# PoC-03 VM setup: code, Node, Playwright browsers (Firefox; Edge is the system one), host as a scheduled task.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$env:PLAYWRIGHT_BROWSERS_PATH = 'C:\pw-browsers'
[Environment]::SetEnvironmentVariable('PLAYWRIGHT_BROWSERS_PATH', 'C:\pw-browsers', 'Machine')
New-Item -ItemType Directory -Force C:\poc-dl | Out-Null
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc03.zip -UseBasicParsing
Get-ScheduledTask poc03-host -ErrorAction SilentlyContinue | Stop-ScheduledTask
Get-Process Poc.WebHost -ErrorAction SilentlyContinue | Stop-Process -Force
if (Test-Path C:\poc) { Remove-Item -Recurse -Force C:\poc }
Expand-Archive C:\poc-dl\poc03.zip -DestinationPath C:\ -Force

$node = "C:\tools\node-v{{NODE_VERSION}}-win-x64"
if (-not (Test-Path $node)) {
  Invoke-WebRequest "https://nodejs.org/dist/v{{NODE_VERSION}}/node-v{{NODE_VERSION}}-win-x64.zip" -OutFile C:\poc-dl\node.zip -UseBasicParsing
  Expand-Archive C:\poc-dl\node.zip -DestinationPath C:\tools -Force
}
$env:Path = "$node;$env:Path"
Set-Location C:\poc\poc-03-web-ui\web
cmd /c "npm ci --no-audit --no-fund 2>&1" | Select-Object -Last 2
cmd /c "npx playwright install firefox 2>&1" | Select-Object -Last 2
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
if (-not (Test-Path $edge)) { cmd /c "npx playwright install msedge 2>&1" | Select-Object -Last 3 }

$action = New-ScheduledTaskAction -Execute 'C:\poc\poc-03-web-ui\host\Poc.WebHost.exe' `
  -Argument '--root C:\poc\poc-03-web-ui --urls http://127.0.0.1:5080' -WorkingDirectory 'C:\poc\poc-03-web-ui\host'
Register-ScheduledTask -TaskName poc03-host -Action $action -Trigger (New-ScheduledTaskTrigger -AtStartup) -User SYSTEM -RunLevel Highest `
  -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero)) -Force | Out-Null
Start-ScheduledTask poc03-host
for ($i = 0; $i -lt 60; $i++) { try { Invoke-WebRequest http://127.0.0.1:5080/openapi/v0.json -UseBasicParsing | Out-Null; break } catch { Start-Sleep 1 } }

$os = Get-CimInstance Win32_OperatingSystem
[ordered]@{
  os = "$($os.Caption) $($os.Version)"; cpus = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
  memory_gb = [math]::Round($os.TotalVisibleMemorySize / 1MB, 1); node = (node --version)
  edge = (Get-Item $edge -ErrorAction SilentlyContinue).VersionInfo.ProductVersion
  host_up = [bool](Get-Process Poc.WebHost -ErrorAction SilentlyContinue)
} | ConvertTo-Json | Tee-Object C:\poc\environment.json
