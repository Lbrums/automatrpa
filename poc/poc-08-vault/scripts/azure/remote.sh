#!/bin/bash
# Runs remote/<script>.ps1 on one VM (ws2019|ws2022|ws2025) through "az vm run-command invoke", filling
# {{CODE_URL}}, {{RESULTS_URL}}, {{EXCHANGE_URL}}, {{VM}} and Name=Value placeholders. The rendered file
# (it holds SAS URLs) lives in the state directory and is deleted after use.
source "$(dirname "$0")/common.sh"
vm=$1; script=$2; shift 2
tmp=$(mktemp "$POC_STATE_DIR/run-XXXXXX.ps1"); trap 'rm -f "$tmp"' EXIT
python3 - "$(dirname "$0")/remote/$script" "$tmp" "$vm" "$@" <<'PY'
import os, sys
src, dst, vm, *pairs = sys.argv[1:]
def st(n):
    p = os.path.join(os.environ["POC_STATE_DIR"], n)
    return open(p).read() if os.path.exists(p) else ""
text = open(src, encoding="utf-8").read()
values = {"CODE_URL": st("code-url"), "RESULTS_URL": st("results-url"), "EXCHANGE_URL": st("exchange-url"), "VM": vm, "ROUND": ""}
values.update(p.split("=", 1) for p in pairs)
for k, v in values.items(): text = text.replace("{{" + k + "}}", v)
open(dst, "w", encoding="utf-8").write(text)
PY
$AZ vm run-command invoke -g "$POC_RG" -n "arpoc08-$vm" --command-id RunPowerShellScript --scripts @"$tmp" --query "value[].message" -o tsv
