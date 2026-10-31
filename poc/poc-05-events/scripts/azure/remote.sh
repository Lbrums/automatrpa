#!/bin/bash
# Runs remote/<script>.ps1 on one VM (ws2019|ws2022|ws2025) through "az vm run-command invoke", filling
# {{CODE_URL}}, {{RESULTS_URL}}, {{VM}} and Name=Value placeholders. The rendered file is deleted after use.
source "$(dirname "$0")/common.sh"
vm=$1; script=$2; shift 2
tmp=$(mktemp "$POC_STATE_DIR/run-XXXXXX.ps1"); trap 'rm -f "$tmp"' EXIT
python3 - "$(dirname "$0")/remote/$script" "$tmp" "$vm" "$@" <<'PY'
import os, sys
src, dst, vm, *pairs = sys.argv[1:]
st = lambda n: open(os.path.join(os.environ["POC_STATE_DIR"], n)).read()
text = open(src, encoding="utf-8").read()
values = {"CODE_URL": st("code-url"), "RESULTS_URL": st("results-url"), "VM": vm, "NODE_VERSION": os.environ["NODE_VERSION"], "MINUTES": "60", "SECONDS": "300"}
values.update(p.split("=", 1) for p in pairs)
for k, v in values.items(): text = text.replace("{{" + k + "}}", v)
open(dst, "w", encoding="utf-8").write(text)
PY
$AZ vm run-command invoke -g "$POC_RG" -n "arpoc05-$vm" --command-id RunPowerShellScript --scripts @"$tmp" --query "value[].message" -o tsv
