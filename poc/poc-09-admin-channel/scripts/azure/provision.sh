#!/bin/bash
# Resource group, storage and three Windows Server VMs (2019, 2022, 2025) with no inbound port open;
# everything runs through "az vm run-command". The VMs share a subnet, so the remote-client case can reach
# another VM over SMB inside the virtual network.
source "$(dirname "$0")/common.sh"
$AZ group create -n "$POC_RG" -l "$POC_LOCATION" --tags $tags -o none
sa=$(storage_account)
if ! $AZ storage account show -g "$POC_RG" -n "$sa" -o none 2>/dev/null; then
  $AZ storage account create -g "$POC_RG" -n "$sa" -l "$POC_LOCATION" --sku Standard_LRS --kind StorageV2 \
    --min-tls-version TLS1_2 --allow-blob-public-access false --https-only true --tags $tags -o none
fi
key=$($AZ storage account keys list -g "$POC_RG" -n "$sa" --query "[0].value" -o tsv)
for c in code results exchange; do $AZ storage container create --account-name "$sa" --account-key "$key" -n "$c" -o none; done
$AZ network vnet create -g "$POC_RG" -n arpoc09-vnet --address-prefixes 10.49.0.0/16 --subnet-name default --subnet-prefixes 10.49.0.0/24 --tags $tags -o none
$AZ network nsg create -g "$POC_RG" -n arpoc09-nsg --tags $tags -o none
for vm in $POC_VMS; do
  if ! $AZ vm show -g "$POC_RG" -n "arpoc09-$vm" -o none 2>/dev/null; then
    # Random admin password used once by Azure and never stored: nobody logs on.
    $AZ vm create -g "$POC_RG" -n "arpoc09-$vm" --image "$(image_for "$vm")" --size "$POC_VM_SIZE" \
      --admin-username pocadmin --admin-password @<(python3 -c 'import secrets,string; a=string.ascii_letters+string.digits; print("Aa1!"+"".join(secrets.choice(a) for _ in range(28)),end="")') \
      --vnet-name arpoc09-vnet --subnet default --nsg arpoc09-nsg --nsg-rule NONE \
      --public-ip-address "arpoc09-$vm-ip" --public-ip-sku Standard --os-disk-size-gb 128 \
      --computer-name "$vm-poc09" --security-type TrustedLaunch --enable-secure-boot true --enable-vtpm true --tags $tags -o none &
  fi
done
wait
$AZ vm list -g "$POC_RG" -d --query "[].{name:name,size:hardwareProfile.vmSize,state:powerState}" -o table
