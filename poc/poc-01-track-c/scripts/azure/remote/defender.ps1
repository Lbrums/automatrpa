# Turns the Defender exclusion of C:\poc on or off (Set-DefenderExclusions.ps1).
$ErrorActionPreference = 'Stop'
& 'C:\poc\src\scripts\windows\Set-DefenderExclusions.ps1' -Mode '{{MODE}}'
