# arp-b, scenario W-8 (RF-014, CA-014.3, RF-011, CA-011.3, RF-029, CA-024.2): SQL Server 2022 Express with TLS only,
# its certificate signed by the test authority of this server, and a run of a flow with std.sql.sqlserver@1.0.0 on
# the restored installation. The drivers come into the catalog from PyPI with their hashes; the database account
# is a vault secret authorized for this flow only; the slots reach only arp-b.arp.test:1433. The SQL passwords are
# random, kept in the private drop container and never printed. Run after srv-5. Set $Version before this script.
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Root = "C:\Program Files\AutomatRPA\$Version"
$Cli = "$Root\cli\AutomatRpa.Cli.exe"
$ApiBase = "https://$($Fqdn):8443/api/v1"
Clear-DnsClientCache

Step 'SQL Server Express'
$sqlSecrets = [ordered]@{ sa = (New-TestPassword); login = 'arp_reader'; password = (New-TestPassword) }
if (-not (Get-Service 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue)) {
    Invoke-WebRequest -UseBasicParsing -Uri 'https://go.microsoft.com/fwlink/p/?linkid=2216019&clcid=0x409&culture=en-us&country=us' -OutFile "$Work\SSEI.exe"
    Start-Process -Wait -FilePath "$Work\SSEI.exe" -ArgumentList '/ACTION=Download', "/MEDIAPATH=$Work\sql", '/MEDIATYPE=Core', '/QUIET'
    $package = Get-ChildItem "$Work\sql" -Filter 'SQLEXPR*.exe' | Select-Object -First 1
    Start-Process -Wait -FilePath $package.FullName -ArgumentList '/q', "/x:$Work\sql\setup"
    # The sa password goes in a configuration file read once and deleted, never on a command line.
    @"
[OPTIONS]
ACTION="Install"
FEATURES=SQLENGINE
INSTANCENAME="SQLEXPRESS"
SECURITYMODE="SQL"
SAPWD="$($sqlSecrets.sa)"
SQLSYSADMINACCOUNTS="BUILTIN\Administrators" "NT AUTHORITY\SYSTEM"
TCPENABLED="1"
UPDATEENABLED="False"
IACCEPTSQLSERVERLICENSETERMS="True"
QUIET="True"
"@ | Set-Content -Encoding unicode "$Work\sql.ini"
    $setup = Start-Process -Wait -PassThru -FilePath "$Work\sql\setup\setup.exe" -ArgumentList "/ConfigurationFile=$Work\sql.ini"
    Remove-Item "$Work\sql.ini"
    "SQL Server setup -> exit $($setup.ExitCode)"
    if ($setup.ExitCode -ne 0) { Get-Content -Tail 40 (Get-ChildItem -Recurse 'C:\Program Files\Microsoft SQL Server\*\Setup Bootstrap\Log\Summary.txt' | Select-Object -First 1).FullName; throw 'SQL Server setup failed' }
}

