#!/bin/bash
# Service-principal login. The secret is handed to the CLI through a file
# descriptor (@/dev/fd/N), never as a literal command-line argument.
source "$(dirname "$0")/common.sh"
client=${!CLIENT_ID_VAR:?set $CLIENT_ID_VAR (application/client id)}
tenant=${!TENANT_ID_VAR:?set $TENANT_ID_VAR (directory/tenant id)}
: "${!CLIENT_SECRET_VAR:?set $CLIENT_SECRET_VAR (client secret value)}"
$AZ login --service-principal --username "$client" --tenant "$tenant" \
  --password @<(printf '%s' "${!CLIENT_SECRET_VAR}") --output none
if [ -n "${POC_SUBSCRIPTION:-}" ]; then $AZ account set --subscription "$POC_SUBSCRIPTION"; fi
$AZ account show --query "{subscription:name, id:id, tenant:tenantId, user:user.type}" -o table
