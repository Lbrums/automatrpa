# AutomatRPA step SDK for Python

The step side of the step contract (RF-004, DEC-13, DEC-89; [`docs/architecture/step-contract.md`](../../docs/architecture/step-contract.md)).
Standard library only: a step's own libraries come from the homologated catalog (DEC-23).

```python
from decimal import Decimal

from automatrpa.step import StepContext, TransientError, main


def handle(ctx: StepContext) -> dict[str, object]:
    ctx.log("calling the service", attempt=ctx.attempt_number)
    token = ctx.credentials["api"]["token"]  # declared in the manifest; never log it
    ...
    return {"total": Decimal("10.50")}


if __name__ == "__main__":
    main(handle)
```

- `main` reads `start` from stdin, answers `hello` and sends heartbeats on its own while the handler runs.
- The returned mapping becomes `result`, in the typed value encoding (`automatrpa.values`): `Decimal` as text, aware `datetime` in RFC 3339 (with the IANA zone of a `ZoneInfo`), `int` within 64 bits. A `float` has no contract type.
- `TransientError` and `PermanentError` keep their category; any other exception is a permanent failure (RF-003).
- `ctx.cancelled`, `ctx.wait_cancelled()` and `ctx.raise_if_cancelled()` follow `cancel`; stdin closing ends the process at once.
- `ctx.table()` writes a table output as JSON lines and `ctx.artifact()` / `ctx.keep()` name files in the attempt directory, the only place a step may write.
- `print` goes to the attempt's log as plain lines.
- Files kept with `ctx.keep()` before an error travel with it as the failed attempt's evidence (CA-013.3).
- `automatrpa.browser.open_browser(ctx, name, session=None, trace=False)` launches a browser of the homologated catalog that the manifest names as a dependency of kind `browser`, headless and with a context of its own for the attempt (CA-013.2); a failure keeps `failure.png` (and `trace.zip` when asked); `fill_secret()` stops the trace before typing a secret; `session` names a vault `generic` secret holding a saved browser state (CA-013.5, DEC-131). Playwright comes from the catalog as a library of the step type.
- `automatrpa.sql` holds what the standard SQL steps share (DEC-133): `parameters()` checks the `:name` values, `pyformat()` rewrites `:name` as `%(name)s` for a driver of that paramstyle without touching quoted text or comments, and `cell()` gives database values in the contract encoding. The drivers come from the catalog.

Named time zones need the IANA database: Windows has none, so `zoneinfo` reads it from the `tzdata` package.

## Local development (RF-005)

`python -m automatrpa` creates, runs, checks and publishes step types on the developer's workstation. The official
example runs without the core (CA-005.1), from this folder:

```sh
python -m automatrpa run examples/hello --inputs examples/hello/inputs.json
```

- `new <folder> --name acme.greet` writes `manifest.json`, `main.py` and `inputs.json` for a new step type.
- `run <folder> [--inputs <file>] [--credentials <file>]` runs the step as an agent would: the start message on
  stdin with a fresh marker and a temporary work directory, protocol lines read from stdout, the other lines
  shown as logs. Credentials come only from the developer's own JSON file (`{"api": {"kind": "token", "token":
  "..."}}`), travel on stdin and are masked in the logs; the SDK never reads a secret from the core (CA-005.3).
- `check <folder> --catalog <file>` warns about each dependency outside the catalog the core exports
  (`automatrpa catalog export --out <file>`, CA-005.2); the core refuses them again at publication (CA-024.2).
- `validate [--catalog <folder>] <file.flow.yaml>...` and `publish <folder> [--environment <name>]
  [--catalog <file>]` call the product CLI (`--cli`, the `AUTOMATRPA_CLI` variable, or `automatrpa` on the
  PATH), after `automatrpa login`: one validator for local work and publication (CA-001.3), and publication only
  in a development environment (CA-005.4).

## Checks

From this folder, in a virtual environment with the pinned tools:

```sh
python -m pip install --require-hashes --no-deps -r requirements-dev.txt
python ../../eng/python_license_check.py requirements-dev.txt
ruff format --check && ruff check
mypy
coverage run --source=src -m pytest && coverage report --show-missing --fail-under=70
```

The conformance suite runs a step written with this SDK under the real agent:
`tests/AutomatRpa.Agent.Tests/StepConformanceTests.cs` (CA-004.1), next to a step without any SDK (CA-004.2).
To change a tool version, edit `requirements-dev.in` and run the `uv pip compile` command written in it.