Step 'TLS certificate of SQL Server, port 1433, encryption forced'
# The installer link serves the current Express release, so the instance id (MSSQL16, MSSQL17...) is read, not assumed.
$Instance = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL').SQLEXPRESS
"instance $Instance, version $((Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$Instance\Setup").Version)"
$ca = Get-ChildItem Cert:\LocalMachine\My | Where-Object Subject -eq "CN=ARP $Name Test Server CA" | Sort-Object NotBefore -Descending | Select-Object -First 1
$sql = New-SelfSignedCertificate -Subject "CN=$Fqdn" -DnsName $Fqdn -Signer $ca -KeyAlgorithm RSA -KeyLength 2048 -KeySpec KeyExchange `
    -Provider 'Microsoft RSA SChannel Cryptographic Provider' -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.1' -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(30)
$keyFile = Get-ChildItem "$env:ProgramData\Microsoft\Crypto\RSA\MachineKeys" | Where-Object Name -eq $sql.PrivateKey.Key.UniqueName
if (-not $keyFile) { $keyFile = Get-Item "$env:ProgramData\Microsoft\Crypto\RSA\MachineKeys\$($sql.PrivateKey.CspKeyContainerInfo.UniqueKeyContainerName)" }
$acl = Get-Acl $keyFile.FullName
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new('NT Service\MSSQL$SQLEXPRESS', 'Read', 'Allow'))
Set-Acl $keyFile.FullName $acl
$net = "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$Instance\MSSQLServer\SuperSocketNetLib"
Set-ItemProperty $net -Name Certificate -Value $sql.Thumbprint.ToLowerInvariant()
Set-ItemProperty $net -Name ForceEncryption -Value 1
Set-ItemProperty "$net\Tcp\IPAll" -Name TcpPort -Value '1433'
Set-ItemProperty "$net\Tcp\IPAll" -Name TcpDynamicPorts -Value ''
Restart-Service 'MSSQL$SQLEXPRESS' -Force
Start-Sleep -Seconds 10
"listening on 1433: $([bool](Get-NetTCPConnection -LocalPort 1433 -State Listen -ErrorAction SilentlyContinue))"

Step 'database, table and a read-only login'
# The setup connects as SYSTEM over shared memory: over TCP to its own name, Windows authentication of the machine
# account falls back to an anonymous logon. The TLS check is the reader's connection below, over TCP with validation.
$connection = [Data.SqlClient.SqlConnection]::new("Server=lpc:$env:COMPUTERNAME\SQLEXPRESS;Integrated Security=true;Encrypt=true;TrustServerCertificate=true")
$connection.Open()
$command = $connection.CreateCommand()
$command.CommandText = "IF DB_ID('arp_check') IS NULL CREATE DATABASE arp_check;"
[void]$command.ExecuteNonQuery()
$command.CommandText = @"
USE arp_check;
IF OBJECT_ID('dbo.invoices') IS NULL BEGIN
  CREATE TABLE dbo.invoices (id int PRIMARY KEY, customer nvarchar(50) NOT NULL, amount decimal(12,2) NOT NULL);
  INSERT INTO dbo.invoices VALUES (1, N'Fake Customer A', 10.50), (2, N'Fake Customer B', 99.99), (3, N'Fake Customer A', 0.01);
END
"@
[void]$command.ExecuteNonQuery()
$command.CommandText = "IF SUSER_ID(@login) IS NULL EXEC('CREATE LOGIN ' + @login + ' WITH PASSWORD = ''' + @password + ''', CHECK_POLICY = OFF') ELSE EXEC('ALTER LOGIN ' + @login + ' WITH PASSWORD = ''' + @password + '''');"
[void]$command.Parameters.AddWithValue('@login', $sqlSecrets.login)
[void]$command.Parameters.AddWithValue('@password', $sqlSecrets.password)
[void]$command.ExecuteNonQuery()
$command.Parameters.Clear()
$command.CommandText = "USE arp_check; IF USER_ID('arp_reader') IS NULL CREATE USER arp_reader FOR LOGIN arp_reader; ALTER ROLE db_datareader ADD MEMBER arp_reader;"
[void]$command.ExecuteNonQuery()
# The reader opens over TCP with the certificate validated; the administrator's connection reads how it is carried.
$reader = [Data.SqlClient.SqlConnection]::new("Server=$Fqdn,1433;User ID=$($sqlSecrets.login);Password=$($sqlSecrets.password);Encrypt=true;TrustServerCertificate=false")
$reader.Open()
$command.CommandText = "SELECT c.net_transport + ', encrypted: ' + c.encrypt_option FROM sys.dm_exec_connections c JOIN sys.dm_exec_sessions s ON s.session_id = c.session_id WHERE s.login_name = 'arp_reader';"
"the reader's connection, certificate validated: $($command.ExecuteScalar())"
$reader.Close()
$connection.Close()
$sqlSecrets | ConvertTo-Json | Set-Content -Encoding ascii "$Work\sql-secrets.json"
Set-DropFile "secrets/$Name-sql.json" "$Work\sql-secrets.json"
Remove-Item "$Work\sql-secrets.json"

Step 'drivers into the catalog'
# A catalog operation carries every dependency of the packages it adds (RF-024): pyOpenSSL brings these four.
Assert-Cli (Invoke-Cli @('catalog', 'add', '--index', 'https://pypi.org/simple', 'python-tds==1.17.1', 'pyOpenSSL==26.4.0', 'cryptography==50.0.2', 'cffi==2.1.1', 'pycparser==3.12', 'typing-extensions==4.16.0')) 'catalog add'
Assert-Cli (Invoke-Cli @('maintenance', 'off')) 'restart of the core'

$origin = Get-DropJson 'secrets/arp-a.json'

# In production a flow arrives only by promotion and runs only for an operator (DEC-27, the role matrix): the step is
# checked in a development environment, where a developer writes the flow and runs it. On this test installation the
# mode becomes mixed (DEC-134) and the agent of this server moves to the development environment.
Step 'development environment, a developer, the agent in it'
$mode = Invoke-Cli @('mode', 'set', 'mixed', '--admin', $origin.admin)
"mode set mixed -> exit $($mode.Code) $($mode.Out) $($mode.Err)"
$DevEnv = 'development'
$admin = Open-ApiSession $origin.admin $origin.adminPassword
"admin login -> $($admin.Status)"
$dev = [ordered]@{ username = 'arp-w8-dev'; password = (New-TestPassword) }
$user = Invoke-Api 'POST' 'users' @{ username = $dev.username; displayName = 'W-8 developer'; password = $dev.password } $admin.Session $admin.Csrf
"create developer -> $($user.Status)"
$grant = Invoke-Api 'POST' 'role-grants' @{ userId = $user.Body.id; role = 'developer'; environment = $DevEnv } $admin.Session $admin.Csrf
"grant developer in $DevEnv -> $($grant.Status)"
$developer = Open-ApiSession $dev.username $dev.password
"developer login -> $($developer.Status), roles $($developer.Body.roles | ConvertTo-Json -Compress)"
Assert-Cli (Invoke-Cli @('uninstall', 'agent')) 'uninstall agent'
Remove-Item -Recurse -Force "$env:ProgramData\AutomatRpa\agent"
$code = Invoke-Cli @('agent', 'enrollment-code', '--environment', $DevEnv)
if ($code.Code -ne 0) { Assert-Cli $code 'enrollment code' }
Assert-Cli (Invoke-Cli @('install', 'agent', '--binary', "$Root\agent\AutomatRpa.Agent.exe", '--slots', '2', '--python', 'C:\Program Files\Python312\python.exe')) 'install agent'
Assert-Cli (Invoke-Cli @('agent', 'enroll', '--core', "https://$($Fqdn):7443", '--name', "agent-$Name-dev") @($code.Out)) 'agent enroll'
$types = Invoke-Api 'GET' "step-types?environment=$DevEnv&limit=200" $null $developer.Session
"GET step-types -> $($types.Status); std.sql.sqlserver published: $([bool]($types.Body.items | Where-Object { $_.name -eq 'std.sql.sqlserver' }))"

Step 'secret, flow, allowed destination'
$secret = Invoke-Api 'POST' 'secrets' @{ environment = $DevEnv; name = 'arp-check-sql'; type = 'username_password'; value = @{ username = $sqlSecrets.login; password = $sqlSecrets.password } } $admin.Session $admin.Csrf
"create secret -> $($secret.Status)"
$caPem = "-----BEGIN CERTIFICATE-----`n" + [Convert]::ToBase64String($ca.RawData, 'InsertLineBreaks').Replace("`r`n", "`n") + "`n-----END CERTIFICATE-----`n"
$indented = ($caPem.TrimEnd("`n") -split "`n" | ForEach-Object { "        $_" }) -join "`n"
$flowText = @"
schema: automatrpa/flow/v1
id: arp_sql_check
steps:
  - id: query
    uses: std.sql.sqlserver@1.0.0
    credentials: { database: arp-check-sql }
    with:
      host: $Fqdn
      database: arp_check
      statement: "SELECT customer, SUM(amount) AS total FROM dbo.invoices WHERE customer = :customer GROUP BY customer"
      parameters: { customer: Fake Customer A }
      ca_certificate_pem: |
