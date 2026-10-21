#!/bin/bash
# PoC-01 Track C: checks, before provisioning, that the region allows the
# measured servers (POC_VERSIONS x POC_VM_SIZE) plus the support machine,
# by VM family and by total regional vCPUs. Exit code 1 when they do not fit.
source "$(dirname "$0")/common.sh"

declare -A need_family
need_total=0
add() {  # size count
  local info
  info=$($AZ vm list-skus -l "$POC_LOCATION" --size "$1" --resource-type virtualMachines \
    --query "[?name=='$1'] | [0].[family, capabilities[?name=='vCPUs'].value | [0], length(restrictions[?type=='Location'])]" -o tsv | tr '\n' ' ')
  if [ -z "${info// /}" ]; then echo "$1 is not offered in $POC_LOCATION"; exit 1; fi
  read -r family vcpus restricted <<< "$info"
  if [ "$restricted" != "0" ]; then echo "$1 is restricted for this subscription in $POC_LOCATION"; exit 1; fi
  need_family[$family]=$(( ${need_family[$family]:-0} + vcpus * $2 ))
  need_total=$(( need_total + vcpus * $2 ))
}
add "$POC_VM_SIZE" "$(wc -w <<< "$POC_VERSIONS")"
add "$POC_SUPPORT_SIZE" 1

fits=0
usage() { $AZ vm list-usage -l "$POC_LOCATION" --query "[?name.value=='$1'].[currentValue, limit] | [0]" -o tsv | tr '\n' ' '; }
read -r cur lim <<< "$(usage cores)"
printf '%-28s need %3d  in use %3d  limit %3d\n' "regional vCPUs" "$need_total" "$cur" "$lim"
[ $(( cur + need_total )) -le "$lim" ] || fits=1
for f in "${!need_family[@]}"; do
  read -r cur lim <<< "$(usage "$f")"
  printf '%-28s need %3d  in use %3d  limit %3d\n' "$f" "${need_family[$f]}" "$cur" "$lim"
  [ $(( cur + ${need_family[$f]} )) -le "$lim" ] || fits=1
done
if [ $fits -eq 0 ]; then echo "OK: profile $POC_PROFILE fits in $POC_LOCATION"; else echo "DOES NOT FIT: profile $POC_PROFILE in $POC_LOCATION (request a quota increase or use another subscription/region)"; fi
exit $fits
