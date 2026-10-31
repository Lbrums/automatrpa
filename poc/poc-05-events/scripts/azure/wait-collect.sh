#!/bin/bash
# Polls collect.ps1 on each VM until its results are uploaded, then downloads them all.
source "$(dirname "$0")/common.sh"
out=${1:?usage: wait-collect.sh <dir> <vm>...}; shift
for vm in "$@"; do
  # Output captured first: with pipefail, "| grep -q" would report the early-closed pipe as a failure.
  until status=$(bash "$(dirname "$0")/remote.sh" "$vm" collect.ps1 2>/dev/null); [[ $status == *uploaded* ]]; do sleep 30; done
  echo "$vm uploaded"
done
bash "$(dirname "$0")/fetch-results.sh" "$out" >/dev/null
# Windows PowerShell 5.1 writes zip entries with backslashes; extract them as directories.
for vm in "$@"; do
  rm -rf "${out:?}/$vm"
  python3 -c 'import sys, zipfile, pathlib
z = zipfile.ZipFile(sys.argv[1]); root = pathlib.Path(sys.argv[2])
for i in z.infolist():
    p = root / i.filename.replace("\\", "/"); p.parent.mkdir(parents=True, exist_ok=True)
    if not i.is_dir(): p.write_bytes(z.read(i))' "$out/$vm.zip" "$out/$vm"
done
