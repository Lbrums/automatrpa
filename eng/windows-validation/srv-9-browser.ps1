# arp-a, scenario W-9 (RF-013, CA-013.2, CA-013.3, CA-013.4, RF-024, CA-024.3, RF-005, DEC-160): the checks of the
# M6 report on Windows. The installation is updated to $Version first when it runs another one. Then the embeddable
# CPython 3.12 and Chromium headless shell come into the homologated catalog (an archive with backslash entry names,
# as Windows PowerShell 5.1's Compress-Archive writes, is refused: V-8), with Playwright and its dependencies as
# wheels for CPython 3.12 on Windows x64; a step type written with the SDK is published with `python -m automatrpa
# publish`, which carries the SDK (DEC-160); a run opens a page in the cataloged browser under a slot account, and a
# run whose step fails keeps the screenshot as evidence. Nothing reaches the network from the step: the page is set
# from text. Run after srv-8 on arp-a or arp-b (mixed mode, the agent enrolled in development; both hold the
# installation of arp-a). Set $Version before this script.
$Name = $env:COMPUTERNAME.ToLowerInvariant()
$Fqdn = "$Name.arp.test"
$Root = "C:\Program Files\AutomatRPA\$Version"
$Cli = "$Root\cli\AutomatRpa.Cli.exe"
$ApiBase = "https://$($Fqdn):8443/api/v1"
$Py = 'C:\Program Files\Python312\python.exe'
$DevEnv = 'development'
$Tag = (Get-Random -Minimum 1000 -Maximum 9999).ToString()
Clear-DnsClientCache

$core = (Get-CimInstance Win32_Service -Filter "Name='AutomatRpaCore'").PathName
if ($core -notlike "*\$Version\core\*") {
    Step "update to $Version (the core runs $core)"
    Install-ReleaseFiles $Version $Root
    $before = "$Work\before-$Version.zip"
    Remove-Item -ErrorAction SilentlyContinue $before
    Assert-Cli (Invoke-Cli @('update', 'core', '--binary', "$Root\core\AutomatRpa.Core.Host.exe", '--backup-out', $before)) 'update core'
    Assert-Cli (Invoke-Cli @('update', 'agent', '--binary', "$Root\agent\AutomatRpa.Agent.exe", '--drain-wait-min', '5')) 'update agent'
    Remove-Item $before
    Start-Sleep -Seconds 15
    Assert-Cli (Invoke-Cli @('slot', 'status')) 'slot status'
}

