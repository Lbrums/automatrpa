# PoC-02 — Findings

> Status: **done (2026-10-30)**, Linux only (Ubuntu 24.04, 4 logical CPUs,
> .NET 10.0.13 runtime, SDK 10.0.402, Python 3.13.16). The code is
> platform-neutral .NET and NodaTime carries its own time zone database, but
> nothing was run on Windows Server. Disposable PoC (DEC-50).

## 1. Verdict on the validation plan of ADR-005

| # | Item of the plan | Result |
| --- | --- | --- |
| 1 | Restricted YAML loader: each forbidden feature rejected with line, column and path; schema-guided typing | **Confirmed.** Anchors, aliases, explicit tags, merge keys, duplicate keys, several documents, invalid UTF-8, size and depth are rejected (Y001 to Y009). `description: no` stays text and `retry.max: no` is reported as "should be integer". |
| 2 | CEL in .NET with `decimal`, `datetime` with time zone and `calendar`; type checking with the RF-004 types; effective cost limit; p99 below 1 ms | **Confirmed with workarounds** (F-1 to F-10). Decimal arithmetic is exact, time zones and calendars work, field names and types are checked before execution, the cost limit stops nested macros in under 1 s without affecting other expressions. p99 is 2.6 to 12 µs for scalar expressions and 630 to 750 µs for a `filter`/`map` over 200 objects. |
| 3 | One flow per construct and one invalid flow per validation rule | **Done.** 8 valid flows cover sequence, condition with `otherwise`, parallel with join, loop, try/catch with recovery, stop, subflow, final action, state, retries and the run retry. 36 invalid flows, one per rule, each reports exactly its expected code with file, line, column and path. |
| 4 | CLI called from the Python SDK gives the same diagnostics as the core | **Confirmed** for all 44 samples (CA-001.3). |

Tests: `dotnet test` 64/64; Python `unittest` 2/2 (the second one checks 36 files).

## 2. Cel.NET 2.3.1 (`rayokota/cel.net`, commit `9aea369`)

| ID | Finding | Effect | Handling in the PoC | For the product |
| --- | --- | --- | --- | --- |
| F-1 | The planner resolves a function implementation by overload id only when the id is empty (`if (overloadId.Length == 0)`): the condition is inverted, so every call falls back to the function name | Two implementations cannot share a function name; registering an existing name (`matches`) throws | One implementation per name that checks argument types itself | Report upstream; keep the workaround behind the module interface |
| F-2 | `EstimateCost` overflows for comprehensions (min 1, max `long.MinValue`) | The static cost estimate is unusable | Cost counted at run time by a decorator | Runtime counter is the limit mechanism (CA-001.5) |
| F-3 | `filter()` returns `list(dyn)`; `map()` keeps the element type | Types after a `filter` are checked at run time only | — | Accept; outputs are still checked against manifests at run time (CA-004.6) |
| F-4 | An error inside attribute evaluation is formatted with a bad format string and surfaces as `FormatException: Input string was not in a correct format` | Misleading error message for runtime failures in field access | Values passed as dictionaries the adapter understands | Report upstream; wrap runtime errors with the step and expression |
| F-5 | A custom decorator cannot wrap attribute or constant nodes: the planner then throws "invalid attribute decoration" | The cost counter counts calls, operators and macro steps, not plain field reads | Decorate only other nodes | Enough for the limit: every loop iteration evaluates at least one call |
| F-6 | A type with operators needs its own `IType` (the `TypeT` constructor with traits is internal) and the trait interfaces (`IAdder`, `IComparer`, ...) | `decimal` takes about 60 lines | `DecimalValue` and `DecimalTypeValue` | Same approach |
| F-7 | `loop` is a CEL reserved word | `loop.index` from the ADR example cannot compile | Iteration context renamed `iteration.index`; every CEL reserved word is refused as `foreach.as` | ADR-005 updated |
| F-8 | The ANTLR parser prints syntax errors to standard error (`line 1:26 mismatched input ...`) besides returning them | Noise in CLI output and service logs | — | Remove the console listener (upstream change or fork) |
| F-9 | `getDayOfWeek()` returns 7 for Sunday; the CEL specification says 0 | Conformance deviation | Test documents the actual value | Run the CEL conformance suite in CI and fix or document each deviation |
| F-10 | Field access on CEL message types is 5 to 25 times slower than on maps (16 µs per object for a decimal field) | A `filter` over 200 typed rows took 2.4 ms (p50) | Check against typed structures, run against maps (two compilations per expression) | Same; lists of thousands of rows belong in tables and steps, not expressions (RF-010) |
| F-11 | `matches()` uses `RegexOptions.NonBacktracking` on .NET 7 and later | ReDoS mitigated: `^(a+)+$` on 5,000 characters returns in milliseconds | No override needed | Keep the test |
| F-12 | Package dependencies: Antlr4.Runtime.Standard (BSD-3-Clause), Apache.Avro, Grpc.Core.Api, NodaTime (Apache-2.0), Google.Protobuf (BSD-3-Clause), Newtonsoft.Json (MIT) | Licenses compatible with Apache-2.0 (RNF-012); Avro and Grpc.Core.Api are unused weight | — | Consider a trimmed fork if the supply-chain review asks for it |

