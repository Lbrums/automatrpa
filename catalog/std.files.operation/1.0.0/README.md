# std.files.operation 1.0.0

Copy, move, delete, list, zip, unzip, read or write text, or hash (RF-014). Relative paths are in the attempt directory; an absolute path must be inside it or inside a folder of the environment's configuration value `files_allowed_paths` (a JSON array of absolute paths, network shares included). Any other path is refused as a permanent error (CA-014.4). Text uses `utf-8` (read with or without a BOM), `utf-8-bom`, `iso-8859-1`, `windows-1252` or `ascii`, strictly (RNF-008). The slot account must also have the rights on those folders (ADR-006).

## Example

```yaml
- id: archive
  uses: std.files.operation@1.0.0
  with:
    operation: zip
    path: \\fileserver\\invoices\\2026-11
    pattern: "*.pdf"
    target: invoices.zip
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `operation` (required) | `string` |  | copy, move, delete, list, zip, unzip, read_text, write_text or hash |
| `path` (required) | `string` |  | The file or folder the operation works on; relative paths are in the attempt directory |
| `target` | `string` |  | The destination of copy, move, zip and unzip |
| `pattern` | `string` | `"*"` | The names list and zip take, such as *.csv |
| `recursive` | `bool` | `false` |  |
| `overwrite` | `bool` | `false` |  |
| `text` | `string` |  | What write_text writes |
| `encoding` | `string` | `"utf-8"` | utf-8, utf-8-bom, iso-8859-1, windows-1252 or ascii |
| `algorithm` | `string` | `"sha256"` | sha256, sha512 or md5 (md5 only to compare with another system) |

## Outputs

`path`, `paths` and `count` (list, zip, unzip), `text` (read_text), `hash`, `size_bytes`.
