# Step development guide

Status: M8 (RNF-018). The contract is the step contract v1 (DEC-89,
[`step-contract.md`](../architecture/step-contract.md); schemas `step-type/v1`, `values/v1` and
`step-protocol/v1`). The Python SDK is documented in [`sdk/python/README.md`](../../sdk/python/README.md).
Requirements: RF-004, RF-005, RF-011, RF-013, RF-014, RF-024.

## 1. What a step type is

A step type is a folder that holds:

- `manifest.json`: the name, an exact version, the runtime, the entry point (a file path, never a
  command line), the dependencies, the typed inputs and outputs, and the credentials the step needs;
- the code, for example `main.py` for the `python` runtime, or a program for the `executable` runtime.

```json
{
  "manifest_version": 1,
  "name": "example.hello",
  "version": "1.0.0",
  "description": "Greets a name and counts its letters.",
  "contract_version": 1,
  "runtime": { "language": "python", "version": "3.12" },
  "entry_point": { "path": "main.py" },
  "dependencies": [],
  "inputs": { "name": { "type": "string", "required": true } },
  "outputs": { "greeting": { "type": "string" }, "letters": { "type": "int" } }
}
```

The agent runs every attempt as an isolated process (ADR-006):

- under a slot account at Low integrity;
- in a Job Object, with memory and process limits;
- in its own attempt directory, the only place the step may write;
- behind a firewall rule that allows only the environment's destinations (RF-029).

Write the step for those limits.

## 2. Write it with the Python SDK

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

- Raise `TransientError` for a failure worth retrying and `PermanentError` for one that is not. Any other
  exception is a permanent failure.
- Inputs and secrets arrive on the standard input, never as arguments or environment variables
  (RF-011). The agent masks secret values in logs, outputs and errors. Still, never print a secret.
- Libraries come only from the homologated catalog, as dependencies in the manifest. A step never runs
  `pip install` (CA-024.3).
- For browser automation, `automatrpa.browser.open_browser` launches a catalog browser headless. On a
  failure, a screenshot is kept as evidence (RF-013).

## 3. Develop on the workstation

From `sdk/python` (RF-005):

```sh
python -m automatrpa new my-step --name acme.greet
python -m automatrpa run my-step --inputs my-step/inputs.json
python -m automatrpa check my-step --catalog catalog.json     # after: automatrpa catalog export --out catalog.json
```

`run` drives the step the way an agent does, with no core. Credentials for a local run come only from your
own JSON file.

## 4. Publish

After `automatrpa login`, and in a development environment only (CA-005.4):

```sh
python -m automatrpa publish my-step       # from sdk/python; it calls automatrpa step-type publish
automatrpa step-type list
```

- An agent installs nothing, so a step written with the SDK carries it: `python -m automatrpa publish` sends
  the folder with the SDK as the `automatrpa` package next to `main.py`, unless the folder has one of its own.
  `automatrpa step-type publish` sends the folder as it is. On the agent, the entry file's folder is on the
  import path after the standard library, as with `python main.py`, so a step also imports its own modules
  (DEC-160).
- A new name creates the step type, and a known name adds a version. A published version never changes.
- The core refuses a dependency that is not in the catalog (CA-024.2).
- An administrator adds libraries, interpreters and browsers to the catalog with the `automatrpa catalog`
  commands, on the core's server. See the [operation guide](operation.md).

## 5. Files and text encodings

The standard file steps and the SDK's `automatrpa.files` module read and write text in these encodings,
by name (RNF-008, DEC-130):

- `utf-8`, which reads a file with or without a BOM and writes none;
- `utf-8-bom`;
- `iso-8859-1`;
- `windows-1252`;
- `ascii`.

A byte the encoding cannot read is a permanent error, never a silent replacement, and so is a character
it cannot write. A relative path is inside the attempt directory. An absolute path must be inside one of
the folders the environment allows (CA-014.4).

## 6. Without the SDK

Any program can be a step if it follows `step-protocol/v1`:

- one JSON message per line on stdout, each prefixed by the marker of the attempt;
- the first line on stdin carries that marker;
- the other stdout lines are logs;
- stdin closing means stop now.

`tests/AutomatRpa.Agent.Tests/StepConformanceTests.cs` runs such a step under the real agent (CA-004.2).
