# API guide

Status: M8 (RNF-018). The public API is specified in Portuguese in
[`api-specification.md`](../architecture/api-specification.md), the rules, and in
[`openapi.yaml`](../api/openapi.yaml), every route, schema and permission. This guide is the short version
for a developer who calls the API. Where the two disagree, the specification and the OpenAPI document win.

## 1. Base, format and versions

- Base URL: `https://<core host>:<API port>/api/v1`. TLS 1.2 or later only (RNF-002).
- JSON in UTF-8. Errors are `application/problem+json` (RFC 9457), with a stable `code` and a
  `correlationId`. There is never a stack trace or an internal path.
- Every response carries `X-Correlation-Id`. Send your own to follow a call in the core's logs.
- Times are RFC 3339 in UTC. Durations are whole milliseconds, in fields ending in `Ms`.
- Compatible changes (new fields, new event types) happen within v1, so ignore fields you do not know.
  An incompatible change only comes in `/api/v2`, after the deprecation period of RNF-011.
- A deprecated route keeps working until its date. Until then it sends `Deprecation`, `Sunset` and a
  `Link` to the migration notes; after the date it answers `410 route.retired` (DEC-148). No route is
  deprecated in v1.

## 2. Authentication

| Client | Credential |
| --- | --- |
| A person in the browser | Session cookie; every change also needs the `X-CSRF-Token` header with the value from `GET /session` |
| The CLI | `automatrpa login` gets a personal token through `POST /tokens` |
| An external system | `Authorization: Bearer arp_<prefix>_<secret>`, a service account token with a scope, an expiry and immediate revocation (RF-019) |

A token's value is shown once, when it is created; the core keeps only its hash. A call without a
credential answers 401. The only exception is `GET /health/live`.

## 3. Authorization

- Each operation needs a permission (`x-permission` in the OpenAPI document). Roles are granted per
  environment and, optionally, per folder.
- A resource you cannot see answers **404**. A visible resource whose permission you lack answers **403**.
- In mixed mode, list and create routes take `environment=production|development`.

## 4. Writing safely

- `Idempotency-Key` on a run trigger, a flow or version creation, or a promotion request. Sending the same
  key and body again returns the original resource with `Idempotent-Replayed: true`.
- Editable resources return an `ETag`. A change needs `If-Match`: 412 when the version is stale, 428 when
  the header is missing.
- Too many requests answer `429 rate.limited` with `Retry-After` (DEC-147). Wait that long before retrying.

## 5. Reading

- Lists page by cursor (`limit` up to 200, `cursor`, then `page.nextCursor`), newest first.
- Logs, outputs, artifact names and error messages come from step code. Treat them as untrusted text
  (T-09). Artifacts download as attachments, and every download is audited.
- Data past its retention answers `410 run.data_purged` (CA-010.5).
- Real-time notices: `GET /api/v1/events` (Server-Sent Events) and the log stream of an attempt
  (ADR-009). The API stays the source of truth: refetch the resource when a notice arrives.

## 6. Example: trigger a run and follow it

```sh
# IDEMPOTENCY_KEY: 8 to 128 characters that name this trigger, the same on every retry
curl --fail -H "Authorization: Bearer $TOKEN" -H "Idempotency-Key: $IDEMPOTENCY_KEY" \
     -H "Content-Type: application/json" \
     -d '{"flow": {"key": "invoices", "environment": "production"}, "parameters": {"customer": "ACME"}}' \
     https://core.example.internal:8443/api/v1/runs
curl --fail -H "Authorization: Bearer $TOKEN" https://core.example.internal:8443/api/v1/runs/<run id>
```

The body follows `RunCreate` in the OpenAPI document. The answer is `201` with the run in state
`queued`. Without curl, `automatrpa run trigger --flow invoices --param customer=ACME` and
`automatrpa run show <run id>` do the same, after `automatrpa login`.
