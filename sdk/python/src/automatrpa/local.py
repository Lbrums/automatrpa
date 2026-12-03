"""The developer's side of the SDK (RF-005, DEC-25): create, validate, run and publish step types on the
developer's workstation.

- ``new`` writes the folder of a new step type: ``manifest.json``, ``main.py`` and example inputs.
- ``run`` runs a step locally the way the agent does (step contract, DEC-89), without the core (CA-005.1): the
  inputs and credentials come from files of the developer, never from the core (CA-005.3), and the step gets them
  on stdin, as on an agent.
- ``check`` compares the step's dependencies with the catalog the core exports (RF-024) and warns about each one
  outside it (CA-005.2); the core refuses them again at publication (CA-024.2).
- ``validate`` and ``publish`` call the product CLI, so there is one validator (CA-001.3) and one way to the core,
  with the developer's own login; the core publishes only in a development environment (CA-005.4). ``publish``
  sends the folder with this SDK next to the step's files, since an agent installs nothing (DEC-160).

This module opens no network connection and reads no secret from anywhere but the files it is given.
"""

from __future__ import annotations

import contextlib
import json
import os
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import threading
import uuid
from collections.abc import Mapping, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import IO, Any

PROTOCOL_VERSION = 1
CLI_ENVIRONMENT_VARIABLE = "AUTOMATRPA_CLI"
_NAME = re.compile(r"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$")


class LocalError(Exception):
    """A local operation cannot be done; the message says why."""


@dataclass
class LocalResult:
    """What a local run of a step gave: ``succeeded`` with outputs, or ``failed`` with the error's category and
    message. Logs are already masked: no credential value appears in them."""

    status: str
    outputs: dict[str, Any] = field(default_factory=dict)
    category: str | None = None
    message: str | None = None
    logs: list[str] = field(default_factory=list)
    exit_code: int | None = None


def normalize(name: str) -> str:
    """The project name as the catalog keeps it (PEP 503)."""
    return re.sub(r"[-_.]+", "-", name).lower()


