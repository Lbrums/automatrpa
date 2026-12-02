"""Tests of the Key Vault signature formats of eng/azure_oidc.py (RNF-012, DEC-150): a raw ES256 signature becomes
the DER that openssl verifies, and a P-256 JWK becomes the PEM public key. Run: python3 eng/test_release_signing.py"""

from __future__ import annotations

import base64
import io
import shutil
import subprocess
import sys
import tempfile
import unittest
import urllib.error
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import azure_oidc  # noqa: E402


def _der_integer(data: bytes, at: int) -> tuple[int, int]:
    assert data[at] == 0x02
    length = data[at + 1]
    return int.from_bytes(data[at + 2:at + 2 + length], "big"), at + 2 + length


class Refusals(unittest.TestCase):
    """A refused token exchange or Key Vault call names its error code, so a workflow log says why (DEC-153)."""

    @staticmethod
    def _refusal(body: bytes) -> "urllib.error.HTTPError":
        return urllib.error.HTTPError("https://login.example/token", 401, "Unauthorized", None, io.BytesIO(body))  # type: ignore[arg-type]

    def test_entra_code_and_first_line_of_the_description(self) -> None:
        refused = self._refusal(b'{"error": "invalid_client", "error_description": "AADSTS700213: No matching federated identity record.\\r\\nTrace ID: x"}')
        self.assertEqual(azure_oidc._reason(refused), "invalid_client: AADSTS700213: No matching federated identity record.")

    def test_azure_error_object(self) -> None:
        refused = self._refusal(b'{"error": {"code": "Forbidden", "message": "no keys/get permission"}}')
        self.assertEqual(azure_oidc._reason(refused), "Forbidden: no keys/get permission")

    def test_body_that_is_not_json(self) -> None:
        self.assertEqual(azure_oidc._reason(self._refusal(b"<html>")), "no JSON error body")


class SignatureFormats(unittest.TestCase):
    def test_raw_signature_becomes_minimal_der(self) -> None:
        r = bytes([0x80]) + bytes(31)  # high bit set: needs a leading zero
        s = bytes(31) + b"\x01"  # leading zeros: trimmed
        der = azure_oidc.ecdsa_raw_to_der(r + s)
        self.assertEqual(der[0], 0x30)
        self.assertEqual(der[1], len(der) - 2)
        first, at = _der_integer(der, 2)
        second, end = _der_integer(der, at)
        self.assertEqual(first, int.from_bytes(r, "big"))
        self.assertEqual(second, 1)
        self.assertEqual(end, len(der))
        self.assertEqual(der[2:5], b"\x02\x21\x00")

    def test_wrong_lengths_are_refused(self) -> None:
        with self.assertRaises(ValueError):
            azure_oidc.ecdsa_raw_to_der(bytes(63))
        with self.assertRaises(ValueError):
            azure_oidc.p256_jwk_to_pem({"kty": "EC", "crv": "P-384", "x": "", "y": ""})

    @unittest.skipUnless(shutil.which("openssl"), "openssl is not on the PATH")
    def test_a_key_vault_style_signature_verifies_with_openssl(self) -> None:
        openssl = shutil.which("openssl")
        with tempfile.TemporaryDirectory() as folder:
            work = Path(folder)
            key = work / "k.pem"
            subprocess.run([openssl, "ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", str(key)], check=True)
            text = subprocess.run([openssl, "ec", "-in", str(key), "-text", "-noout"], check=True, capture_output=True, text=True).stdout
            pub_hex = "".join(text.split("pub:")[1].split("ASN1")[0].split()).replace(":", "")
            point = bytes.fromhex(pub_hex)
            jwk = {"kty": "EC", "crv": "P-256", "x": azure_oidc.b64url(point[1:33]), "y": azure_oidc.b64url(point[33:])}
            pem = work / "pub.pem"
            pem.write_text(azure_oidc.p256_jwk_to_pem(jwk), encoding="ascii")
            message = work / "SHA256SUMS"
            message.write_bytes(b"abc  file\n")
            der_sig = subprocess.run([openssl, "dgst", "-sha256", "-sign", str(key), str(message)], check=True, capture_output=True).stdout
            # Turn openssl's DER into Key Vault's raw r || s, then back through the code under test.
            r, at = _der_integer(der_sig, 2)
            s, _ = _der_integer(der_sig, at)
            raw = r.to_bytes(32, "big") + s.to_bytes(32, "big")
            signature = work / "SHA256SUMS.sig"
            signature.write_bytes(azure_oidc.ecdsa_raw_to_der(raw))
            checked = subprocess.run([openssl, "dgst", "-sha256", "-verify", str(pem), "-signature", str(signature), str(message)],
                                     capture_output=True, text=True)
            self.assertEqual(checked.returncode, 0, checked.stdout + checked.stderr)
            self.assertTrue(base64.b64decode("".join(pem.read_text().splitlines()[1:-1])).startswith(azure_oidc.P256_SPKI_PREFIX))


if __name__ == "__main__":
    unittest.main()
