#!/bin/bash
# Publishes the host and the bench (self-contained win-x64), packs them with the page, the browser tests
# and the remote scripts, uploads the zip and stores read/write SAS URLs in the state directory.
source "$(dirname "$0")/common.sh"
DOTNET=${DOTNET:-dotnet}
out=$(mktemp -d); pkg="$out/poc"
mkdir -p "$pkg/browser-tests"
$DOTNET publish "$POC_ROOT/src/Poc.Events" -c Release -r win-x64 --self-contained -o "$pkg/host" -v q --nologo
$DOTNET publish "$POC_ROOT/src/Poc.Events.Bench" -c Release -r win-x64 --self-contained -o "$pkg/bench" -v q --nologo
cp -r "$POC_ROOT/web" "$pkg/web"
cp -r "$POC_ROOT/browser-tests/tests" "$POC_ROOT/browser-tests/package.json" "$POC_ROOT/browser-tests/package-lock.json" "$POC_ROOT/browser-tests/playwright.config.mjs" "$pkg/browser-tests/"
cp -r "$(dirname "$0")/remote" "$pkg/scripts"
(cd "$out" && zip -qr poc05.zip poc)
sa=$(storage_account)
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
$AZ storage blob upload --account-name "$sa" --account-key "$key" -c code -n poc05.zip -f "$out/poc05.zip" --overwrite -o none
exp=$(date -u -d '+12 hours' '+%Y-%m-%dT%H:%MZ')
state_put code-url "https://$sa.blob.core.windows.net/code/poc05.zip?$($AZ storage blob generate-sas --account-name "$sa" --account-key "$key" -c code -n poc05.zip --permissions r --expiry "$exp" --https-only -o tsv)"
state_put results-url "https://$sa.blob.core.windows.net/results?$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n results --permissions cw --expiry "$exp" --https-only -o tsv)"
echo "package: $(du -h "$out/poc05.zip" | cut -f1)"; rm -rf "$out"