def read_manifest(folder: Path) -> dict[str, Any]:
    """The manifest of a step type folder."""
    try:
        manifest = json.loads((folder / "manifest.json").read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise LocalError(f"cannot read {folder / 'manifest.json'}: {error}") from error
    if not isinstance(manifest, dict):
        raise LocalError("manifest.json is not a JSON object")
    return manifest


# -- new ---------------------------------------------------------------------------------------------------------

_MAIN = '''"""{name}: a step type written with the AutomatRPA SDK."""

from automatrpa.step import StepContext, main


def handle(ctx: StepContext) -> dict[str, object]:
    name = ctx.inputs.get("name", "world")
    ctx.log("greeting", name=name)
    return {{"greeting": f"hello, {{name}}"}}


if __name__ == "__main__":
    main(handle)
'''


def new(folder: Path, name: str, version: str = "1.0.0") -> Path:
    """Writes a new step type folder; refuses to touch an existing one."""
    if not _NAME.match(name):
        raise LocalError("a step type name is dotted lowercase words, such as acme.greet")
    if folder.exists() and any(folder.iterdir()):
        raise LocalError(f"{folder} exists and is not empty")
    folder.mkdir(parents=True, exist_ok=True)
    manifest = {
        "manifest_version": 1,
        "name": name,
        "version": version,
        "contract_version": 1,
        "runtime": {"language": "python", "version": "3.12"},
        "entry_point": {"path": "main.py"},
        "dependencies": [],
        "inputs": {"name": {"type": "string"}},
        "outputs": {"greeting": {"type": "string"}},
    }
    (folder / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    (folder / "main.py").write_text(_MAIN.format(name=name), encoding="utf-8")
    (folder / "inputs.json").write_text(json.dumps({"name": "Ana"}, indent=2) + "\n", encoding="utf-8")
    return folder


# -- check -------------------------------------------------------------------------------------------------------


def read_catalog(text: str) -> set[tuple[str, str]]:
    """The libraries of an exported catalog (``automatrpa catalog export``): one ``name==version`` per line."""
    libraries: set[tuple[str, str]] = set()
    for line in text.splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        requirement = line.split()[0]
        if "==" in requirement:
            name, version = requirement.split("==", 1)
            libraries.add((normalize(name), version))
    return libraries


def check_dependencies(manifest: Mapping[str, Any], catalog: set[tuple[str, str]]) -> list[str]:
    """The dependencies of the manifest the catalog lacks, as ``name==version`` (CA-005.2)."""
    missing: list[str] = []
    for dependency in manifest.get("dependencies") or []:
        if not isinstance(dependency, dict):
            continue
        name = normalize(str(dependency.get("name", "")))
        version = str(dependency.get("version", ""))
        if (name, version) not in catalog:
            missing.append(f"{name}=={version}")
    return missing


# -- run ---------------------------------------------------------------------------------------------------------


def _mask(text: str, values: Sequence[str]) -> str:
    for value in values:
        if value:
            text = text.replace(value, "***")
    return text


def _secret_values(credentials: Mapping[str, Any]) -> list[str]:
    values: list[str] = []
    for credential in credentials.values():
        if isinstance(credential, dict):
            values.extend(str(v) for k, v in credential.items() if k != "kind" and isinstance(v, str | int))
    return sorted(values, key=len, reverse=True)


def run(
    folder: Path,
    inputs: Mapping[str, Any] | None = None,
    credentials: Mapping[str, Any] | None = None,
    *,
    python: str | None = None,
    timeout_s: float = 600,
    heartbeat_interval_ms: int = 5000,
    work_dir: Path | None = None,
    allowed_paths: Sequence[Path] = (),
    browsers: Sequence[tuple[str, str, Path]] = (),
) -> LocalResult:
    """Runs the step of ``folder`` once, as an agent would, and returns what it reported (CA-005.1).

    The process gets the start message on stdin with a fresh marker, a temporary work directory and the given
    inputs and credentials (``work_dir`` keeps the files for a look afterwards; ``allowed_paths`` stands for the
    folders an environment allows the standard file steps, RF-014; ``browsers`` for the cataloged browsers as
    ``(name, version, folder)``, RF-013); its protocol lines are read from stdout and
    every other line is a log line. Nothing is sent to the core."""
    manifest = read_manifest(folder)
    inputs = dict(inputs or {})
    credentials = dict(credentials or {})
    entry = (manifest.get("entry_point") or {}).get("path")
    if (manifest.get("runtime") or {}).get("language") != "python" or not isinstance(entry, str):
        raise LocalError("only python step types with an entry_point path run locally")
    declared = manifest.get("inputs") or {}
    missing = [
        name
        for name, spec in declared.items()
        if isinstance(spec, dict) and spec.get("required") and name not in inputs
    ]
    if missing:
        raise LocalError("required inputs are missing: " + ", ".join(missing))
    undeclared = sorted(set(credentials) - set(manifest.get("credentials") or {}))
    if undeclared:
        raise LocalError("credentials the manifest does not declare: " + ", ".join(undeclared))
    script = (folder / entry).resolve()
    if not script.is_file() or folder.resolve() not in script.parents:
        raise LocalError(f"the entry point {entry} is not a file of the step type")

    marker = secrets.token_hex(16)
    hidden = _secret_values(credentials)
    result = LocalResult(status="failed")
    keep = contextlib.nullcontext(str(work_dir)) if work_dir is not None else None
    with keep or tempfile.TemporaryDirectory(prefix="automatrpa-local-") as work:
        if work_dir is not None:
            work_dir.mkdir(parents=True, exist_ok=True)
        start = {
            "type": "start",
            "protocol_version": PROTOCOL_VERSION,
            "marker": marker,
            "context": {
                "run_id": str(uuid.uuid4()),
                "step_run_id": str(uuid.uuid4()),
                "attempt_id": str(uuid.uuid4()),
                "attempt_number": 1,
                "step_type": manifest.get("name", ""),
                "step_version": manifest.get("version", ""),
                "work_dir": work,
                "timeout_ms": int(timeout_s * 1000),
                "heartbeat_interval_ms": heartbeat_interval_ms,
                **({"allowed_paths": [str(p) for p in allowed_paths]} if allowed_paths else {}),
                **(
                    {"browsers": [{"name": n, "version": v, "path": str(p)} for n, v, p in browsers]}
                    if browsers
                    else {}
                ),
            },
            "inputs": inputs,
            "credentials": credentials,
        }
        # The step imports this SDK as on an agent, where it travels with the step type's files; nothing secret
        # goes into the environment (RF-011): the credentials travel on stdin only.
        environment = dict(os.environ)
        sdk = str(Path(__file__).resolve().parent.parent)
        environment["PYTHONPATH"] = os.pathsep.join(p for p in (sdk, environment.get("PYTHONPATH")) if p)
        process = subprocess.Popen(  # noqa: S603 - an argument list, no shell; the entry is a file of the folder
            [python or sys.executable, str(script)],
            cwd=work,
            env=environment,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
        )
        if (
            process.stdin is None or process.stdout is None or process.stderr is None
        ):  # pragma: no cover - PIPE always gives them
            raise LocalError("the step's streams did not open")
        errors: list[str] = []
        reader = threading.Thread(target=_drain, args=(process.stderr, errors), daemon=True)
        reader.start()
        process.stdin.write(json.dumps(start) + "\n")
        process.stdin.flush()
        protocol = threading.Thread(target=_follow, args=(process.stdout, marker, hidden, result), daemon=True)
        protocol.start()
        protocol.join(timeout=timeout_s)
        process.stdin.close()
        if protocol.is_alive():
            process.kill()
            result.category, result.message = "timeout", f"the step did not report within {timeout_s} s"
        try:
            result.exit_code = process.wait(timeout=timeout_s)
        except subprocess.TimeoutExpired:
            process.kill()
            result.exit_code = process.wait()
        reader.join(timeout=5)
        result.logs.extend(_mask(line, hidden) for line in errors)
        if result.status == "failed" and result.message is None:
            result.category, result.message = "permanent", f"the step ended (exit {result.exit_code}) without a report"
    return result


def _follow(stream: IO[str], marker: str, hidden: Sequence[str], result: LocalResult) -> None:
    """Reads the step's stdout until its report: protocol lines after the marker, every other line a log."""
    for line in stream:
        line = line.rstrip("\n")
        if not line.startswith(marker + " "):
            result.logs.append(_mask(line, hidden))
            continue
        try:
            message = json.loads(line[len(marker) + 1 :])
        except ValueError:
            result.logs.append(_mask(line, hidden))
            continue
        kind = message.get("type") if isinstance(message, dict) else None
        if kind == "log":
            result.logs.append(_mask(f"[{message.get('level')}] {message.get('message')}", hidden))
        elif kind == "result":
            result.status = "succeeded"
            result.outputs = message.get("outputs") or {}
            return
        elif kind == "error":
            result.category = str(message.get("category"))
            result.message = _mask(str(message.get("message", "")), hidden)
            return


def _drain(stream: IO[str], lines: list[str]) -> None:
    lines.extend(line.rstrip("\n") for line in stream)


# -- validate and publish, through the product CLI ----------------------------------------------------------------


def cli_path(cli: str | None = None) -> str:
    """The product CLI: ``cli``, else the ``AUTOMATRPA_CLI`` variable, else ``automatrpa`` on the PATH."""
    found = cli or os.environ.get(CLI_ENVIRONMENT_VARIABLE) or shutil.which("automatrpa")
    if not found:
        raise LocalError(f"the AutomatRPA CLI was not found: pass --cli or set {CLI_ENVIRONMENT_VARIABLE}")
    return found


def call_cli(arguments: Sequence[str], cli: str | None = None) -> int:
    """Runs the product CLI with ``arguments`` (an argument list, never a shell) and returns its exit code; its
    output goes to this process's own streams."""
    command = cli_path(cli)
    prefix = ["dotnet", command] if command.endswith(".dll") else [command]
    return subprocess.call([*prefix, *arguments])  # noqa: S603 - argument list, no shell


def validate(files: Sequence[str], catalog: str | None = None, cli: str | None = None) -> int:
    """Validates flow files with the validator of publication (CA-001.3)."""
    arguments = ["validate"]
    if catalog:
        arguments += ["--catalog", catalog]
    return call_cli([*arguments, *files], cli)


def publish(
    folder: Path, environment: str | None = None, catalog_file: Path | None = None, cli: str | None = None
) -> int:
    """Publishes the step type folder through the CLI; with an exported catalog, refuses first, locally, when a
    dependency is outside it (CA-005.2)."""
    if catalog_file is not None:
        missing = check_dependencies(read_manifest(folder), read_catalog(catalog_file.read_text(encoding="utf-8")))
        if missing:
            raise LocalError("dependencies outside the catalog: " + ", ".join(missing))
    with tempfile.TemporaryDirectory(prefix="automatrpa-publish-") as staging:
        staged = carry_sdk(folder, Path(staging))
        arguments = ["step-type", "publish", str(staged)]
        if environment:
            arguments += ["--environment", environment]
        return call_cli(arguments, cli)


def _not_built(directory: str, names: list[str]) -> set[str]:
    return {name for name in names if name == "__pycache__" or name.endswith((".pyc", ".pyo"))}


def carry_sdk(folder: Path, staging: Path) -> Path:
    """A copy of the step type folder that carries this SDK as the ``automatrpa`` package next to its files, unless
    the folder has one of its own (DEC-160). An agent runs the entry file with the folder on the import path, after
    the standard library, as ``python main.py`` does here; nothing is installed on the agent."""
    staged = staging / folder.resolve().name
    shutil.copytree(folder, staged, ignore=_not_built)
    if not (staged / "automatrpa").exists():
        shutil.copytree(Path(__file__).resolve().parent, staged / "automatrpa", ignore=_not_built)
    return staged
