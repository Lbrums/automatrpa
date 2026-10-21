#!/bin/sh
# Runs one Track B campaign on Linux (development only; NOT representative of
# Windows Server). Usage:
#   run-campaign.sh sqlite   <work-dir> [injections] [seed]
#   run-campaign.sh postgres <work-dir> [injections] [seed]   (needs PGDATA_DIR, PG_PORT)
set -eu
root=$(cd "$(dirname "$0")/../.." && pwd)
db=$1
work=$(mkdir -p "$2" && cd "$2" && pwd)
injections=${3:-1000}
seed=${4:-$(date +%s)}
harness="$root/out/Poc.Harness/Poc.Harness.dll"
case "$db" in
  sqlite)
    exec dotnet "$harness" campaign --db sqlite --db-target "$work/platform.db" --work "$work" \
      --injections "$injections" --seed "$seed" --core-port "${CORE_PORT:-7443}" --csv "$work/campaign.csv"
    ;;
  postgres)
    pgdata=${PGDATA_DIR:?set PGDATA_DIR}
    port=${PG_PORT:-55432}
    dbname="poc_campaign_$seed"
    psql -h 127.0.0.1 -p "$port" -U postgres -q -c "CREATE DATABASE $dbname"
    exec dotnet "$harness" campaign --db postgres --db-target "Host=127.0.0.1;Port=$port;Username=postgres;Database=$dbname" \
      --work "$work" --injections "$injections" --seed "$seed" --core-port "${CORE_PORT:-7543}" --csv "$work/campaign.csv" \
      --db-stop-cmd "$root/scripts/linux/pg-local.sh stop $pgdata $port" \
      --db-start-cmd "$root/scripts/linux/pg-local.sh start $pgdata $port"
    ;;
  *) echo "usage: $0 sqlite|postgres <work-dir> [injections] [seed]" >&2; exit 2 ;;
esac
