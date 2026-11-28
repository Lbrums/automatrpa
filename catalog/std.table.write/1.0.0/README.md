# std.table.write 1.0.0

Writes rows to a CSV file or to a sheet of a new XLSX workbook (RF-014). Values given as text are written with the type `types` gives their column, so a CSV or XLSX written and read again keeps the values, the types and the encoding (CA-014.5, RNF-008). A file in the attempt directory is also an artifact output.

## Example

```yaml
- id: report
  uses: std.table.write@1.0.0
  with:
    rows: ${{ steps.invoices.outputs.rows }}
    path: report.xlsx
    format: xlsx
    sheet: Invoices
    types: { amount: decimal }
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `rows` (required) | `list<object>` |  | One object per row, by column name |
| `columns` | `list<string>` |  | The columns, in order; the keys of the first row otherwise |
| `path` (required) | `string` |  | The file to write; relative paths are in the attempt directory |
| `format` | `string` | `"csv"` | csv or xlsx |
| `encoding` | `string` | `"utf-8"` | CSV: utf-8, utf-8-bom, iso-8859-1, windows-1252 or ascii |
| `delimiter` | `string` | `","` |  |
| `quote` | `string` | `"\""` |  |
| `header` | `bool` | `true` |  |
| `types` | `object` |  | The type of a column by name (int, decimal, bool, datetime), so a value given as text is written with its type |
| `sheet` | `string` | `"Sheet1"` | XLSX: the sheet's name |
| `overwrite` | `bool` | `false` |  |

## Outputs

`file` (an artifact, when the file is in the attempt directory), `path` and `row_count`.
