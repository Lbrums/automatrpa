#!/bin/bash
# Runs a remote phase on one VM through "az vm run-command invoke".
#   remote.sh <version | sup> <script.ps1 in remote/> [Name=Value ...]
# "sup" targets the support machine. {{CODE_URL}}, {{RESULTS_URL}},
# {{SUPPORT_URL}}, {{PYTHON_VERSION}}, {{PG_INSTALLER_URL}} and {{VERSION}}
# placeholders are filled in; the rendered file is deleted after use.
source "$(dirname "$0")/common.sh"
v=$1; script=$2; shift 2
tmp=$(mktemp "$POC_STATE_DIR/run-XXXXXX.ps1")
trap 'rm -f "$tmp"' EXIT
python3 - "$(dirname "$0")/remote/$script" "$tmp" "$v" "$@" <<'PY'
import os, sys
src, dst, version, *pairs = sys.argv[1:]
state = os.environ.get("POC_STATE_DIR")
def st(name):
    p = os.path.join(state, name)
    return open(p).read() if os.path.exists(p) else ""
text = open(src, encoding="utf-8").read()
values = {"CODE_URL": st("code-url"), "RESULTS_URL": st("results-url"), "SUPPORT_URL": st("support-url"), "VERSION": version,
          "PYTHON_VERSION": os.environ["PYTHON_VERSION"], "PG_INSTALLER_URL": os.environ["PG_INSTALLER_URL"]}
for p in pairs:
    k, _, val = p.partition("=")
    values[k] = val
for _ in range(2):  # ARGS may contain placeholders itself
    for k, val in values.items():
        text = text.replace("{{" + k + "}}", val)
open(dst, "w", encoding="utf-8").write(text)
PY
if [ "$v" = sup ]; then target=$(support_vm_name); else target=$(vm_name "$v"); fi
$AZ vm run-command invoke -g "$POC_RG" -n "$target" --command-id RunPowerShellScript \
  --scripts @"$tmp" --query "value[].message" -o tsv
