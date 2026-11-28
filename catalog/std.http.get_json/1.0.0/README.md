# std.http.get_json 1.0.0

GET a JSON document over HTTP or HTTPS and return one top-level field as text (the API scenario of M3). For anything else, use `std.http.request`.

## Example

```yaml
- id: fetch
  uses: std.http.get_json@1.0.0
  with: { url: "https://rates.example.internal/rates", field: currency }
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `url` (required) | `string` |  |  |
| `field` (required) | `string` |  |  |
| `timeout_ms` | `int` | `10000` |  |

## Outputs

`status` and `value`.
