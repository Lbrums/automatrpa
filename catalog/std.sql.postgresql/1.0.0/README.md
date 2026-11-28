# std.sql.postgresql 1.0.0

One SQL statement on a PostgreSQL database (RF-014, DEC-40), with the account of the vault in the credential `database` (`username_password`, RF-011) and over TLS with the server's certificate checked (RNF-002). The statement names its values as `:name` and they come only from `parameters`, always bound by the driver and sent apart from the text: a parameter's content is data, never a command (CA-014.3). Building SQL by joining input values into the text is not supported. In `mode: query` the statement gives rows (at most `max_rows`); in `mode: command` it is committed and gives the rows affected.

The driver is pg8000 1.31.6 from the homologated catalog (RF-024): the step is published once an administrator adds it with `AutomatRpa.Cli catalog add` (with its dependencies scramp, asn1crypto, python-dateutil and tzdata). Without `ca_certificate_pem`, the server's certificate is checked against the machine's trusted CAs. A query runs in a `READ ONLY` transaction; the server's `statement_timeout` is `timeout_ms`.

## Example

```yaml
- id: overdue
  uses: std.sql.postgresql@1.0.0
  credentials: { database: finance_reader }
  with:
    host: db.example.test
    database: finance
    statement: SELECT invoice, amount FROM invoices WHERE customer = :customer AND due < :today
    parameters: { customer: "${{ params.customer }}", today: "${{ params.today }}" }
    ca_certificate_pem: "${{ params.ca_pem }}"
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `host` (required) | `string` |  |  |
| `port` | `int` | `5432` |  |
| `database` (required) | `string` |  |  |
| `statement` (required) | `string` |  | One statement; values come from parameters, as :name |
| `parameters` | `object` |  | The values of the statement's :name parameters, always bound, never written into the text |
| `mode` | `string` | `"query"` | query (read-only, gives rows) or command (gives the rows affected, committed) |
| `ca_certificate_pem` | `string` |  | The CA that signed the server's certificate, in PEM; without it, the machine's trusted CAs |
| `max_rows` | `int` | `100000` |  |
| `timeout_ms` | `int` | `30000` |  |

## Outputs

`columns`, `rows` (values as the step contract carries them: decimals, dates and times as text), `row_count` and `rows_affected`.

## Errors

A refused account, a statement the database rejects, an untrusted certificate or a parameter the statement does not name fail as `permanent`. A database that cannot be reached, a broken connection, a deadlock or a serialization failure fail as `transient`, so the step's retry policy applies.