Step 'embeddable interpreter, Chromium headless shell and Playwright into the catalog'
$catalog = (Invoke-Cli @('catalog', 'list', '--format', 'json')).Out | ConvertFrom-Json
function Test-Cataloged([string] $Kind, [string] $Name, [string] $Version) {
    [bool]($catalog.entries | Where-Object { $_.kind -eq $Kind -and $_.name -eq $Name -and $_.version -eq $Version })
}
$ErrorActionPreference = 'Continue'
Remove-Item -Recurse -Force "$Work\w9wheels", "$Work\pwvenv", "$Work\pwbrowsers" -ErrorAction SilentlyContinue
& $Py -m pip download -q --no-deps --only-binary :all: --platform win_amd64 --python-version 3.12 --implementation cp -d "$Work\w9wheels" playwright==1.64.1 greenlet==3.5.6 pyee==14.0.0 typing-extensions==4.15.0 2>&1 | Out-Null
& $Py -m venv "$Work\pwvenv" 2>&1 | Out-Null
& "$Work\pwvenv\Scripts\python.exe" -m pip install -q --no-index --find-links "$Work\w9wheels" playwright==1.64.1 2>&1 | Out-Null
$env:PLAYWRIGHT_BROWSERS_PATH = "$Work\pwbrowsers"
& "$Work\pwvenv\Scripts\python.exe" -m playwright install chromium-headless-shell 2>&1 | Select-Object -Last 2 | ForEach-Object { "$_" }
Remove-Item Env:\PLAYWRIGHT_BROWSERS_PATH
$ErrorActionPreference = 'Stop'
$shellFolder = Get-ChildItem "$Work\pwbrowsers" -Directory -Filter 'chromium_headless_shell-*' | Select-Object -First 1
$browserVersion = $shellFolder.Name.Split('-')[-1] + '.0.1'
if (-not (Test-Cataloged 'python' 'python' '3.12.10')) {
    Invoke-WebRequest -UseBasicParsing -Uri 'https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip' -OutFile "$Work\python-3.12.10-embed-amd64.zip"
    Assert-Cli (Invoke-Cli @('catalog', 'add-interpreter', "$Work\python-3.12.10-embed-amd64.zip", '--version', '3.12.10', '--license', 'PSF-2.0')) 'catalog add-interpreter'
}
# V-8: Compress-Archive of Windows PowerShell 5.1 writes backslashes in the entry names, which the agents refuse.
Remove-Item "$Work\backslashes.zip" -ErrorAction SilentlyContinue
Compress-Archive -Path "$($shellFolder.FullName)\*" -DestinationPath "$Work\backslashes.zip"
$refused = Invoke-Cli @('catalog', 'add-browser', "$Work\backslashes.zip", '--name', 'chromium-headless-shell', '--version', ($shellFolder.Name.Split('-')[-1] + '.0.99'), '--license', 'BSD-3-Clause')
"catalog add-browser of an archive with backslash names -> exit $($refused.Code) $($refused.Err)"
if ($refused.Code -eq 0) { throw 'an archive the agents refuse was cataloged (V-8)' }
if (-not (Test-Cataloged 'browser' 'chromium-headless-shell' $browserVersion)) {
    Remove-Item "$Work\chromium-headless-shell.zip" -ErrorAction SilentlyContinue
    & $Py -c "import shutil, sys; shutil.make_archive(sys.argv[1], 'zip', sys.argv[2])" "$Work\chromium-headless-shell" $shellFolder.FullName
    Assert-Cli (Invoke-Cli @('catalog', 'add-browser', "$Work\chromium-headless-shell.zip", '--name', 'chromium-headless-shell', '--version', $browserVersion, '--license', 'BSD-3-Clause')) 'catalog add-browser'
}
$wheels = @(Get-ChildItem "$Work\w9wheels\*.whl" | Where-Object { -not (Test-Cataloged 'library' ($_.Name.Split('-')[0].ToLowerInvariant().Replace('_', '-')) $_.Name.Split('-')[1]) } | ForEach-Object FullName)
if ($wheels) { Assert-Cli (Invoke-Cli (@('catalog', 'add') + $wheels)) 'catalog add (Playwright for CPython 3.12)' }

