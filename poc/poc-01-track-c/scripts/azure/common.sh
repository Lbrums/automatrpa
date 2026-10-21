#!/bin/bash
# Shared settings for the Azure rounds of PoC-01 Track C (DEC-55, DEC-60).
# Non-secret settings only. Credentials come from environment variables whose
# NAMES are configurable below; their values are never printed or written.
set -euo pipefail

AZ=${AZ:-az}
POC_RG=${POC_RG:-rg-automatos-poc01c}
POC_LOCATION=${POC_LOCATION:-eastus2}
# PoC-01 plan profiles for the measured server; the support machine is
# separate (test web app and simulated API, never on the measured server).
POC_PROFILE=${POC_PROFILE:-minimum}
case "$POC_PROFILE" in
  minimum) POC_VM_SIZE=${POC_VM_SIZE:-Standard_D4s_v4} ;;   # 4 vCPU, 16 GB
  base)    POC_VM_SIZE=${POC_VM_SIZE:-Standard_D8s_v4} ;;   # 8 vCPU, 32 GB (reference server)
  high)    POC_VM_SIZE=${POC_VM_SIZE:-Standard_D32s_v4} ;;  # 32 vCPU, 128 GB (limit test)
  *) echo "unknown POC_PROFILE $POC_PROFILE (minimum, base, high)" >&2; exit 2 ;;
esac
POC_SUPPORT_SIZE=${POC_SUPPORT_SIZE:-Standard_B2as_v2}        # 2 vCPU, 8 GB (plan "Apoio")
POC_PREFIX=${POC_PREFIX:-atpc}
POC_VERSIONS=${POC_VERSIONS:-"2022 2025"}                     # plan: capacity on 2022 and 2025
POC_STATE_DIR=${POC_STATE_DIR:-$HOME/.automatos-poc-azure-c}   # SAS URLs etc., outside the repo
PYTHON_VERSION=${PYTHON_VERSION:-3.13.16}
PG_INSTALLER_URL=${PG_INSTALLER_URL:-https://get.enterprisedb.com/postgresql/postgresql-16.15-1-windows-x64.exe}

CLIENT_ID_VAR=${CLIENT_ID_VAR:-AZ_APP_CLIENT}
TENANT_ID_VAR=${TENANT_ID_VAR:-AZ_APP_TENTANT}
CLIENT_SECRET_VAR=${CLIENT_SECRET_VAR:-AZ_SECRET_VALUE}

export POC_STATE_DIR PYTHON_VERSION PG_INSTALLER_URL
mkdir -p "$POC_STATE_DIR"
chmod 700 "$POC_STATE_DIR"
POC_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)

vm_name() { echo "${POC_PREFIX}-ws$1"; }
support_vm_name() { echo "${POC_PREFIX}-sup"; }

image_for() {
  case "$1" in
    2019) echo "MicrosoftWindowsServer:WindowsServer:2019-datacenter-gensecond:latest" ;;
    2022) echo "MicrosoftWindowsServer:WindowsServer:2022-datacenter-g2:latest" ;;
    2025) echo "MicrosoftWindowsServer:WindowsServer:2025-datacenter-g2:latest" ;;
    *) echo "unknown version $1" >&2; return 1 ;;
  esac
}

state_get() { cat "$POC_STATE_DIR/$1" 2>/dev/null || true; }
state_put() { (umask 077; printf '%s' "$2" > "$POC_STATE_DIR/$1"); }

storage_account() {
  local name
  name=$(state_get storage-account)
  if [ -z "$name" ]; then
    name="${POC_PREFIX}$(head -c 6 /dev/urandom | od -An -tx1 | tr -d ' \n')"
    state_put storage-account "$name"
  fi
  echo "$name"
}
