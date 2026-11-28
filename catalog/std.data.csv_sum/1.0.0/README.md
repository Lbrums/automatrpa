# std.data.csv_sum 1.0.0

The exact decimal sum of one column of CSV text (the data scenario of M3). For files, use `std.table.read` and `std.sql.local`.

## Example

```yaml
- id: total
  uses: std.data.csv_sum@1.0.0
  with: { csv: "${{ params.csv }}", column: amount }
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `csv` (required) | `string` |  |  |
| `column` (required) | `string` |  |  |

## Outputs

`rows` and `total` (a decimal).
