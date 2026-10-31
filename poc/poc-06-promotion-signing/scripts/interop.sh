#!/bin/bash
# ADR-010 validation item 6: verifies a promotion package with standard tools only (unzip, jq, base64,
# OpenSSL, sha256sum), without any PoC code: DSSE PAE signature, key id, manifest == signed payload,
# every file's SHA-256, no unlisted file, content hash (CA-027.4).
# usage: interop.sh <package.zip> <origin.pem>   -> prints OK lines; exit 0 only if everything verifies.
set -euo pipefail
pkg=$1; pem=$2
w=$(mktemp -d); trap 'rm -rf "$w"' EXIT
fail() { echo "FAIL $*"; exit 1; }
unzip -qq "$pkg" -d "$w/c"
env="$w/c/signature.dsse.json"
type=$(jq -er '.payloadType' "$env")
[ "$type" = "application/vnd.automatrpa.promotion.v1+json" ] || fail "payloadType $type"
jq -er '.payload' "$env" | base64 -d > "$w/payload"
cmp -s "$w/payload" "$w/c/manifest.json" || fail "manifest.json differs from the signed payload"
# PAE = "DSSEv1" SP len(type) SP type SP len(payload) SP payload (lengths in bytes)
printf 'DSSEv1 %d %s %d ' "$(printf %s "$type" | wc -c)" "$type" "$(stat -c %s "$w/payload")" > "$w/pae"
cat "$w/payload" >> "$w/pae"
keyid="sha256:$(openssl pkey -pubin -in "$pem" -outform DER | sha256sum | cut -d' ' -f1)"
sig=$(jq -er --arg k "$keyid" '[.signatures[] | select(.keyid == $k)][0].sig' "$env") || fail "no signature by $keyid"
printf %s "$sig" | base64 -d > "$w/sig.der"
openssl dgst -sha256 -verify "$pem" -signature "$w/sig.der" "$w/pae" >/dev/null || fail "signature does not verify with $keyid"
echo "OK signature ECDSA P-256/SHA-256 over PAE, key $keyid"
jq -r '.files[] | "\(.sha256)  \(.path)"' "$w/payload" > "$w/sums"
(cd "$w/c" && sha256sum --quiet --strict -c "$w/sums") || fail "file hashes"
echo "OK $(wc -l < "$w/sums") file hashes"
(cd "$w/c" && find . -type f ! -name manifest.json ! -name signature.dsse.json | sed 's|^\./||' | LC_ALL=C sort) > "$w/present"
jq -r '.files[].path' "$w/payload" | LC_ALL=C sort > "$w/listed"
cmp -s "$w/present" "$w/listed" || fail "files in the ZIP differ from the manifest: $(comm -3 "$w/present" "$w/listed" | head -3 | tr '\n' ' ')"
echo "OK no unlisted or missing file"
content="sha256:$(LC_ALL=C sort -k2 "$w/sums" | sha256sum | cut -d' ' -f1)"
[ "$content" = "$(jq -r .contentHash "$w/payload")" ] || fail "content hash $content"
echo "OK content hash $content"
