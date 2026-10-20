#!/bin/sh
# Local PostgreSQL cluster for Linux development runs (NOT representative of
# Windows Server). Usage: pg-local.sh init|start|stop|restart <data-dir> [port]
set -eu
cmd=$1
data=$2
port=${3:-55432}
bin=$(ls -d /usr/lib/postgresql/*/bin | sort -V | tail -1)
as_pg() { if [ "$(id -u)" = 0 ]; then runuser -u postgres -- "$@"; else "$@"; fi; }
case "$cmd" in
  init)
    mkdir -p "$data"
    [ "$(id -u)" = 0 ] && chown postgres:postgres "$data"
    as_pg "$bin/initdb" -D "$data" -U postgres --auth=trust >/dev/null
    printf "port = %s\nlisten_addresses = '127.0.0.1'\nunix_socket_directories = '%s'\nfsync = on\nsynchronous_commit = on\n" "$port" "$data" >> "$data/postgresql.conf"
    ;;
  start) as_pg "$bin/pg_ctl" -D "$data" -l "$data/server.log" -w start >/dev/null ;;
  # "immediate" = no clean shutdown, like a crashed service; recovery on start.
  stop) as_pg "$bin/pg_ctl" -D "$data" -m immediate -w stop >/dev/null ;;
  restart) "$0" stop "$data" "$port"; "$0" start "$data" "$port" ;;
  *) echo "usage: $0 init|start|stop|restart <data-dir> [port]" >&2; exit 2 ;;
esac