$indented
    timeout: 60s
outputs:
  rows: `${{ steps.query.outputs.rows }}
  row_count: `${{ steps.query.outputs.row_count }}
"@
$folders = Invoke-Api 'GET' "folders?environment=$DevEnv" $null $developer.Session
$flow = Invoke-Api 'POST' 'flows' @{ environment = $DevEnv; folderId = $folders.Body.items[0].id; content = $flowText; message = 'W-8' } $developer.Session $developer.Csrf
"create flow -> $($flow.Status) $(if ($flow.Status -ne 201) { $flow.Body | ConvertTo-Json -Depth 8 -Compress })"
$flowId = $flow.Body.id
$allow = Invoke-Api 'PUT' "network-allowlist?environment=$DevEnv" @{ items = @(@{ host = $Fqdn; port = 1433 }) } $admin.Session $admin.Csrf
"allowlist -> $($allow.Status) $($allow.Body.digest)"
# The agent receives the list over its channel; the slot rule is applied once it has it.
$until = (Get-Date).AddMinutes(2)
do { Start-Sleep -Seconds 5; $shown = Invoke-Cli @('slot', 'firewall', 'show') } while ($shown.Out -match ': 0 destination' -and (Get-Date) -lt $until)
Assert-Cli (Invoke-Cli @('slot', 'firewall', 'apply')) 'slot firewall apply'

function Start-CheckRun([string] $What) {
    $run = Invoke-Api 'POST' 'runs' @{ flow = @{ id = $flowId } } $developer.Session $developer.Csrf
    "$($What): trigger -> $($run.Status) $(if ($run.Status -ge 300) { $run.Body | ConvertTo-Json -Compress })"
    $runId = $run.Body.id
    $until = (Get-Date).AddMinutes(10)
    do { Start-Sleep -Seconds 5; $state = Invoke-Api 'GET' "runs/$runId" $null $developer.Session } while ($state.Body.state -in 'queued', 'running' -and (Get-Date) -lt $until)
    "$($What): run $runId -> $($state.Body.state) $($state.Body.error | ConvertTo-Json -Compress)"
    "$($What): outputs $($state.Body.outputs | ConvertTo-Json -Depth 6 -Compress)"
    $steps = Invoke-Api 'GET' "runs/$runId/step-runs" $null $developer.Session
    foreach ($s in $steps.Body.items) { "$($What): step $($s.stepId) $($s.state) $($s.error | ConvertTo-Json -Compress)" }
}

# Without the authorization the step gets no value and fails as a permanent error (CA-011.3).
Start-CheckRun 'not authorized'
$authorized = Invoke-Api 'PUT' "secrets/$($secret.Body.id)/flows" @{ flows = @($flowId) } $admin.Session $admin.Csrf
"authorize the flow -> $($authorized.Status)"
Start-CheckRun 'authorized'
