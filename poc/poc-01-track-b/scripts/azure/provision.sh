#!/bin/bash
# Creates the resource group, a storage account for code and results, a VNet
# with an NSG that allows NO inbound traffic, and one VM per Windows Server
# version. VMs get a Standard public IP only for outbound access (downloads).
# No RDP/WinRM port is opened: everything runs through "az vm run-command".
source "$(dirname "$0")/common.sh"
tags="purpose=automatos-poc01 track=B decision=DEC-55"

if ! $AZ group show -n "$POC_RG" -o none 2>/dev/null; then
  $AZ group create -n "$POC_RG" -l "$POC_LOCATION" --tags $tags -o none
fi
sa=$(storage_account)
if ! $AZ storage account show -g "$POC_RG" -n "$sa" -o none 2>/dev/null; then
  $AZ storage account create -g "$POC_RG" -n "$sa" -l "$POC_LOCATION" --sku Standard_LRS --kind StorageV2 \
    --min-tls-version TLS1_2 --allow-blob-public-access false --https-only true --tags $tags -o none
fi
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
for c in code results; do
  $AZ storage container create --account-name "$sa" --account-key "$key" -n "$c" -o none
done

$AZ network vnet create -g "$POC_RG" -n "${POC_PREFIX}-vnet" --address-prefixes 10.42.0.0/16 \
  --subnet-name default --subnet-prefixes 10.42.0.0/24 --tags $tags -o none
$AZ network nsg create -g "$POC_RG" -n "${POC_PREFIX}-nsg" --tags $tags -o none

for v in $POC_VERSIONS; do
  name=$(vm_name "$v")
  if $AZ vm show -g "$POC_RG" -n "$name" -o none 2>/dev/null; then echo "$name exists"; continue; fi
  # Random admin password, used once by Azure and never stored: nobody logs on.
  $AZ vm create -g "$POC_RG" -n "$name" --image "$(image_for "$v")" --size "$POC_VM_SIZE" \
    --admin-username pocadmin --admin-password @<(python3 -c 'import secrets,string; a=string.ascii_letters+string.digits; print("Aa1!"+"".join(secrets.choice(a) for _ in range(28)),end="")') \
    --vnet-name "${POC_PREFIX}-vnet" --subnet default --nsg "${POC_PREFIX}-nsg" --nsg-rule NONE \
    --public-ip-address "${name}-ip" --public-ip-sku Standard --os-disk-size-gb 128 --storage-sku Premium_LRS \
    --computer-name "ws$v-poc" --tags $tags version="$v" --no-wait -o none
  echo "creating $name ($(image_for "$v"), $POC_VM_SIZE)"
done
for v in $POC_VERSIONS; do $AZ vm wait -g "$POC_RG" -n "$(vm_name "$v")" --created -o none; done
$AZ vm list -g "$POC_RG" -d --query "[].{name:name, size:hardwareProfile.vmSize, state:powerState, image:storageProfile.imageReference.sku}" -o table
