#!/bin/bash
# Publishes arp-admin-poc (server, Windows service and client in one self-contained win-x64 exe), packs it with
# the remote scripts, uploads the zip and stores SAS URLs in the state directory: code (read), results
# (create/write) and exchange (read/create/write, unused here).
source "$(dirname "$0")/common.sh"
DOTNET=${DOTNET:-dotnet}
out=$(mktemp -d); pkg="$out/poc"
mkdir -p "$pkg"
$DOTNET publish "$POC_ROOT/src/Poc.Admin" -c Release -r win-x64 --self-contained -o "$pkg/cli" -v q --nologo
cp -r "$(dirname "$0")/remote" "$pkg/scripts"
(cd "$out" && zip -qr poc09.zip poc)
sa=$(storage_account)
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
$AZ storage blob upload --account-name "$sa" --account-key "$key" -c code -n poc09.zip -f "$out/poc09.zip" --overwrite -o none
exp=$(date -u -d '+12 hours' '+%Y-%m-%dT%H:%MZ')
state_put code-url "https://$sa.blob.core.windows.net/code/poc09.zip?$($AZ storage blob generate-sas --account-name "$sa" --account-key "$key" -c code -n poc09.zip --permissions r --expiry "$exp" --https-only -o tsv)"
state_put results-url "https://$sa.blob.core.windows.net/results?$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n results --permissions cw --expiry "$exp" --https-only -o tsv)"
state_put exchange-url "https://$sa.blob.core.windows.net/exchange?$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n exchange --permissions rcwl --expiry "$exp" --https-only -o tsv)"
echo "package: $(du -h "$out/poc09.zip" | cut -f1)"; rm -rf "$out"
