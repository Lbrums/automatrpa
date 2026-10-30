"""PoC-02 Python SDK surface for flow validation (ADR-005, option I).

The SDK does not reimplement the validator: it calls the CLI, which runs the same C# library
as the core. Local validation therefore gives the same result as publication (CA-001.3).
Disposable proof-of-concept code (DEC-50).
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
from dataclasses import dataclass
from pathlib import Path

__all__ = ["Diagnostic", "validate", "ValidationToolError"]


@dataclass(frozen=True)
class Diagnostic:
    code: str
    message: str
    file: str
    line: int
    column: int
    path: str

    def __str__(self) -> str:
        where = f" (at {self.path})" if self.path else ""
        return f"{self.file}:{self.line}:{self.column}: {self.code} {self.message}{where}"


class ValidationToolError(RuntimeError):
    """The CLI could not run (not installed, usage error)."""


def _cli() -> list[str]:
    explicit = os.environ.get("AUTOMATRPA_FLOWC")
    if explicit:
        return ["dotnet", explicit] if explicit.endswith(".dll") else [explicit]
    found = shutil.which("flowc")
    if found:
        return [found]
    raise ValidationToolError("flowc not found: install the AutomatRPA CLI or set AUTOMATRPA_FLOWC")


def validate(paths: list[str | Path], catalog: str | Path, environment: str | Path | None = None) -> list[Diagnostic]:
    """Validates flow files. Returns an empty list when every file is valid."""
    args = [*_cli(), "validate", *map(str, paths), "--catalog", str(catalog), "--json"]
    if environment is not None:
        args += ["--environment", str(environment)]
    proc = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", check=False)
    if proc.returncode not in (0, 1):
        raise ValidationToolError(proc.stderr.strip() or f"flowc exited with {proc.returncode}")
    return [Diagnostic(**d) for d in json.loads(proc.stdout)]
