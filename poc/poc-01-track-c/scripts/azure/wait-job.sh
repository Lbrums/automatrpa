#!/bin/bash
# Waits until a job started with launch.ps1 writes its exit file, printing the
# last lines of its log every interval. Completion is read from the job's own
# exit file, never from scheduled-task state (Track B FINDINGS, operational note).
#   wait-job.sh <version | sup> <job> [interval seconds, default 300]
source "$(dirname "$0")/common.sh"
v=$1; job=$2; every=${3:-300}
while true; do
  # A status call can fail transiently (e.g. "Conflict" while another
  # run-command is in progress); common.sh sets -e/pipefail, so never let
  # that end the wait as if the job had failed.
  out=$("$(dirname "$0")/remote.sh" "$v" status.ps1 TAIL=3 2>&1 | grep -v '^WARNING') || true
  if echo "$out" | grep -q "== $job (exit="; then
    echo "$out" | grep -A3 "== $job (exit="
    code=$(echo "$out" | sed -n "s/== $job (exit=\([0-9-]*\)).*/\1/p" | head -1)
    exit "${code:-1}"
  fi
  echo "[$(date -u +%H:%M:%S)] $job running: $(echo "$out" | grep -A3 "== $job" | tail -1 | cut -c1-160)"
  sleep "$every"
done
