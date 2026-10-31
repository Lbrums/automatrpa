# Replaces the binaries, page, tests and scripts with a new package, keeping Node, browsers and IIS.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
Get-Process Poc.Events, bench -ErrorAction SilentlyContinue | Stop-Process -Force
Invoke-WebRequest '{{CODE_URL}}' -OutFile C:\poc-dl\poc05.zip -UseBasicParsing
Remove-Item -Recurse -Force C:\poc-dl\new -ErrorAction SilentlyContinue
Expand-Archive C:\poc-dl\poc05.zip -DestinationPath C:\poc-dl\new -Force
foreach ($d in 'host', 'bench', 'web', 'scripts') { Remove-Item -Recurse -Force "C:\poc\$d"; Copy-Item -Recurse "C:\poc-dl\new\poc\$d" "C:\poc\$d" }
Copy-Item -Recurse -Force C:\poc-dl\new\poc\browser-tests\tests C:\poc\browser-tests\
Copy-Item -Force C:\poc-dl\new\poc\browser-tests\playwright.config.mjs C:\poc\browser-tests\
'updated'