Step 'a step type written with the SDK, published with python -m automatrpa publish'
$origin = Get-DropJson 'secrets/arp-a.json'
$admin = Open-ApiSession $origin.admin $origin.adminPassword
$dev = [ordered]@{ username = "arp-w9-dev-$Tag"; password = (New-TestPassword) }
$user = Invoke-Api 'POST' 'users' @{ username = $dev.username; displayName = 'W-9 developer'; password = $dev.password } $admin.Session $admin.Csrf
$grant = Invoke-Api 'POST' 'role-grants' @{ userId = $user.Body.id; role = 'developer'; environment = $DevEnv } $admin.Session $admin.Csrf
"developer $($dev.username) -> $($user.Status), role in $DevEnv -> $($grant.Status)"
$developer = Open-ApiSession $dev.username $dev.password
$folder = "$Work\w9-step"
Remove-Item -Recurse -Force $folder -ErrorAction SilentlyContinue
New-Item -ItemType Directory $folder | Out-Null
$stepVersion = "2.0.$Tag"
@{
    manifest_version = 1; name = 'w9.browser_check'; version = $stepVersion; contract_version = 1
    description = 'Windows validation W-9: opens a page set from text in the cataloged headless browser.'
    runtime = @{ language = 'python'; version = '3.12' }; entry_point = @{ path = 'main.py' }; idempotent = $true
    dependencies = @(@{ name = 'playwright'; version = '1.64.1' }, @{ kind = 'browser'; name = 'chromium-headless-shell'; version = $browserVersion })
    inputs = @{ fail = @{ type = 'bool'; default = $false } }
    outputs = @{ title = @{ type = 'string' } }
} | ConvertTo-Json -Depth 6 | Set-Content -Encoding ascii "$folder\manifest.json"
# main.py, kept in base64 so that no line of it is read by PowerShell.
[IO.File]::WriteAllBytes("$folder\main.py", [Convert]::FromBase64String('IiIiVy05IG9mIHRoZSBXaW5kb3dzIHZhbGlkYXRpb246IHRoZSBjYXRhbG9nZWQgYnJvd3NlciwgdW5kZXIgdGhlIHNsb3QgYWNjb3VudCwgb3BlbnMgYSBwYWdlIHdpdGggbm8gbmV0d29yay4iIiIKCmZyb20gYXV0b21hdHJwYS5icm93c2VyIGltcG9ydCBvcGVuX2Jyb3dzZXIKZnJvbSBhdXRvbWF0cnBhLnN0ZXAgaW1wb3J0IFBlcm1hbmVudEVycm9yLCBTdGVwQ29udGV4dCwgbWFpbgoKCmRlZiBoYW5kbGUoY3R4OiBTdGVwQ29udGV4dCkgLT4gZGljdFtzdHIsIG9iamVjdF06CiAgICB3aXRoIG9wZW5fYnJvd3NlcihjdHgsICJjaHJvbWl1bS1oZWFkbGVzcy1zaGVsbCIpIGFzIHNlc3Npb246CiAgICAgICAgc2Vzc2lvbi5wYWdlLnNldF9jb250ZW50KCI8dGl0bGU+Vy05IGZha2UgcGFnZTwvdGl0bGU+PHA+RmFrZSBjb250ZW50PC9wPiIpCiAgICAgICAgdGl0bGUgPSBzZXNzaW9uLnBhZ2UudGl0bGUoKQogICAgICAgIGN0eC5sb2coInBhZ2Ugb3BlbmVkIiwgdGl0bGU9dGl0bGUpCiAgICAgICAgaWYgdGl0bGUgIT0gIlctOSBmYWtlIHBhZ2UiOgogICAgICAgICAgICByYWlzZSBQZXJtYW5lbnRFcnJvcihmInVuZXhwZWN0ZWQgdGl0bGUge3RpdGxlIXJ9IikKICAgICAgICBpZiBjdHguaW5wdXRzLmdldCgiZmFpbCIpOgogICAgICAgICAgICByYWlzZSBQZXJtYW5lbnRFcnJvcigiZmFpbHVyZSBhc2tlZCBieSB0aGUgZmxvdywgdG8ga2VlcCB0aGUgc2NyZWVuc2hvdCIpCiAgICByZXR1cm4geyJ0aXRsZSI6IHRpdGxlfQoKCmlmIF9fbmFtZV9fID09ICJfX21haW5fXyI6CiAgICBtYWluKGhhbmRsZSkK'))
$ErrorActionPreference = 'Continue'
$pin = ([regex]::Match(((Invoke-Cli @('admin', 'status')).Out -join "`n"), 'tls key fingerprint: (sha256:[0-9a-f]+)')).Groups[1].Value
$login = Invoke-Cli @('login', '--server', "https://$($Fqdn):8443", '--user', $dev.username, '--pin', $pin) @($dev.password)
"cli login -> exit $($login.Code) $($login.Err)"
$env:PYTHONPATH = "$Root\core\catalog\_sdk"
$publish = & $Py -m automatrpa --cli $Cli publish $folder --environment $DevEnv 2>&1 | ForEach-Object { "$_" }
$publishCode = $LASTEXITCODE
Remove-Item Env:\PYTHONPATH
$ErrorActionPreference = 'Stop'
"python -m automatrpa publish -> exit $publishCode $publish"
if ($publishCode -ne 0) { throw 'publish failed' }

