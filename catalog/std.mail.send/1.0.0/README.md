# std.mail.send 1.0.0

Sends a message by SMTP over TLS 1.2 or later, implicit or with mandatory STARTTLS (RNF-002), checking the server's certificate; never in clear text. The account is the credential `smtp` of the vault (`username_password`), never an input. Text or HTML body, several recipients in `to`, `cc` and `bcc`, and files of the attempt directory or the allowed paths as attachments (up to 25 MiB in all).

## Example

```yaml
- id: notify
  uses: std.mail.send@1.0.0
  with:
    host: smtp.example.internal
    sender: robot@example.internal
    to: [finance@example.internal]
    subject: Invoices of the day
    body: The report is attached.
    attachments: [report.xlsx]
  credentials:
    smtp: smtp_robot
```

## Inputs

| Input | Type | Default | Description |
| --- | --- | --- | --- |
| `host` (required) | `string` |  |  |
| `port` | `int` | `587` |  |
| `tls` | `string` | `"starttls"` | starttls or implicit |
| `sender` (required) | `string` |  |  |
| `to` (required) | `list<string>` |  |  |
| `cc` | `list<string>` |  |  |
| `bcc` | `list<string>` |  |  |
| `subject` (required) | `string` |  |  |
| `body` (required) | `string` |  |  |
| `html` | `bool` | `false` | The body is HTML |
| `attachments` | `list<string>` |  | Paths of files, in the attempt directory or the allowed paths |
| `timeout_ms` | `int` | `30000` |  |

## Outputs

`recipients` (how many the server accepted) and `message_id`.

## Credentials

- `smtp`: username_password. The SMTP account; without it the server must accept the message without authentication
