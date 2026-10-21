<#
.SYNOPSIS
  PoC-01 Track C (disposable, DEC-50): the plan measures with Microsoft
  Defender active, as in production, and again with the PoC working folders
  excluded, to quantify the antivirus cost. Get-Environment.ps1 records the
  resulting state in every round. Pending - run on Windows.

.EXAMPLE
  .\Set-DefenderExclusions.ps1 -Mode on    # exclude C:\poc and the browsers folder
  .\Set-DefenderExclusions.ps1 -Mode off   # back to no exclusions
#>
param([ValidateSet('on', 'off')] [string] $Mode, [string[]] $Paths = @('C:\poc'))
$ErrorActionPreference = 'Stop'
if (-not $Mode) { throw '-Mode on|off is required' }
if ($Mode -eq 'on') { Add-MpPreference -ExclusionPath $Paths } else { Remove-MpPreference -ExclusionPath $Paths }
$p = Get-MpPreference
"exclusion paths now: $(if ($p.ExclusionPath) { $p.ExclusionPath -join '; ' } else { 'none' })"
"real-time protection enabled: $(-not $p.DisableRealtimeMonitoring)"
