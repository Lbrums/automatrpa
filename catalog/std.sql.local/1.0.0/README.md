# std.sql.local 1.0.0

A SQL query over the rows of earlier steps of the run (RF-014). Each table of `tables` is loaded into an in-memory SQLite database of the attempt that holds nothing else; the query is one `SELECT` or `WITH` statement, read-only, and its values come only from `parameters`, bound as `:name`. A parameter's content is always data, never a command (CA-014.3); building SQL by joining input values into the text is not supported.

## Example

```yaml
- id: overdue
  uses: std.sql.local@1.0.0
  with:
    tables: { invoices: "${{ steps.invoices.outputs.rows }}" }
    query: SELECT invoice, amount FROM invoices WHERE customer = :customer ORDER BY due
    parameters: { customer: "${{ params.customer }}" }
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `tables` (required) | `object` |  | Table name and its rows: a list of objects by column name, such as the rows of std.table.read |
| `query` (required) | `string` |  | One SELECT or WITH statement; values come from parameters, as :name |
| `parameters` | `object` |  | The values of the query's :name parameters, always bound, never written into the text |

## Outputs

`columns`, `rows` and `row_count`.
