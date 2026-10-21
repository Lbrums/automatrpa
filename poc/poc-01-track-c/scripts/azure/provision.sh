#!/bin/bash
# PoC-01 Track C: creates the resource group, a storage account for code and
# results, a VNet, the support machine and one measured server per Windows
# Server version in POC_VERSIONS.
#
# - Measured servers: NSG with NO inbound rule; a Standard public IP only for
#   outbound downloads. Everything runs through "az vm run-command".
# - Support machine (test web app and simulated API, never on the measured
#   server): its NSG allows inbound TCP $POC_SUPPORT_PORT from the VNet only.
#
# Check the quota first: ./check-quota.sh
source "$(dirname "$0")/common.sh"
tags="purpose=automatos-poc01 track=C decision=DEC-55 profile=$POC_PROFILE"
POC_SUPPORT_PORT=${POC_SUPPORT_PORT:-8080}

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

$AZ network vnet create -g "$POC_RG" -n "${POC_PREFIX}-vnet" --address-prefixes 10.43.0.0/16 \
  --subnet-name default --subnet-prefixes 10.43.0.0/24 --tags $tags -o none
$AZ network nsg create -g "$POC_RG" -n "${POC_PREFIX}-nsg" --tags $tags -o none
$AZ network nsg create -g "$POC_RG" -n "${POC_PREFIX}-sup-nsg" --tags $tags -o none
$AZ network nsg rule create -g "$POC_RG" --nsg-name "${POC_PREFIX}-sup-nsg" -n allow-vnet-support --priority 100 \
  --direction Inbound --access Allow --protocol Tcp --source-address-prefixes VirtualNetwork \
  --destination-port-ranges "$POC_SUPPORT_PORT" -o none

# Random admin password, used once by Azure and never stored: nobody logs on.
new_password() {
  python3 -c 'import secrets,string; a=string.ascii_letters+string.digits; print("Aa1!"+"".join(secrets.choice(a) for _ in range(28)),end="")'
}

create_vm() {  # name image size nsg computer-name extra-tags
  local name=$1
  if $AZ vm show -g "$POC_RG" -n "$name" -o none 2>/dev/null; then echo "$name exists"; return; fi
  $AZ vm create -g "$POC_RG" -n "$name" --image "$2" --size "$3" \
    --admin-username pocadmin --admin-password @<(new_password) \
    --vnet-name "${POC_PREFIX}-vnet" --subnet default --nsg "$4" --nsg-rule NONE \
    --public-ip-address "${name}-ip" --public-ip-sku Standard --os-disk-size-gb 128 --storage-sku Premium_LRS \
    --computer-name "$5" --tags $tags $6 --no-wait -o none
  echo "creating $name ($2, $3)"
}

create_vm "$(support_vm_name)" "$(image_for 2022)" "$POC_SUPPORT_SIZE" "${POC_PREFIX}-sup-nsg" "poc-support" "role=support"
for v in $POC_VERSIONS; do
  create_vm "$(vm_name "$v")" "$(image_for "$v")" "$POC_VM_SIZE" "${POC_PREFIX}-nsg" "ws$v-load" "role=measured version=$v"
done
$AZ vm wait -g "$POC_RG" -n "$(support_vm_name)" --created -o none
for v in $POC_VERSIONS; do $AZ vm wait -g "$POC_RG" -n "$(vm_name "$v")" --created -o none; done

ip=$($AZ vm list-ip-addresses -g "$POC_RG" -n "$(support_vm_name)" \
  --query "[0].virtualMachine.network.privateIpAddresses[0]" -o tsv)
state_put support-url "http://$ip:$POC_SUPPORT_PORT"
echo "support URL (private, VNet only): http://$ip:$POC_SUPPORT_PORT"
$AZ vm list -g "$POC_RG" -d --query "[].{name:name, size:hardwareProfile.vmSize, state:powerState, image:storageProfile.imageReference.sku, ip:privateIps}" -o table
