#!/bin/bash
# Runs remote/<script>.ps1 on the VM through "az vm run-command invoke", filling {{CODE_URL}}, {{RESULTS_URL}},
# {{NODE_VERSION}} and Name=Value placeholders. The rendered file (with SAS URLs) is deleted after use.
source "$(dirname "$0")/common.sh"
script=$1; shift
tmp=$(mktemp "$POC_STATE_DIR/run-XXXXXX.ps1"); trap 'rm -f "$tmp"' EXIT
python3 - "$(dirname "$0")/remote/$script" "$tmp" "$@" <<'PY'
import os, sys
src, dst, *pairs = sys.argv[1:]
st = lambda n: open(os.path.join(os.environ["POC_STATE_DIR"], n)).read()
text = open(src, encoding="utf-8").read()
values = {"CODE_URL": st("code-url"), "RESULTS_URL": st("results-url"), "NODE_VERSION": os.environ["NODE_VERSION"], "THROTTLE": "0", "SPECS": "", "RUNS": "10"}
values.update(p.split("=", 1) for p in pairs)
for k, v in values.items(): text = text.replace("{{" + k + "}}", v)
open(dst, "w", encoding="utf-8").write(text)
PY
$AZ vm run-command invoke -g "$POC_RG" -n "$POC_VM" --command-id RunPowerShellScript --scripts @"$tmp" --query "value[].message" -o tsv