None of these reopens the decision: the two conditions in ADR-005 ("extension
types" and "cost limit") are met.

## 3. Format and validation

| ID | Finding | Handling |
| --- | --- | --- |
| F-13 | A plain YAML scalar cannot contain `": "` or `" #"`, so an expression such as `${{ a + " falhou: " + b }}` breaks the file | Quote the value or use a block scalar (`>-`). Documentation and the IDE formatter must do it; the validator reports a YAML syntax error with the position |
| F-14 | JSON Schema reports every failed `oneOf` branch ("All values fail against the false schema") | The coercer records which branch fits each node and the validator evaluates that branch alone; unknown keys and format patterns get specific messages. The product needs its own messages for every schema rule |
| F-15 | Literal outputs (`source: primary`) are useful in block outputs | Allowed: text without `${{ }}` is a string output |
| F-16 | Static validation covers: unique identifiers (V001), step type and version (V002), inputs (V003), types of literals and expressions (V004), credential slots (V005), vault names at publication only (V006), expression errors (V007), references to steps not visible at that point (V008), block outputs (V009), installation limits (V010), unpublished subflow (V011), reserved names (V012), `otherwise` position (V013), parameter and state defaults (V016) | Cycles are impossible by construction (CA-002.6) |
| F-18 | **License:** JsonSchema.Net 9.5.0, Json.More.Net and JsonPointer.Net publish their source under MIT, but their NuGet packages declare `OSMFEULA.txt`, an "Open Source Maintenance Fee" agreement for the binary release: users with revenue of US$10,000 or more a year that use it in revenue-generating activities owe a monthly fee; self-compiled binaries are not covered | Acceptable for a disposable PoC. Not acceptable as is for the product, whose adopters are companies (RNF-012): use a JSON Schema validator whose binaries are under a plain OSI license, build json-everything from source, or validate the structure in the platform's own code and publish the JSON Schema only for editors |
| F-17 | `finally` cannot see step outputs (any step may not have run); it sees `run`, now with `run.status` | Recorded in ADR-005 |

## 4. Performance

Linux, 4 logical CPUs, Release build, single thread, after warm-up
(`flowc bench`). Not measured on the reference server.

| Expression | eval p50 µs | eval p99 µs |
| --- | ---: | ---: |
| `params.customer` | 0.4 | 5.0 |
| `params.alert_threshold > decimal('500.00')` | 0.6 | 5.8 |
| `'Pedido ' + params.customer + ' em ' + run.id` | 1.1 | 2.6 |
| `calendar.is_business_day(...) && run.started_at.getHours('America/Sao_Paulo') < 18` | 5.2 | 12.1 |
| `rows.filter(r, r.amount > params.alert_threshold).size()` (200 rows) | 180.9 | 630.3 |
| `rows.filter(...).map(r, r.order_id)` (200 rows) | 214.9 | 750.6 |

Rare maximums of 3 to 7 ms are garbage collections. List macros cost about
1 to 2.5 µs per element and grow slightly faster than linearly (1,600 rows:
3 to 4 ms).

| Validation | Time |
| --- | --- |
| Example flow of ADR-005 (2.5 KB, 13 expressions), in process | first 350 to 530 ms (JIT and schema compilation), then p50 32 to 41 ms |
| CLI, one file, one call | 0.8 s (process start and JIT) |
| CLI, 44 files, one call | 1.4 s |

Consequences: the IDE validates through the API in the running core (warm);
the SDK passes all files of a project in one call; ReadyToRun or Native AOT for
the CLI is worth evaluating when it is built (Cel.NET and ANTLR AOT
compatibility unknown).
