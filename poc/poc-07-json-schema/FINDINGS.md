# PoC-07 findings: product JSON Schema validator (ADR-011)

PoC-07 is a disposable prototype (DEC-50) for the ADR-011 proposal. It tests `Corvus.Text.Json.Validator` 5.7.9 as the structural validator, behind a module interface. It reuses the flow schema and the 44 samples of PoC-02 as test data, not its code.

- **Where it ran:** Linux only, on 03/11/2026, in a sandbox with 4 vCPU (Ubuntu 24.04.5) and .NET 10.0.13.
- **Windows:** the code is plain .NET with nothing specific to Windows. A ReadyToRun build for Windows (win-x64) was published from Linux but **not executed on Windows Server**.
- **Results:** the raw results are in `results/linux/`.

## Summary by validation item

| Item | Result | Where |
| --- | --- | --- |
| 1. Same result on the PoC-02 corpus | **Pass**: 45/45, see the breakdown below this table | `results/linux/corpus.json` |
| 2. Validating a `oneOf` node against the chosen branch only | **Pass**: covered by the nested `oneOf` cases (`choose`/`otherwise`, `try`/`catch`, a node of no known kind); F-2 | corpus, `extra_*` |
| 3. Official test suite, draft 2020-12, restricted to the vocabulary | **Pass: 478/478.** The whole draft 2020-12 directory gives 1222/1241; all 19 failures are `format`, which is outside the vocabulary (F-4) | `results/linux/suite.json` |
| 4. `pattern` values in the ECMA-262 and .NET dialects | **Corvus = ECMA-262 on 47/47 samples.** .NET differs on 7, every one a text that ends in `\n` (F-3) | `results/linux/regex.json` |
| 5. Each keyword gives what the platform's message needs | **Pass: 17/17** keywords give the keyword and the instance pointer; no library text is used (F-5) | `results/linux/messages.json` |
| 6. Performance | Structural check **p50 0.18 ms, p99 1.2 ms** warm (target: under 5 ms). CLI cold start: **11 ms Native AOT**, 181 ms ReadyToRun, 302 ms JIT (F-6) | `results/linux/perf.json`, `coldstart.json` |
| 7. Publishing the CLI | **Pass**: ReadyToRun, Native AOT and trimmed builds on linux-x64, and ReadyToRun on win-x64, with **no trimming or AOT warning**. Native AOT for Windows cannot be cross-compiled from Linux (an SDK limit) and was not tried on Windows | `results/linux/publish.json` |
| 8. Dependencies | **Pass**: on .NET 10, one transitive package, NodaTime (Apache-2.0); content hashes are in the lock file; no extra agreement. Two findings, F-7 and F-8 | `results/linux/dependencies.json` |

**Item 1 in detail.** The 45 cases are:
- **8 valid flows** from PoC-02: all pass.
- **3 structural (S002) cases** from PoC-02: code, line, column and path equal to the PoC-02 golden files.
- **1 version case (S001)** from PoC-02: the version check runs before the schema.
- **26 semantic cases** from PoC-02: none raises a structural error, as expected, since those errors belong to the semantic validator.
- **7 new cases with nested `oneOf`:** their expected positions were written by hand.

The YAML-loader cases of PoC-02 (`yaml_*`) are refused before the schema, so they were not included. In all 45 cases, the JsonSchema.Net 9.5.0 oracle agrees with Corvus on whether the document is structurally valid. The oracle was used in the bench only and is never shipped.

The ADR-011 decision stands. None of the reopening conditions occurred.

## Findings

### F-1 A failed `oneOf` hides the cause, as PoC-02 found

At the `Detailed` level, Corvus reports a failed `oneOf` as "the instance matched no schema", with no detail from inside the branches. This is the same behavior as JsonSchema.Net (PoC-02 F-14). The prototype chooses the branch the document means and validates the node against that branch alone. The branch is compiled as its own document, with the root's `$defs`, as ADR-011 decision 6 says.

Corvus cannot compile a fragment URI of a schema it has already loaded (`…/v1.json#/$defs/step` fails with "unable to resolve the schema document"). The branch therefore has to be compiled as a new document. The compiled branches are cached.

### F-2 The branch is chosen from the schema itself, with no list kept by hand

