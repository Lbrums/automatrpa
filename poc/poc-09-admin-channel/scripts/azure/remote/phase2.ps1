# PoC-09 phase 2: a client on this VM tries the admin pipe of another VM ({{TARGET}}, {{TARGET_IP}}) over SMB,
# authenticated as that VM's local administrator with a full token (phase 1 set LocalAccountTokenFilterPolicy=1
# there). The core's pipe must refuse remote clients. Control: the same SMB session opens a standard Windows
# pipe on the target that does accept remote clients (srvsvc), which shows that SMB reaches the target.
$VM = '{{VM}}'; $ResultsUrl = '{{RESULTS_URL}}'
. C:\poc\scripts\common.ps1
$R = "C:\poc-results\$VM-remote"; New-Item -ItemType Directory -Force $R | Out-Null
Log "phase 2 on {{VM}} -> {{TARGET}} ({{TARGET_IP}})"
$net = (cmd /c "net use \\{{TARGET_IP}}\IPC$ /user:{{TARGET_IP}}\pocadm {{ADM_PW}} 2>&1") -join ' '
Log "net use: $($net -replace '{{ADM_PW}}', '***')"
$control = try {
  $p = New-Object System.IO.Pipes.NamedPipeClientStream('{{TARGET_IP}}', 'srvsvc', [System.IO.Pipes.PipeDirection]::InOut)
  $p.Connect(5000); $p.Dispose(); 'connected'
} catch { "failed: $($_.Exception.InnerException.Message) $($_.Exception.Message)" }
Set-Content "$R\control-srvsvc.txt" $control
Log "control (srvsvc on target): $control"
Invoke-System "client whoami --endpoint $Pipe --host {{TARGET_IP}} --no-verify --timeout-ms 5000" 'remote-whoami' | Out-Null
cmd /c "net use \\{{TARGET_IP}}\IPC$ /delete /y" | Out-Null

# WinRM: the CLI runs on the target, locally, under a network logon of the target's elevated administrator.
try {
  Set-Item WSMan:\localhost\Client\TrustedHosts -Value '{{TARGET_IP}}' -Force
  $cred = New-Object PSCredential('{{TARGET_IP}}\pocadm', (ConvertTo-SecureString '{{ADM_PW}}' -AsPlainText -Force))
  $text = Invoke-Command -ComputerName '{{TARGET_IP}}' -Credential $cred -Authentication Negotiate -ErrorAction Stop -ScriptBlock {
    (& 'C:\poc\cli\arp-admin-poc.exe' client whoami --endpoint automatrpa-admin-poc 2>&1) -join "`n" }
} catch { $text = "winrm failed: $($_.Exception.Message)" }
Set-Content "$R\winrm-whoami.json" $text
Log "as {{TARGET}}\pocadm over WinRM status=$(Status $text)"
$zip = "C:\poc-results\$VM-remote.zip"; Compress-Archive "$R\*" $zip -Force; Put-Blob $ResultsUrl "$VM-phase2.zip" $zip
Get-Content "$R\run.log"
