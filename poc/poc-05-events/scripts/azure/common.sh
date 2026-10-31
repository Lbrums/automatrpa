#!/bin/bash
# Shared settings for the PoC-05 Windows runs on Azure (DEC-55). Non-secret settings only; SAS URLs live
# in a state directory outside the repository and are never printed.
set -euo pipefail
AZ=${AZ:-az}
POC_RG=${POC_RG:-rg-automatrpa-poc05}
POC_LOCATION=${POC_LOCATION:-belgiumcentral}   # subscription policy allows only a few regions
POC_VM_SIZE=${POC_VM_SIZE:-Standard_B2s_v2}   # Bsv2 is the only family with quota (6 vCPU in the region): three 2-vCPU VMs
POC_VMS=${POC_VMS:-"ws2019 ws2022 ws2025"}
POC_STATE_DIR=${POC_STATE_DIR:-$HOME/.automatrpa-poc05-azure}
NODE_VERSION=${NODE_VERSION:-22.22.0}
export POC_STATE_DIR NODE_VERSION
mkdir -p "$POC_STATE_DIR"; chmod 700 "$POC_STATE_DIR"
POC_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
tags="purpose=automatrpa-poc05 decision=DEC-55 adr=ADR-009"
image_for() {
  case $1 in
    ws2019) echo MicrosoftWindowsServer:WindowsServer:2019-datacenter-gensecond:latest ;;
    ws2022) echo MicrosoftWindowsServer:WindowsServer:2022-datacenter-g2:latest ;;
    ws2025) echo MicrosoftWindowsServer:WindowsServer:2025-datacenter-g2:latest ;;
  esac
}
state_get() { cat "$POC_STATE_DIR/$1" 2>/dev/null || true; }
state_put() { (umask 077; printf '%s' "$2" > "$POC_STATE_DIR/$1"); }
storage_account() {
  local name; name=$(state_get storage-account)
  if [ -z "$name" ]; then name="arpoc05$(head -c 5 /dev/urandom | od -An -tx1 | tr -d ' \n')"; state_put storage-account "$name"; fi
  echo "$name"
}
