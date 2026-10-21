<#
.SYNOPSIS
  Server counters for PoC-01 Track C (disposable, DEC-50). Writes, every
  -IntervalSeconds, the CSV the harness reads:
    t_ms,cpu_pct,mem_used_pct,disk_queue,processes,handles
  Runs until stopped. Pending - run on Windows.

.EXAMPLE
  .\Collect-Counters.ps1 -OutFile C:\poc\runs\ws2022-ramp\counters.csv
#>
param([string] $OutFile, [int] $IntervalSeconds = 5)
$ErrorActionPreference = 'Stop'
if (-not $OutFile) { throw '-OutFile is required' }
New-Item -ItemType Directory -Force -Path (Split-Path $OutFile) | Out-Null
$totalMb = (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1MB
$paths = @(
    '\Processor(_Total)\% Processor Time',
    '\Memory\Available MBytes',
    '\PhysicalDisk(_Total)\Avg. Disk Queue Length',
    '\System\Processes',
    '\Process(_Total)\Handle Count'
)
$inv = [Globalization.CultureInfo]::InvariantCulture
Set-Content -Path $OutFile -Value 't_ms,cpu_pct,mem_used_pct,disk_queue,processes,handles' -Encoding ascii
while ($true) {
    $s = (Get-Counter -Counter $paths -SampleInterval $IntervalSeconds -MaxSamples 1).CounterSamples
    $v = @{}
    foreach ($c in $s) { $v[$c.Path.Split('\')[-1]] = $c.CookedValue }
    $t = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $mem = 100 * (1 - $v['available mbytes'] / $totalMb)
    $line = '{0},{1},{2},{3},{4},{5}' -f $t, $v['% processor time'].ToString('F1', $inv), $mem.ToString('F1', $inv),
        $v['avg. disk queue length'].ToString('F2', $inv), [int]$v['processes'], [int]$v['handle count']
    Add-Content -Path $OutFile -Value $line -Encoding ascii
}
