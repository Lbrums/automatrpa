"""``python -m automatrpa``: the developer's commands of the SDK (RF-005).

    python -m automatrpa new <folder> --name <step.type>
    python -m automatrpa run <folder> [--inputs <file.json>] [--credentials <file.json>]
    python -m automatrpa check <folder> --catalog <exported catalog>
    python -m automatrpa validate [--catalog <folder of manifests>] <file.flow.yaml>...
    python -m automatrpa publish <folder> [--environment <name>] [--catalog <exported catalog>]

Exit codes: 0 done, 1 refused or failed, 64 usage, 66 unreadable input; ``validate`` and ``publish`` return the
CLI's own code.
"""

from __future__ import annotations

import argparse
import json
import sys
from collections.abc import Sequence
from pathlib import Path
from typing import Any

from automatrpa import local

EXIT_OK = 0
EXIT_FAILED = 1
EXIT_USAGE = 64
EXIT_NO_INPUT = 66


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="python -m automatrpa", description="AutomatRPA SDK: local development (RF-005)"
    )
    parser.add_argument("--cli", help="the AutomatRPA CLI (default: AUTOMATRPA_CLI, then automatrpa on the PATH)")
    commands = parser.add_subparsers(dest="command", required=True)
    new = commands.add_parser("new", help="create the folder of a new step type")
    new.add_argument("folder", type=Path)
    new.add_argument("--name", required=True)
    run = commands.add_parser("run", help="run a step locally, without the core")
    run.add_argument("folder", type=Path)
    run.add_argument("--inputs", type=Path)
    run.add_argument("--credentials", type=Path, help="a JSON file of the developer's own test credentials")
    check = commands.add_parser("check", help="compare the dependencies with the exported catalog")
    check.add_argument("folder", type=Path)
    check.add_argument("--catalog", type=Path, required=True)
    validate = commands.add_parser("validate", help="validate flow files with the validator of publication")
    validate.add_argument("--catalog")
    validate.add_argument("files", nargs="+")
    publish = commands.add_parser("publish", help="publish the step type in a development environment")
    publish.add_argument("folder", type=Path)
    publish.add_argument("--environment")
    publish.add_argument("--catalog", type=Path)
    return parser


def _json_file(path: Path | None) -> dict[str, Any]:
    if path is None:
        return {}
    value = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(value, dict):
        raise ValueError(f"{path} is not a JSON object")
    return value


def main(arguments: Sequence[str] | None = None) -> int:
    """Runs one command and returns its exit code."""
    try:
        options = _parser().parse_args(arguments)
    except SystemExit as stop:
        return EXIT_OK if stop.code == 0 else EXIT_USAGE
    try:
        if options.command == "new":
            folder = local.new(options.folder, options.name)
            print(
                f"created {folder}: run it with 'python -m automatrpa run {folder} --inputs {folder / 'inputs.json'}'"
            )
            return EXIT_OK
        if options.command == "run":
            result = local.run(options.folder, _json_file(options.inputs), _json_file(options.credentials))
            for line in result.logs:
                print(line, file=sys.stderr)
            if result.status == "succeeded":
                print(json.dumps(result.outputs, ensure_ascii=False))
                return EXIT_OK
            print(f"failed ({result.category}): {result.message}", file=sys.stderr)
            return EXIT_FAILED
        if options.command == "check":
            catalog = local.read_catalog(options.catalog.read_text(encoding="utf-8"))
            missing = local.check_dependencies(local.read_manifest(options.folder), catalog)
            for item in missing:
                print(f"warning: {item} is not in the catalog; the core refuses it at publication", file=sys.stderr)
            if not missing:
                print("every dependency is in the catalog")
            return EXIT_FAILED if missing else EXIT_OK
        if options.command == "validate":
            return local.validate(options.files, options.catalog, options.cli)
        return local.publish(options.folder, options.environment, options.catalog, options.cli)
    except local.LocalError as error:
        print(f"error: {error}", file=sys.stderr)
        return EXIT_FAILED
    except (OSError, ValueError) as error:
        print(f"error: {error}", file=sys.stderr)
        return EXIT_NO_INPUT


if __name__ == "__main__":
    sys.exit(main())
