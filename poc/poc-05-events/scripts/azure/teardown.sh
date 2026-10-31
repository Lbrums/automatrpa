#!/bin/bash
# Deletes everything the PoC-05 runs created.
source "$(dirname "$0")/common.sh"
$AZ group delete -n "$POC_RG" --yes --no-wait
rm -rf "$POC_STATE_DIR"
echo "deleting $POC_RG"
