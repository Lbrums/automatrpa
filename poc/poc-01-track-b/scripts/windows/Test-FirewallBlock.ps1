<#
.SYNOPSIS
  Checks whether a Windows Firewall rule actually cuts a TCP connection to a
  local port. Windows Firewall is generally not applied to loopback traffic,
  so on a single machine "-NetMode firewall" may have NO effect; this script
  tells which network-loss mode a round can use. Pending - run on Windows.
#>
param([int] $Port = 7443, [string] $TargetHost = '127.0.0.1')
$ErrorActionPreference = 'Stop'
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Any, $Port)
$listener.Start()
try {
    $before = Test-NetConnection -ComputerName $TargetHost -Port $Port -WarningAction SilentlyContinue
    New-NetFirewallRule -DisplayName 'poc-fw-probe' -Direction Outbound -Action Block -Protocol TCP -RemotePort $Port | Out-Null
    New-NetFirewallRule -DisplayName 'poc-fw-probe-in' -Direction Inbound -Action Block -Protocol TCP -LocalPort $Port | Out-Null
    Start-Sleep -Seconds 1
    $during = Test-NetConnection -ComputerName $TargetHost -Port $Port -WarningAction SilentlyContinue
} finally {
    Remove-NetFirewallRule -DisplayName 'poc-fw-probe', 'poc-fw-probe-in' -ErrorAction SilentlyContinue
    $listener.Stop()
}
"before rule: TcpTestSucceeded=$($before.TcpTestSucceeded)"
"with rule:   TcpTestSucceeded=$($during.TcpTestSucceeded)"
if ($before.TcpTestSucceeded -and -not $during.TcpTestSucceeded) {
    'RESULT: firewall blocks this path -> -NetMode firewall is usable.'
} else {
    'RESULT: firewall does NOT block this path -> use -NetMode proxy and record it in the results.'
}
