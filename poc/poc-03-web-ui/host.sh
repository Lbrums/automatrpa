#!/usr/bin/env bash
# Start or stop the PoC-03 host on Linux: ./host.sh start [extra args] | ./host.sh stop
set -euo pipefail
cd "$(dirname "$0")"
pidfile=.host.pid
case "${1:-}" in
  start)
    shift
    [ -f $pidfile ] && kill "$(cat $pidfile)" 2>/dev/null || true
    nohup ~/.dotnet/dotnet src/Poc.WebHost/bin/Release/net10.0/Poc.WebHost.dll --root "$PWD" --urls http://127.0.0.1:5080 "$@" > .host.log 2>&1 &
    echo $! > $pidfile
    for _ in $(seq 50); do curl -sf -o /dev/null http://127.0.0.1:5080/openapi/v0.json && exit 0; sleep 0.2; done
    echo "host did not start"; cat .host.log; exit 1 ;;
  stop)
    [ -f $pidfile ] && kill "$(cat $pidfile)" 2>/dev/null || true; rm -f $pidfile ;;
  *) echo "usage: $0 start|stop"; exit 2 ;;
esac
