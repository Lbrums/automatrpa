#!/bin/bash
# Deletes the whole PoC resource group (VMs, disks, IPs, network, storage).
source "$(dirname "$0")/common.sh"
[ "${1:-}" = "--yes" ] || { echo "this deletes resource group $POC_RG; re-run with --yes" >&2; exit 2; }
$AZ group delete -n "$POC_RG" --yes --no-wait
rm -f "$POC_STATE_DIR"/code-url "$POC_STATE_DIR"/results-url
echo "deletion of $POC_RG requested"
