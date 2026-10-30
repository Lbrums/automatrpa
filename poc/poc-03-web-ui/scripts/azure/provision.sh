#!/bin/bash
# Resource group, storage (code and results containers) and one Windows Server 2025 VM with no inbound
# port open; everything runs through "az vm run-command".
source "$(dirname "$0")/common.sh"
$AZ group create -n "$POC_RG" -l "$POC_LOCATION" --tags $tags -o none
sa=$(storage_account)
if ! $AZ storage account show -g "$POC_RG" -n "$sa" -o none 2>/dev/null; then
  $AZ storage account create -g "$POC_RG" -n "$sa" -l "$POC_LOCATION" --sku Standard_LRS --kind StorageV2 \
    --min-tls-version TLS1_2 --allow-blob-public-access false --https-only true --tags $tags -o none
fi
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
for c in code results; do $AZ storage container create --account-name "$sa" --account-key "$key" -n "$c" -o none; done
$AZ network vnet create -g "$POC_RG" -n arpoc03-vnet --address-prefixes 10.43.0.0/16 --subnet-name default --subnet-prefixes 10.43.0.0/24 --tags $tags -o none
$AZ network nsg create -g "$POC_RG" -n arpoc03-nsg --tags $tags -o none
if ! $AZ vm show -g "$POC_RG" -n "$POC_VM" -o none 2>/dev/null; then
  # Random admin password used once by Azure and never stored: nobody logs on.
  $AZ vm create -g "$POC_RG" -n "$POC_VM" --image "$POC_IMAGE" --size "$POC_VM_SIZE" \
    --admin-username pocadmin --admin-password @<(python3 -c 'import secrets,string; a=string.ascii_letters+string.digits; print("Aa1!"+"".join(secrets.choice(a) for _ in range(28)),end="")') \
    --vnet-name arpoc03-vnet --subnet default --nsg arpoc03-nsg --nsg-rule NONE \
    --public-ip-address "${POC_VM}-ip" --public-ip-sku Standard --os-disk-size-gb 128 \
    --computer-name ws2025-poc03 --tags $tags -o none
fi
$AZ vm show -g "$POC_RG" -n "$POC_VM" -d --query "{name:name,size:hardwareProfile.vmSize,state:powerState}" -o table
