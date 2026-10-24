<#
  One PoC-01 Track C load run (run as SYSTEM through launch.ps1).
  Not an advanced script on purpose: -Db would clash with -Debug's alias 'db'.
#>
param([string] $Version, [string] $Kind, [string] $Db, [string] $SupportUrl, [string] $Mix = 'mixed',
      [object] $Levels = '1,2,5,10,20,30,40', [double] $WarmupMinutes = 1, [double] $LevelMinutes = 15,
      [string] $Label = '', [string] $StepPriority = 'normal',
      [int] $MaxConcurrency = 0)
$ErrorActionPreference = 'Stop'
# -Levels 1,2,4 without quotes arrives as an array; the harness wants '1,2,4'.
$Levels = @($Levels) -join ','
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$pgService = (Get-Service | Where-Object { $_.Name -like 'postgresql*' } | Select-Object -First 1).Name
$name = "ws$Version-$Kind-$(if ($Kind -eq 'burst') { 'published' } else { $Mix })-$Db$(if ($Label) { "-$Label" })"
& 'C:\poc\src\scripts\windows\Invoke-Load.ps1' -Kind $Kind -Db $Db -WorkDir "C:\poc\runs\$name" -SupportUrl $SupportUrl `
    -Mix $Mix -Levels $Levels -WarmupMinutes $WarmupMinutes -LevelMinutes $LevelMinutes -PgService $pgService -StepPriority $StepPriority -MaxConcurrency $MaxConcurrency
