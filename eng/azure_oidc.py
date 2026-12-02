"""Azure access from GitHub Actions without a stored secret (RNF-012, DEC-153; RNF-003).

A workflow with `permissions: id-token: write` asks GitHub for an OpenID Connect token and exchanges it at
Microsoft Entra ID for an access token of a user-assigned managed identity that trusts this repository through a
federated credential. Nothing here reads a password, a key or a connection string: the only credential is the
short-lived token, kept in memory and never printed. Standard library only.

Used by `eng/release.py sign-key-vault` and `public-key-key-vault` (the release key, an EC P-256 key in Azure Key
Vault that cannot be exported) and by `eng/azure_drop.py` (the files of the Windows validation on Azure VMs).
"""

from __future__ import annotations

import base64
import json
import os
import urllib.error
import urllib.parse
import urllib.request

GITHUB_AUDIENCE = "api://AzureADTokenExchange"
KEY_VAULT_SCOPE = "https://vault.azure.net/.default"
STORAGE_SCOPE = "https://storage.azure.com/.default"
KEY_VAULT_API = "7.4"
STORAGE_API = "2023-11-03"
TIMEOUT = 60

# DER prefix of a SubjectPublicKeyInfo for an uncompressed P-256 point (id-ecPublicKey, prime256v1).
P256_SPKI_PREFIX = bytes.fromhex("3059301306072a8648ce3d020106082a8648ce3d030107034200")


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def b64url_decode(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def _request(method: str, url: str, *, headers: dict[str, str], body: bytes | None = None) -> bytes:
    if not url.startswith("https://"):
        raise SystemExit("only https endpoints are used (RNF-002)")
    request = urllib.request.Request(url, data=body, method=method, headers=headers)
    try:
        with urllib.request.urlopen(request, timeout=TIMEOUT) as response:  # noqa: S310 - https only, checked above
            return response.read()
    except urllib.error.HTTPError as refused:
        raise SystemExit(f"{method} {urllib.parse.urlsplit(url).netloc} answered {refused.code}: {_reason(refused)}") from None


def _reason(refused: urllib.error.HTTPError) -> str:
    """The error code and description of a refusal (Entra ID AADSTS codes, Azure error codes), never a token: the
    request's credentials are not in the answer."""
    try:
        answer = json.loads(refused.read(16384) or b"{}")
    except ValueError:
        return "no JSON error body"
    error = answer.get("error")
    if isinstance(error, dict):
        return f"{error.get('code')}: {error.get('message')}"
    return f"{error}: {str(answer.get('error_description', '')).splitlines()[0] if answer.get('error_description') else ''}"


def github_oidc_token() -> str:
    """The OIDC token of this workflow run, from the runner's request endpoint (needs `id-token: write`)."""
    url = os.environ.get("ACTIONS_ID_TOKEN_REQUEST_URL")
    bearer = os.environ.get("ACTIONS_ID_TOKEN_REQUEST_TOKEN")
    if not url or not bearer:
        raise SystemExit("no GitHub OIDC endpoint: the job needs permissions id-token: write")
    separator = "&" if "?" in url else "?"
    answer = _request("GET", f"{url}{separator}audience={urllib.parse.quote(GITHUB_AUDIENCE)}",
                      headers={"Authorization": f"bearer {bearer}", "Accept": "application/json"})
    return json.loads(answer)["value"]


def access_token(tenant: str, client_id: str, scope: str) -> str:
    """Exchanges the GitHub token for an Entra ID access token of the managed identity (client credentials with a
    federated assertion)."""
    form = urllib.parse.urlencode({
        "client_id": client_id,
        "scope": scope,
        "grant_type": "client_credentials",
        "client_assertion_type": "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
        "client_assertion": github_oidc_token(),
    }).encode("ascii")
    answer = _request("POST", f"https://login.microsoftonline.com/{urllib.parse.quote(tenant)}/oauth2/v2.0/token",
                      headers={"Content-Type": "application/x-www-form-urlencoded"}, body=form)
    return json.loads(answer)["access_token"]


def ecdsa_raw_to_der(raw: bytes) -> bytes:
    """Key Vault returns an ES256 signature as r || s (32 bytes each); openssl reads the DER SEQUENCE of two
    INTEGERs."""
    if len(raw) != 64:
        raise ValueError("an ES256 signature has 64 bytes")

    def integer(value: bytes) -> bytes:
        value = value.lstrip(b"\x00") or b"\x00"
        if value[0] & 0x80:
            value = b"\x00" + value
        return b"\x02" + bytes([len(value)]) + value

    body = integer(raw[:32]) + integer(raw[32:])
    return b"\x30" + bytes([len(body)]) + body


def p256_jwk_to_pem(jwk: dict) -> str:
    """The PEM SubjectPublicKeyInfo of a public EC P-256 JSON Web Key."""
    if jwk.get("kty") not in ("EC", "EC-HSM") or jwk.get("crv") != "P-256":
        raise ValueError("the release key must be EC P-256")
    x, y = b64url_decode(jwk["x"]), b64url_decode(jwk["y"])
    if len(x) != 32 or len(y) != 32:
        raise ValueError("a P-256 coordinate has 32 bytes")
    der = P256_SPKI_PREFIX + b"\x04" + x + y
    text = base64.b64encode(der).decode("ascii")
    lines = [text[i:i + 64] for i in range(0, len(text), 64)]
    return "-----BEGIN PUBLIC KEY-----\n" + "\n".join(lines) + "\n-----END PUBLIC KEY-----\n"


def key_vault_public_key(vault: str, key: str, token: str) -> dict:
    answer = _request("GET", f"https://{vault}.vault.azure.net/keys/{urllib.parse.quote(key)}?api-version={KEY_VAULT_API}",
                      headers={"Authorization": f"Bearer {token}"})
    return json.loads(answer)["key"]


def key_vault_sign_sha256(vault: str, key: str, digest: bytes, token: str) -> bytes:
    """Signs a SHA-256 digest with the Key Vault key (ES256); the private key never leaves the vault."""
    if len(digest) != 32:
        raise ValueError("ES256 signs a SHA-256 digest")
    body = json.dumps({"alg": "ES256", "value": b64url(digest)}).encode("ascii")
    answer = _request("POST", f"https://{vault}.vault.azure.net/keys/{urllib.parse.quote(key)}/sign?api-version={KEY_VAULT_API}",
                      headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json"}, body=body)
    return b64url_decode(json.loads(answer)["value"])


def blob_put(account: str, container: str, name: str, data: bytes, token: str) -> None:
    _request("PUT", f"https://{account}.blob.core.windows.net/{container}/{urllib.parse.quote(name)}",
             headers={"Authorization": f"Bearer {token}", "x-ms-version": STORAGE_API, "x-ms-blob-type": "BlockBlob",
                      "Content-Type": "application/octet-stream"}, body=data)
