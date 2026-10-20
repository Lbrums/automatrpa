#!/bin/sh
# Builds and publishes the PoC into ./out (Linux development only; NOT representative).
set -eu
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
for p in Poc.Core Poc.Agent Poc.Harness Poc.Verifier; do
  dotnet publish "src/$p/$p.csproj" -c Release -o "out/$p" --nologo -v q
done
echo "published to $root/out"
