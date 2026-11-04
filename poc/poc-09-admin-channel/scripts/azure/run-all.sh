#!/bin/bash
# Phase 1 on the three VMs in parallel, then phase 2 in a ring (each VM tries the next VM's pipe over SMB).
# The pocadm password is generated here, kept in the state directory, passed to the rendered scripts (which
# remote.sh deletes after use) and never printed. It protects throwaway accounts on throwaway VMs.
source "$(dirname "$0")/common.sh"
pw=$(state_get adm-pw)
if [ -z "$pw" ]; then pw="Aa1!$(python3 -c 'import secrets,string; a=string.ascii_letters+string.digits; print("".join(secrets.choice(a) for _ in range(28)),end="")')"; state_put adm-pw "$pw"; fi
for vm in $POC_VMS; do bash "$(dirname "$0")/remote.sh" "$vm" phase1.ps1 "ADM_PW=$pw" > "$POC_STATE_DIR/phase1-$vm.log" 2>&1 & done
wait
ip_of() { $AZ vm list-ip-addresses -g "$POC_RG" -n "arpoc09-$1" --query "[0].virtualMachine.network.privateIpAddresses[0]" -o tsv; }
set -- $POC_VMS
ring=("$@" "$1")
for i in 0 1 2; do
  src=${ring[$i]}; dst=${ring[$((i + 1))]}
  bash "$(dirname "$0")/remote.sh" "$src" phase2.ps1 "ADM_PW=$pw" "TARGET=$dst" "TARGET_IP=$(ip_of "$dst")" > "$POC_STATE_DIR/phase2-$src.log" 2>&1 &
done
wait
for f in "$POC_STATE_DIR"/phase*.log; do echo "== $(basename "$f")"; sed "s/$pw/***/g" "$f" | tail -40; done
