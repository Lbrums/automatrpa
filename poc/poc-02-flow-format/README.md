# PoC-02 — flow format and expression language (ADR-005)

> **Disposable proof-of-concept code (DEC-50, R-19).** It lives on the branch
> `poc/poc-02-flow-format`, which is never merged, and is never imported by
> product code. What is reused is the design, through ADR-005. Licensed under
> Apache-2.0 like the rest of the repository.

This prototype runs the validation plan of
[`docs/adr/ADR-005-flow-format-and-expressions.md`](../../docs/adr/ADR-005-flow-format-and-expressions.md):
restricted YAML loader, schema-guided typing, JSON Schema `flow/v1`, CEL with
platform extensions and a cost limit, one sample per construct and per
validation rule, and the Python SDK calling the CLI.

- Results and findings: [`FINDINGS.md`](FINDINGS.md)

## What is in it

| Path | Content | Requirements / decisions |
| --- | --- | --- |
| `src/Poc.Flow/Yaml.cs` | Restricted YAML loader: one UTF-8 document; no anchors, aliases, tags, merge keys or duplicate keys; size and depth limits; line and column of every node | ADR-005, CA-001.2 |
| `src/Poc.Flow/SchemaCoercer.cs` | Types each scalar by what the schema expects at that point (no YAML 1.1 implicit typing) | ADR-005 |
| `src/Poc.Flow/Schema/flow-v1.schema.json` | JSON Schema draft 2020-12 of the format | CA-001.6 |
| `src/Poc.Flow/FlowDocument.cs` | Loading, format version check, structural validation with readable messages | CA-001.2, CA-001.4 |
| `src/Poc.Flow/Expressions.cs` | CEL host: decimal, datetime with named time zones, business calendars, strings, cost limit, no clock | RF-001, RF-004, RF-022, CA-001.5, CA-002.2 |
| `src/Poc.Flow/Template.cs` | `${{ }}` marking: whole value, interpolation, `$${{` escape | ADR-005 |
| `src/Poc.Flow/FlowValidator.cs` | Semantic validation: identifiers, scopes of blocks, step-type manifests, input and expression types, credentials, block outputs, limits | RF-001, RF-002, RF-003, RF-010, RF-011, RF-028 |
| `src/Poc.FlowCli` | `flowc validate`, `flowc schema`, `flowc bench` | RF-018, ADR-005 option I |
| `sdk/python/automatrpa_poc` | SDK validation through the CLI | RF-005, CA-001.3 |
| `catalog/` | Fake step-type manifests, a published subflow, limits and a target environment | — |
| `samples/valid`, `samples/invalid`, `samples/golden` | 8 valid flows (one per construct), 36 invalid flows (one per rule, expected code in the header), CLI output the SDK must reproduce | CA-001.1, CA-001.2, CA-002.1 |
| `tests/Poc.Flow.Tests` | xUnit tests named after the acceptance criteria | CA-001.x, CA-002.2, CA-022 |

## Commands

Run on Linux (Ubuntu 24.04, .NET SDK 10.0.402, Python 3.13). Nothing here is
Windows-specific; it was **not** run on Windows Server.

```sh
cd poc/poc-02-flow-format
dotnet build
dotnet test
dotnet src/Poc.FlowCli/bin/Debug/net10.0/flowc.dll validate samples/valid/*.yaml --catalog catalog
dotnet src/Poc.FlowCli/bin/Debug/net10.0/flowc.dll validate samples/valid/*.yaml --catalog catalog --environment catalog/environment.json
AUTOMATRPA_FLOWC=$PWD/src/Poc.FlowCli/bin/Debug/net10.0/flowc.dll python3 -m unittest discover -s sdk/python -v
dotnet build -c Release && dotnet src/Poc.FlowCli/bin/Release/net10.0/flowc.dll bench catalog samples/valid/reconcile_orders.flow.yaml
dotnet src/Poc.FlowCli/bin/Release/net10.0/flowc.dll bench scaling
```

`POC_UPDATE_GOLDEN=1 dotnet test` rewrites `samples/golden/` from the in-process validator.
