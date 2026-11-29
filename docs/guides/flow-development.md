# Flow development guide

Status: M8 (RNF-018). These sources hold the rules:

- ADR-005, for the format and the expressions;
- the published schema `automatrpa/flow/v1`, in `schemas/flow/`;
- the Specification: RF-001 to RF-003, RF-007, RF-009, RF-022 and RF-028.

This guide shows how to write, check and publish a flow. The valid examples in
`tests/AutomatRpa.Flow.Tests/Corpus/valid/` cover every block.

## 1. A flow file

A flow is one `*.flow.yaml` file, in a restricted YAML subset: one UTF-8 document, with no anchors,
aliases, tags, merge keys or duplicate keys.

```yaml
schema: automatrpa/flow/v1
id: invoices
params:
  customer: { type: string, required: true }
  tolerance: { type: decimal, default: "0.05" }
steps:
  - id: fetch
    uses: http.request@1.1.0          # step type and exact version
    credentials: { auth: erp-api }    # a vault secret by name, never its value
    with:
      url: https://erp.example/customers/${{ params.customer }}
      method: GET
    timeout: 30s
    retry: { max: 5, backoff: exponential, initial: 1s, max_interval: 1m, on: [transient, timeout] }
  - id: reconcile
    uses: finance.reconcile@2.1.0
    with:
      orders: ${{ steps.fetch.outputs.body }}
      tolerance: ${{ params.tolerance * decimal("2") }}
outputs:
  matched: ${{ steps.reconcile.outputs.matched }}
```

- **Types** come from the schema, not from YAML 1.1 rules. For example, `no` stays the text "no".
  - Use `decimal` for money. It is written as text.
  - Use `datetime` with a time zone.
  - `int` is 64 bits.
- **Expressions** are CEL inside `${{ }}`.
  - They read `params`, `steps.<id>.outputs`, `config.<name>` and `state`, and `error` inside a `catch`.
  - Platform functions handle decimals, dates with named time zones and business calendars.
  - Each evaluation has a cost limit. Expressions have no clock and no access to secrets.
  - Write a literal `${{` as `$${{`.
- **Blocks:**

  | Block | Use |
  | --- | --- |
  | top-level steps | run in sequence |
  | `choose` | conditions |
  | `parallel` | branches with a join |
  | `foreach` | a list |
  | `try` / `catch` / `finally` | error handling |
  | `stop` | ends the flow |
  | subflow | runs another flow |

- **Failures** are `transient` or `permanent`, and a step can also time out. `retry.on` lists the ones
  that are retried.

## 2. Check it locally

The CLI uses the same validator as publication (CA-001.3):

```sh
automatrpa validate --catalog <folder of step-type manifests> invoices.flow.yaml
automatrpa validate --format json invoices.flow.yaml    # file, line, column, path and message
```

The exit code is:

- 0 when the file is valid;
- 1 when it is invalid;
- 64 for a usage error;
- 66 when an input cannot be read.

The Python SDK calls the same command: `python -m automatrpa validate invoices.flow.yaml`.

## 3. Write it in the IDE

The web IDE (menu **IDE**) works only in the development environment, so a production-only installation
has none.

- It edits the flow with completion from the schema and the step-type catalog.
- Its diagnostics come from the core, through the same validator.
- It can run the whole flow, or one step alone with captured inputs (RF-025).

## 4. Publish and run

After `automatrpa login`:

```sh
automatrpa flow publish invoices.flow.yaml --folder <folder id> --message "first version"
automatrpa flow publish invoices.flow.yaml --flow <flow id> --message "tolerance from config"
automatrpa run trigger --flow invoices --param customer=ACME
automatrpa run show <run id>
```

- Every publication creates a new, immutable version (RF-002).
- In mixed mode, a flow reaches production only through a promotion request that an approver accepts
  (RF-027).
- Between separate installations, a flow travels in a signed package (ADR-010).
- Schedules and business calendars run a flow at set times (RF-007, RF-022). See the
  [operation guide](operation.md).

## 5. Good practice

- Give every step an `id` that says what it does. The id names the step in the logs, the history and
  the outputs.
- Put values that change per environment in the configuration (`config.<name>`), not in the file.
- Never put a secret in the configuration. A secret is a credential that the step declares (RF-011).
  Outside development, an administrator lists the flows that may receive each secret
  (`PUT /secrets/{secretId}/flows`, CA-011.3); a step of any other flow fails with `secret_not_authorized`.
- Keep large data in tables and artifacts (files). Inline outputs are limited to 1 MiB.
- Give each step that calls another system a `timeout`.
