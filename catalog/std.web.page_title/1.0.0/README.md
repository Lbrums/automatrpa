# std.web.page_title 1.0.0

Opens a page in headless Chromium and returns its title (the web scenario of M3, RF-013 in part). Needs the browser of the catalog on the agent.

## Example

```yaml
- id: title
  uses: std.web.page_title@1.0.0
  with: { url: "https://intranet.example.internal/" }
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `url` (required) | `string` |  |  |
| `timeout_ms` | `int` | `30000` |  |

## Outputs

`title`.