Step 'a page in the cataloged browser, and the screenshot of a failed step'
$folders = Invoke-Api 'GET' "folders?environment=$DevEnv" $null $developer.Session
function New-CheckFlow([string] $Id, [string] $Fail) {
    $text = "schema: automatrpa/flow/v1`nid: $Id`nsteps:`n  - id: page`n    uses: w9.browser_check@$stepVersion`n    with:`n      fail: $Fail`n    timeout: 120s`n"
    $flow = Invoke-Api 'POST' 'flows' @{ environment = $DevEnv; folderId = $folders.Body.items[0].id; content = $text; message = 'W-9' } $developer.Session $developer.Csrf
    Write-Host "create flow $Id -> $($flow.Status)"
    if ($flow.Status -ne 201) { throw ($flow.Body | ConvertTo-Json -Depth 8 -Compress) }
    $flow.Body.id
}
function Invoke-CheckRun([string] $What, [string] $FlowId) {
    $run = Invoke-Api 'POST' 'runs' @{ flow = @{ id = $FlowId } } $developer.Session $developer.Csrf
    $until = (Get-Date).AddMinutes(10)
    do { Start-Sleep -Seconds 5; $state = Invoke-Api 'GET' "runs/$($run.Body.id)" $null $developer.Session } while ($state.Body.state -in 'queued', 'running' -and (Get-Date) -lt $until)
    $steps = Invoke-Api 'GET' "runs/$($run.Body.id)/step-runs" $null $developer.Session
    $artifacts = Invoke-Api 'GET' "runs/$($run.Body.id)/artifacts" $null $developer.Session
    Write-Host "$($What): run $($run.Body.id) -> $($state.Body.state) $($state.Body.failureCategory)"
    foreach ($s in $steps.Body.items) {
        Write-Host "$($What): step $($s.nodeId) $($s.state) $($s.failureCategory), attempts $($s.attemptsUsed)"
        foreach ($a in $s.attempts) {
            $logs = Invoke-Api 'GET' "attempts/$($a.id)/logs?limit=50" $null $developer.Session
            foreach ($l in $logs.Body.items) { Write-Host "  [$($l.level)] $($l.message)" }
        }
    }
    foreach ($a in $artifacts.Body.items) { Write-Host "$($What): artifact $($a.kind) $($a.name) $($a.mediaType) $($a.sizeBytes) bytes" }
    [pscustomobject]@{ State = $state.Body.state; Category = $state.Body.failureCategory; Artifacts = @($artifacts.Body.items) }
}
$page = Invoke-CheckRun 'page' (New-CheckFlow "arp_browser_check_$Tag" 'false')
if ($page.State -ne 'succeeded') { throw 'the page run did not succeed' }
$evidence = Invoke-CheckRun 'evidence' (New-CheckFlow "arp_browser_evidence_$Tag" 'true')
$shot = $evidence.Artifacts | Where-Object { $_.kind -eq 'screenshot' } | Select-Object -First 1
if ($evidence.State -ne 'failed' -or $evidence.Category -ne 'permanent' -or -not $shot) { throw 'the failed run kept no screenshot' }
$download = "$Work\w9-shot.png"
Invoke-WebRequest -UseBasicParsing -Uri "$ApiBase/artifacts/$($shot.id)/content" -WebSession $developer.Session -OutFile $download
$head = [IO.File]::ReadAllBytes($download)[0..7] -join ','
"screenshot download: $((Get-Item $download).Length) bytes, PNG signature $(if ($head -eq '137,80,78,71,13,10,26,10') { 'ok' } else { "missing ($head)" })"
Remove-Item $download
