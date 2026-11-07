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

Named time zones need the IANA database: Windows has none, so `zoneinfo` reads it from the `tzdata` package.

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