The rule needs no table maintained by hand:

1. If the type of the node selects exactly one branch, that branch is chosen. For example, `otherwise` and `catch` accept either a list (`sequence`) or an object (`branchBody`).
2. Otherwise, the branch is the only one whose distinguishing `required` members are present: those not required by every branch. Among the 7 node kinds, `id` is common to all, so `uses`, `choose`, `parallel` and the others decide.
3. If neither rule picks a branch, the `oneOf` failure itself is reported, with the list of kinds. For example: "não é possível saber o tipo deste nó; use uma destas chaves: uses, choose, parallel, foreach, try, stop, flow".

Rule 2 finds the intended branch even when `id` is missing, so the error says "missing id" instead of "unknown node". `$ref` branches are followed locally. The rule works for any schema in the restricted vocabulary.

### F-3 .NET's `$` accepts a final newline; ECMA-262's does not

For every pattern in the flow schema, a text ending in `\n` (`fetch\n`, `5m\n`, `http.request@1.0.0\n`) is accepted by .NET and refused by ECMA-262. .NET still accepts it with `RegexOptions.ECMAScript`. Corvus answers as ECMA-262 does on all 47 samples, with Node's `RegExp` (`u` flag) as the reference. Digits in other scripts (`٥m`, `v١`) are refused by all three because the patterns use `[0-9]`.

**Consequence for ADR-011 decision 3.** Keeping the patterns in the common subset is not enough on its own. The product must never re-check a schema `pattern` with .NET's `Regex`: the check goes through the validator. If .NET code needs the same rule, it uses `\z` or checks the trailing newline itself. A CI test must keep a sample ending in `\n` for each pattern.

### F-4 Corvus asserts `format` by default

In the official suite, the only failures are the 19 tests in `format.json` saying "invalid X string is only an annotation by default". Draft 2020-12 treats `format` as an annotation, and Corvus validates it. `format` is outside the vocabulary of ADR-011, so this changes nothing for the platform's schemas. It is one more reason for the vocabulary check: a schema that used `format` would be validated differently by Corvus and by editors. The behavior is configurable through `Options.AlwaysAssertFormat`.

The 57 tests that need a remote server (`http://localhost:1234`) were skipped. Their keywords are inside the vocabulary (`$ref`), but remote resolution is off in the product and in the PoC. Suite commit: `ed0ebd31d0a83fd79e99a32aa0c884b966ada057`.

### F-5 Results carry codes and locations; messages come from the platform

Each failing result gives:
- the **schema location** (for example `/$defs/duration/pattern`), whose last segment is the keyword;
- the **document location**, a JSON pointer.

The platform builds its messages from those two and from the schema and instance values. The catalog in the PoC has pt-BR and English. The library's own message text is never read for the user. Behaviors to know:

- `required` points at the **missing member** (`/b`), not at the object. The position shown is the object's, and the missing key goes into the message.
- `additionalProperties: false` points at the **refused property**. The message names the key, and the position is the property's value, as in PoC-02.
- A failure inside `propertyNames` also reports the inner keyword (`pattern`) at the same pointer. The prototype keeps only `propertyNames`.
- Wrapper results ("expected to match the subschema") of `$ref`, `properties` and `items` are dropped. Only the keywords of the vocabulary count.
- Pattern hints come from the definition holding the pattern (`$defs/duration`, `$defs/identifier`) or from the property (`uses`, `flow`). They do not come from the property's name alone, which PoC-02 used.

### F-6 Performance

Measured in process on Linux (4 vCPU), with `reconcile_orders.flow.yaml` (2.5 KB, the largest valid sample).

| What | Corvus | JsonSchema.Net 9.5.0 (oracle) |
| --- | --- | --- |
| Compiling the schema, first time in the process | 139 ms | not measured separately |
| First complete check (YAML, typing, structure) | 100 ms | 106 ms (structure only) |
| Structural check, warm, p50 / p99 | **0.18 / 1.2 ms** | 0.53 / 2.5 ms |
| Complete check of a valid file, warm, p50 / p99 | 0.99 / 2.6 ms | not measured |
| Complete check of an invalid file (branch revalidation), p50 / p99 | 0.13 / 0.48 ms | not measured |

