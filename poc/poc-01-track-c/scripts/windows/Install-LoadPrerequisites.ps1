<#
.SYNOPSIS
  Track C additions to Install-Prerequisites.ps1 (PoC-01, disposable, DEC-50):
  the load steps' Python packages (hash-pinned), Playwright's Chromium in a
  machine-wide folder, and the W3 dataset. Pending - run on Windows.

.EXAMPLE
  .\Install-LoadPrerequisites.ps1
#>
param(
    [string] $BrowsersPath = 'C:\poc\pw-browsers',
    [string] $DatasetPath = 'C:\poc\data\sales-100k.csv'
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')

# Machine-wide browser folder, so the agent (SYSTEM) and an interactive user
# use the same Chromium build.
New-Item -ItemType Directory -Force -Path $BrowsersPath | Out-Null
[Environment]::SetEnvironmentVariable('PLAYWRIGHT_BROWSERS_PATH', $BrowsersPath, 'Machine')
$env:PLAYWRIGHT_BROWSERS_PATH = $BrowsersPath

# Native tools write progress to stderr; Windows PowerShell 5.1 must not
# turn that into a terminating error (FINDINGS D-7 of Track B).
$ErrorActionPreference = 'Continue'
python -m pip install --disable-pip-version-check --require-hashes -r (Join-Path $root 'steps\requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'pip install of the step requirements failed' }
python -m playwright install chromium
if ($LASTEXITCODE -ne 0) { throw 'playwright install chromium failed' }
$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force -Path (Split-Path $DatasetPath) | Out-Null
if (-not (Test-Path $DatasetPath)) {
    python (Join-Path $root 'support\generate_dataset.py') $DatasetPath
    if ($LASTEXITCODE -ne 0) { throw 'dataset generation failed' }
}
python -c "import playwright, psutil, openpyxl; print('step packages ok')"
"dataset: $DatasetPath ($([math]::Round((Get-Item $DatasetPath).Length / 1MB, 1)) MB)"
