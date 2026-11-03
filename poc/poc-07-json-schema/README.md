# PoC-07 — product JSON Schema validator (ADR-011)

Disposable prototype (DEC-50) for ADR-011: `Corvus.Text.Json.Validator` as the structural validator of the
flow, behind a module interface. Never merged, never referenced by product code. Results and conclusions are
in [`FINDINGS.md`](FINDINGS.md).

## Contents

| Path | What it is |
| --- | --- |
| `src/Poc.Schema` | YAML to JSON with a source map (`Yaml.cs`), the structural validator behind `IStructuralValidator` with the `oneOf` branch choice (`Structural.cs`), version check, schema-guided typing, diagnostics and the pt-BR/English message catalog (`FlowChecker.cs`) |
| `src/Poc.Schema.Cli` | `flowcheck`: validates flow files and prints JSON diagnostics; the binary published with JIT, ReadyToRun and Native AOT for the cold-start measurement |
| `src/Poc.Schema.Bench` | `bench`: vocabulary check, corpus against the goldens and the JsonSchema.Net oracle, official test suite, patterns in three engines, messages per keyword, performance |
| `corpus/` | Flow schema and samples from PoC-02 (test data), `extra/` cases with nested `oneOf`, `patterns.json` |
| `results/linux/` | Raw results |

Packages: `Corvus.Text.Json.Validator` 5.7.9 (Apache-2.0, with NodaTime, Apache-2.0) and `YamlDotNet` 18.1.0 (MIT)
in `Poc.Schema`; `JsonSchema.Net` 9.5.0 only in the bench, as the oracle (its NuGet binary carries the OSMF EULA
and is never shipped, ADR-005).

## Run (Linux)

```sh
dotnet build Poc7.slnx -c Release
git clone --depth 1 https://github.com/json-schema-org/JSON-Schema-Test-Suite /tmp/jsts && git -C /tmp/jsts log -1 --format=%H > /tmp/jsts/.commit
dotnet src/Poc.Schema.Bench/bin/Release/net10.0/bench.dll --suite /tmp/jsts --out results/raw
for m in "" "-p:PublishReadyToRun=true" "-p:PublishAot=true"; do
  dotnet publish src/Poc.Schema.Cli -c Release -r linux-x64 --self-contained $m -o /tmp/flowcheck$m
done
/tmp/flowcheck-p:PublishAot=true/flowcheck corpus/invalid/schema_unknown_key.flow.yaml
```

The regex comparison uses `node` (ECMA-262 reference) when it is on the PATH.
