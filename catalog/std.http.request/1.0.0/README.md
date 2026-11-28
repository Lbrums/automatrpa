# std.http.request 1.0.0

An HTTP or HTTPS request (RF-014). The certificate of an `https` server is checked against the trust of the agent's server and its name; a certificate that is not trusted fails the step as permanent, unless `insecure_skip_tls_verify` is on, which logs a warning (CA-014.2). Answers of 400 or more fail the step (500 and 429 as transient) unless `fail_on_status` is off. Authentication `basic`, `token` and `oauth2_client_credentials` take the credential `auth` from the vault. A credential is sent only to an `https://` address (and a `token_url` of `https://`), never in clear text; redirects go only to http or https, never carry the credential to another origin and never from https down to http.

## Example

```yaml
- id: rates
  uses: std.http.request@1.0.0
  with:
    method: GET
    url: https://rates.example.internal/api/v1/rates
    query: { currency: BRL }
    auth: token
  credentials:
    auth: rates_api_token
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `method` | `string` | `"GET"` | GET, POST, PUT, PATCH or DELETE |
| `url` (required) | `string` |  |  |
| `headers` | `object` |  | Header names and text values |
| `query` | `object` |  | Query parameters added to the url |
| `auth` | `string` | `"none"` | none, basic, token or oauth2_client_credentials, with the credential auth |
| `json` | `object` |  | A JSON body |
| `form` | `object` |  | A form body (application/x-www-form-urlencoded) |
| `multipart` | `object` |  | Text fields of a multipart/form-data body |
| `multipart_files` | `object` |  | Field name and path of each file of a multipart body |
| `text` | `string` |  | A text body, sent as UTF-8 |
| `file` | `string` |  | Path of a file sent as the body |
| `content_type` | `string` |  | The Content-Type of a text or file body |
| `response` | `string` | `"json"` | json, text or file |
| `response_file` | `string` | `"response.bin"` | Where the answer goes when response is file, in the attempt directory |
| `timeout_ms` | `int` | `30000` |  |
| `fail_on_status` | `bool` | `true` | An answer of 400 or more fails the step |
| `insecure_skip_tls_verify` | `bool` | `false` | Accept any TLS certificate. Only with a reason: it logs a warning |

## Outputs

`status`, `headers`, `text`; with `response: json`, `json` (an object) or `items` (a list of objects); with `response: file`, `file`, an artifact.

## Credentials

- `auth`: username_password, token, oauth_client. For auth basic, token or oauth2_client_credentials
