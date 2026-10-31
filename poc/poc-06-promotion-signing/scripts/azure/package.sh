#!/bin/bash
# Publishes the CLI and the suite (self-contained win-x64), packs them with the remote scripts, uploads the
# zip and stores SAS URLs in the state directory: code (read), results (create/write) and exchange
# (read/create/write, for the packages and public keys the VMs verify from each other).
source "$(dirname "$0")/common.sh"
DOTNET=${DOTNET:-dotnet}
out=$(mktemp -d); pkg="$out/poc"
mkdir -p "$pkg"
$DOTNET publish "$POC_ROOT/src/Poc.Signing.Cli" -c Release -r win-x64 --self-contained -o "$pkg/cli" -v q --nologo
$DOTNET publish "$POC_ROOT/src/Poc.Signing.Suite" -c Release -r win-x64 --self-contained -o "$pkg/suite" -v q --nologo
cp -r "$(dirname "$0")/remote" "$pkg/scripts"
(cd "$out" && zip -qr poc06.zip poc)
sa=$(storage_account)
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
$AZ storage blob upload --account-name "$sa" --account-key "$key" -c code -n poc06.zip -f "$out/poc06.zip" --overwrite -o none
exp=$(date -u -d '+12 hours' '+%Y-%m-%dT%H:%MZ')
state_put code-url "https://$sa.blob.core.windows.net/code/poc06.zip?$($AZ storage blob generate-sas --account-name "$sa" --account-key "$key" -c code -n poc06.zip --permissions r --expiry "$exp" --https-only -o tsv)"
state_put results-url "https://$sa.blob.core.windows.net/results?$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n results --permissions cw --expiry "$exp" --https-only -o tsv)"
state_put exchange-url "https://$sa.blob.core.windows.net/exchange?$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n exchange --permissions rcwl --expiry "$exp" --https-only -o tsv)"
echo "package: $(du -h "$out/poc06.zip" | cut -f1)"; rm -rf "$out"
