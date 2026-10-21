#!/bin/bash
# Packs the committed PoC (git archive of HEAD) and uploads it; stores short-lived
# SAS URLs (read for code, create/write for results) in the local state dir.
source "$(dirname "$0")/common.sh"
sa=$(storage_account)
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
commit=$(git -C "$POC_ROOT" rev-parse --short HEAD)
zip="$POC_STATE_DIR/poc-$commit.zip"
repo=$(git -C "$POC_ROOT" rev-parse --show-toplevel)
prefix=$(realpath --relative-to="$repo" "$POC_ROOT")
# Paths in the archive are relative to the PoC folder (C:\poc\src on the VM).
git -C "$repo" archive --format=zip -o "$zip" "HEAD:$prefix"
$AZ storage blob upload --account-name "$sa" --account-key "$key" -c code -n "poc-$commit.zip" -f "$zip" --overwrite -o none
expiry=$(date -u -d '+3 days' +%Y-%m-%dT%H:%MZ)
read_sas=$($AZ storage blob generate-sas --account-name "$sa" --account-key "$key" -c code -n "poc-$commit.zip" \
  --permissions r --expiry "$expiry" --https-only -o tsv)
write_sas=$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n results \
  --permissions cw --expiry "$expiry" --https-only -o tsv)
state_put code-url "https://$sa.blob.core.windows.net/code/poc-$commit.zip?$read_sas"
state_put results-url "https://$sa.blob.core.windows.net/results?$write_sas"
state_put code-commit "$commit"
echo "uploaded poc-$commit.zip; SAS valid until $expiry (stored in $POC_STATE_DIR, not printed)"
