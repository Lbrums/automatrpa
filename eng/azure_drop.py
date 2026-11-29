#!/usr/bin/env python3
"""Uploads files for the Windows validation on Azure VMs (RNF-001, DEC-154) to a private blob container, from a
GitHub Actions job with id-token: write. The storage account takes Entra ID tokens only (no shared key), and the
job's managed identity is trusted through OpenID Connect, so no secret is stored anywhere. The VMs read the files
with their own managed identities.

  azure_drop.py --account <storage account> --container <name> --prefix <path> --tenant <id> --client-id <id> FILE...
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import azure_oidc  # noqa: E402


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n", 1)[0])
    parser.add_argument("--account", required=True)
    parser.add_argument("--container", required=True)
    parser.add_argument("--prefix", required=True)
    parser.add_argument("--tenant", required=True)
    parser.add_argument("--client-id", required=True)
    parser.add_argument("files", nargs="+", type=Path)
    args = parser.parse_args(argv)
    token = azure_oidc.access_token(args.tenant, args.client_id, azure_oidc.STORAGE_SCOPE)
    for file in args.files:
        name = f"{args.prefix.strip('/')}/{file.name}"
        azure_oidc.blob_put(args.account, args.container, name, file.read_bytes(), token)
        print(f"uploaded {name} ({file.stat().st_size} bytes)")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
