#!/bin/bash
# Downloads every results zip uploaded by the VMs into the given directory.
source "$(dirname "$0")/common.sh"
out=${1:?usage: fetch-results.sh <dir>}
mkdir -p "$out"
sa=$(storage_account)
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
$AZ storage blob download-batch --account-name "$sa" --account-key "$key" -s results -d "$out" --overwrite -o none
ls -la "$out"
