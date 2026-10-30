#!/bin/bash
# Builds the Windows package (self-contained host and flowc, built UI, tests, PoC-02 samples), uploads it
# and stores read/write SAS URLs in the state directory.
source "$(dirname "$0")/common.sh"
DOTNET=${DOTNET:-dotnet}
out=$(mktemp -d); pkg="$out/poc"
poc2="$POC_ROOT/../poc-02-flow-format"
mkdir -p "$pkg/poc-03-web-ui" "$pkg/poc-02-flow-format/src/Poc.Flow"
$DOTNET publish "$POC_ROOT/src/Poc.WebHost" -c Release -r win-x64 --self-contained -o "$pkg/poc-03-web-ui/host" -v q --nologo
$DOTNET publish "$poc2/src/Poc.FlowCli" -c Release -r win-x64 --self-contained -o "$pkg/flowc" -v q --nologo
(cd "$POC_ROOT/web" && npm run -s build >/dev/null 2>&1)
tar -C "$POC_ROOT" --exclude node_modules --exclude test-results --exclude playwright-report -cf - web fixtures | tar -C "$pkg/poc-03-web-ui" -xf -
cp -r "$poc2/catalog" "$poc2/samples" "$pkg/poc-02-flow-format/"
cp -r "$poc2/src/Poc.Flow/Schema" "$pkg/poc-02-flow-format/src/Poc.Flow/"
cp -r "$(dirname "$0")/remote" "$pkg/scripts"
(cd "$out" && zip -qr poc03.zip poc)
sa=$(storage_account)
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
$AZ storage blob upload --account-name "$sa" --account-key "$key" -c code -n poc03.zip -f "$out/poc03.zip" --overwrite -o none
exp=$(date -u -d '+12 hours' '+%Y-%m-%dT%H:%MZ')
state_put code-url "https://$sa.blob.core.windows.net/code/poc03.zip?$($AZ storage blob generate-sas --account-name "$sa" --account-key "$key" -c code -n poc03.zip --permissions r --expiry "$exp" --https-only -o tsv)"
state_put results-url "https://$sa.blob.core.windows.net/results?$($AZ storage container generate-sas --account-name "$sa" --account-key "$key" -n results --permissions cw --expiry "$exp" --https-only -o tsv)"
echo "package: $(du -h "$out/poc03.zip" | cut -f1)"; rm -rf "$out"