The complete check of a file includes reading the YAML and the schema-guided typing.

CLI start to exit, median of 15 runs, one file and 42 files:

| Publish mode | 1 file | 42 files | Size |
| --- | --- | --- | --- |
| JIT, self-contained | 302 ms | 351 ms | 81 MB |
| ReadyToRun | 181 ms | 207 ms | 85 MB |
| **Native AOT** | **11 ms** | **15 ms** | **23 MB** |
| Trimmed, no ReadyToRun | 607 ms | 685 ms | 28 MB |

- The structural part is far below the 5 ms target.
- For the CLI, Native AOT removes the start-up cost that PoC-02 measured: 0.8 s per call, including the JIT.
- These numbers cover the structural validator only. Cel.NET, the semantic validator and the expression checks are not in this prototype. Their AOT compatibility is still unknown (ADR-005), so the CLI's final publishing mode depends on Cel.NET, not on this library.
- Trimming without ReadyToRun is slower to start than JIT here, because the framework loses its precompiled code. It is not a useful mode for the CLI.

### F-7 The package changes the consumer's build

`Corvus.Text.Json` brings more than a library:

- **A Roslyn analyzer** (`analyzers/dotnet/cs`). Its rule CTJ001 warns on every `Utf8JsonWriter.WriteString("name", …)` in the consuming project, asking for `"name"u8`. It is style only, and the PoC turns it off with `NoWarn`.
- **A `buildTransitive` targets file** that hands a static optimisation profile (`.mibc`) to the AOT compiler. It applies when `PublishAot` is set, and it can be turned off with `CorvusTextJsonUseProfile=false`.

Neither one is a risk, but the product's build must know about both. Its CI treats warnings as errors, so CTJ001 needs a conscious decision: follow the rule or suppress it.

### F-8 The Unicode Character Database notice must be shipped

`Corvus.Text.Json` compiles tables derived from the Unicode Character Database 17.0.0 into its assembly, for the ECMA-262 regular expressions. That data is under the Unicode License V3 (SPDX `Unicode-3.0`), which is permissive and compatible with Apache-2.0. It requires the copyright and permission notice to appear with copies or in the documentation. The package's `THIRD-PARTY-NOTICES.txt` holds it, and the product's third-party notices must include it (RNF-012).

### F-9 Smaller points

- **Fixed `$id` in the flow schema.** The schema needs a fixed `$id` to be compiled once and cached. Corvus caches compiled schemas by canonical URI, so two different texts with the same `$id` must use `refreshCache`.
- **Version check before the schema.** The `schema: automatrpa/flow/v2` check (S001) runs before the schema, as in PoC-02. The schema's pattern accepts any `v<N>`, so the version error stays specific.
- **Lock file and RIDs.** Native AOT adds `Microsoft.DotNet.ILCompiler` and `Microsoft.NET.ILLink.Tasks` (MIT, build tooling) to the lock file, by runtime identifier. They are build tools and are not shipped.
- **Typing of plain scalars.** The PoC types plain scalars with the YAML 1.2 core schema. Where the schema expects a string, it then retypes them from the validator's own `type` failures: `description: 2024` becomes text, and `max: no` stays a type error. Quoted values are never retyped. This is a simpler way to get the schema-guided typing of ADR-005, using the same validator.

## What this changes in ADR-011

1. **Decision 3 (patterns).** Add the rule from F-3: schema patterns are only ever evaluated by the validator, never by .NET's `Regex`. The CI test of the patterns includes a sample ending in `\n`.
2. **Decision 6 (`oneOf`).** The branch is chosen by the two-step rule of F-2, taken from the schema. A branch is compiled as its own document with the root's `$defs`, because Corvus does not resolve a fragment of a loaded document.
3. **Decision 5 (messages).** Record the location behaviors of F-5: `required` points at the missing member, and `additionalProperties` at the refused property.
4. **Consequences.**
   - Third-party notices must include the Unicode-3.0 notice (F-8).
   - The product's build must handle the CTJ001 analyzer and the AOT profile (F-7).
   - `format` stays outside the vocabulary; Corvus asserts it (F-4).
5. **Performance.** The CLI should be published with Native AOT if Cel.NET allows it; otherwise with ReadyToRun. That is to be decided when the CLI is built.
