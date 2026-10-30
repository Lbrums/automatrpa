#!/bin/bash
# Publishes the launcher (self-contained win-x64), packs it with the steps and remote scripts, uploads
# the zip and stores read/write SAS URLs in the state directory.
source "$(dirname "$0")/common.sh"
DOTNET=${DOTNET:-dotnet}
out=$(mktemp -d); pkg="$out/poc"
mkdir -p "$pkg"
$DOTNET publish "$POC_ROOT/src/Poc.Isolation" -c Release -r win-x64 --self-contained -o "$pkg/bin" -v q --nologo
cp -r "$POC_ROOT/steps" "$pkg/steps"
cp -r "$(dirname "$0")/remote" "$pkg/scripts"
(cd "$out" && zip -qr poc04.zip poc)
sa=$(storage_account)
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
$AZ storage blob upload --account-name "$sa" --account-key "$key" -c code -n poc04.zip -f "$out/poc04.zip" --overwrite -o none
exp=$(date -u -d '+12 hours' '+%Y-%m-%dT%H:%MZ')
state_put code-url "https://$sa.blob.core.windows.net/code/poc04.zip?$($AZ storage blob generate-sas --account-name "$sa" --account-key "$key" -c code -n poc04.zip --permissions r --expiry "$exp" --https-only -o tsv)"
state_put results-url "https://$sa.blob.core.windows.net/results?$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n results --permissions cw --expiry "$exp" --https-only -o tsv)"
echo "package: $(du -h "$out/poc04.zip" | cut -f1)"; rm -rf "$out"
