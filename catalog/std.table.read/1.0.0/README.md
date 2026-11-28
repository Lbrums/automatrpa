# std.table.read 1.0.0

Reads a CSV file or a sheet of an XLSX workbook into rows (RF-014). CSV takes the delimiter, the quote, the encoding of RNF-008 and whether the first row is a header; its cells are text unless `types` gives a column `int`, `decimal`, `bool` or `datetime`. XLSX keeps numbers, booleans, text and dates (dates in UTC), from a sheet by name or position and an optional range (CA-014.5). Password-protected workbooks are not supported in this version.

## Example

```yaml
- id: invoices
  uses: std.table.read@1.0.0
  with:
    path: invoices.csv
    delimiter: ";"
    encoding: windows-1252
    types: { amount: decimal, due: datetime }
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `path` (required) | `string` |  | The file; relative paths are in the attempt directory |
| `format` | `string` | `"csv"` | csv or xlsx |
| `encoding` | `string` | `"utf-8"` | CSV: utf-8, utf-8-bom, iso-8859-1, windows-1252 or ascii |
| `delimiter` | `string` | `","` |  |
| `quote` | `string` | `"\""` |  |
| `header` | `bool` | `true` | The first row names the columns |
| `types` | `object` |  | CSV: the type of a column by name (int, decimal, bool, datetime); text otherwise |
| `sheet` | `string` |  | XLSX: the sheet's name; the first sheet when neither sheet nor sheet_index is given |
| `sheet_index` | `int` |  | XLSX: the sheet's position, from 1 |
| `range` | `string` |  | XLSX: the cells, such as A1:D20 |

## Outputs

`columns`, `rows` (one object per row, by column name) and `row_count`.
