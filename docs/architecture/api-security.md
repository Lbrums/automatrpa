# M3 API security, errors and audit contract

Status: contract for implementation, DEC-112 provisional; not a claim that the API has shipped.
Defaults below are installation settings, with a common policy object rather than values scattered across
routes. The normative route schemas are in [OpenAPI](../api/openapi.yaml). Requirements: RNF-002,
RF-017, RF-019, RF-020; ADR-009. Local administration remains outside the public API (ADR-013).

## Identity and lifetime

Browser sessions use an opaque, cryptographically random 32-byte value, represented in unpadded base64url.
Store only its SHA-256 digest. The `__Host-arp_session` cookie has `Secure`, `HttpOnly`, `SameSite=Strict`,
`Path=/`, and no `Domain`. A fresh login always generates a fresh session and CSRF secret; never adopt a
client-supplied session identifier. Return `Cache-Control: no-store` for session and token responses.

A session expires after 30 minutes of inactivity. Successful foreground authenticated requests renew it;
SSE, log streams and `X-Arp-Background: 1` requests never renew it (ADR-009). Check expiry before renewal.
Revalidate stream authorization at least every five seconds; expiry, logout, account disable or grant
revocation closes affected streams within that interval. An SSE reconnect is a background request.

CLI login uses `POST /tokens` and the same password verifier and lockout as browser login. Person tokens
last 12 hours (DEC-80); they carry the user's current permissions, not a frozen copy of role grants.
Their representation is `arp_<16 lowercase hex prefix>_<43 unpadded base64url secret>`. Generate the prefix
from eight random bytes and the secret from 32 random bytes; retry prefix collisions. Store only the prefix
and SHA-256 of the secret. Check expiry and revocation on every request. Never return an existing token.

Changing one's password requires the current password and a local identity, applies DEC-99/DEC-100,
and atomically revokes all browser sessions and person tokens of that user. Return 204 and require login
again. Do not revoke unrelated service-account tokens. Logout revokes the current browser session.

## CSRF and login origin

For cookie-authenticated POST, PUT, PATCH and DELETE, require `X-CSRF-Token`. It is a synchronizer token
of 32 pseudorandom bytes, encoded as exactly 43 unpadded base64url characters, bound to that session.
Derive it as HMAC-SHA256 with the decoded random cookie bytes as key and the UTF-8 text
`automatrpa csrf v1` as message. This allows GET /session to reproduce it without storing the cookie
or CSRF value; persist only its SHA-256 in sessions.csrf_hash. The derivation separates it from the
cookie identifier and never exposes the identifier through the response.
Return it in `GET /session` and successful browser login. Validate its format and compare its digest in
constant time. Missing, malformed, wrong or another session's token yields 403 `csrf.invalid`.
Tokens do not travel in URLs, cookies, logs or audit details. Bearer authentication does not require CSRF;
reject ambiguous requests supplying both cookie and bearer credentials with 401 `auth.ambiguous_credentials`.

Login is unauthenticated: a present `Origin` must exactly match the configured public origin; a browser
request with a foreign or `null` Origin is rejected with 403 `csrf.invalid`. Non-browser clients may omit
Origin and should use `/tokens`. No wildcard CORS, credentials from cross-origin requests or arbitrary
forwarded host/proto headers. Trust forwarding only from explicitly configured reverse proxies.

## Login failure and request limits

Five consecutive failures within a rolling 15-minute window lock that local account for 15 minutes.
A successful login resets failures. A locked attempt does not extend the lock. Password changes do not
silently clear an active administrative disable. Serialize updates with authentication so concurrent
failures cannot lose increments. Unknown users follow the same dummy password-hash work and generic
invalid-credential response; never disclose whether an unknown name exists in response details.

Apply a fixed one-minute window of five login requests per source IP across `/session` and `/tokens`,
before expensive password hashing. Limit general authenticated API traffic to 120 requests per minute
per user or service-account identity, shared by all its credentials, rather than per token. Keep limiter
state bounded, evict expired entries, and use a monotonic clock for in-process windows. A limit is a
429 `rate.limited` with a positive `Retry-After` in seconds until the window can accept work. IP is the
transport peer unless the request came through an explicitly trusted proxy. Login-account lockout is
durable across core restarts; request windows may reset on restart. These protective limits enter M3;
the broader RF-017 P1 capacity policy is still decided in M7.

Allow at most three open SSE/log connections combined per identity, and at most one log stream for the
same identity and attempt. Acquire capacity before response headers; release it on every close, cancellation
or failed setup. A fourth connection yields 429 `stream.limit`. Streams also have bounded outgoing queues
and write deadlines (ADR-009). Events are authorized against their underlying environment and resource.

## Error catalog additions

All errors use `application/problem+json` and the common OpenAPI Problem schema. Never include credentials,
request bodies or library exception text. Resource existence is hidden with 404 when outside the caller's
visibility. Maintenance returns 503 `installation.maintenance` and `Retry-After: 60` for API routes; the
local administrative channel stays available and dispatch is disabled. Liveness is the sole unauthenticated
network probe and discloses no installation details. Login and token issuance accept credentials in their
body as authentication entry points; this does not create anonymous access to product resources.

| HTTP | Code | Trigger |
| --- | --- | --- |
| 401 | `auth.invalid_credentials` | Wrong login or current password |
| 401 | `auth.session_expired` | Missing, expired or revoked browser session |
| 401 | `auth.token_expired`, `auth.token_revoked` | Expired or revoked token |
| 401 | `auth.ambiguous_credentials` | Both browser and bearer credentials supplied |
| 403 | `csrf.invalid` | Cookie request fails CSRF or login fails Origin validation |
| 403 | `auth.local_user_required` | Password change by a non-local identity |
| 403 | `permission.denied` | Visible resource but insufficient permission |
| 404 | `resource.not_found` | Missing or invisible version, step, attempt or flow |
| 409 | `flow.version_mismatch` | Active version belongs to another flow |
| 409 | `resource.name_taken` | `POST /users` with a user name in use, in any letter case |
| 409 | `role_grant.exists` | `POST /role-grants` for a grant the person already holds (provisional) |
| 409 | `role_grant.last_administrator` | Removing the last environment-wide Administrator grant of an active person in an environment (provisional) |
| 412 | `precondition.failed` | Stale If-Match |
| 422 | `auth.password_policy` | New password outside provisional policy |
| 428 | `precondition.required` | Missing required If-Match |
| 423 | `auth.account_locked` | Login to an account in its lockout interval |
| 410 | `route.retired` | A deprecated route after its published sunset date (CA-017.5, provisional DEC-148) |
| 429 | `rate.limited`, `stream.limit` | Request window or connection limit exceeded |
| 503 | `installation.maintenance` | Core in maintenance mode |

## Audit action catalog additions

Write state-change audits in the same transaction as the state change, before acknowledging it (AP-05).
Authenticate first; authorize each route and each event against the environment. Refusals are audited;
repeated refusals for the same identity/action/code are aggregated within a one-minute window, retaining
first/last timestamps and count. Never aggregate successful state changes. Authentication failure details
contain only an outcome code and non-secret subject identity when known, not the submitted password.

| Action | Outcome and scope |
| --- | --- |
| `auth.login` | Successful browser login, actor is the local user |
| `auth.login.failed` | Invalid credentials, source IP and known actor id if any |
| `auth.account.locked` | Transition into lockout, including locked-until timestamp |
| `auth.logout` | Session revoked, actor user; never the session secret |
| `auth.token.issue` | Person token issued, actor user and token id; never its secret |
| `auth.password.change` | Password change and revocations, actor user; no password/hash |
| `auth.csrf.denied` | CSRF or Origin refused; method and route template only |
| `authorization.denied` | Permission refusal; required permission and authorized resource identifiers |
| `rate.denied` | Request or stream limit refusal; policy name and retry-after |
| `flow.version.activate` | Flow and version ids, prior and new resource versions |
| `flow.version.download` | Flow/version id downloaded, as required by RNF-016 |
| `user.create` | Local user created by an Administrator, target the user and its name; never the password or its hash |
| `role_grant.create` | Role granted, environment of the grant; user id, role, environment and folder in the detail |
| `role_grant.delete` | Role grant revoked, with the same detail as its creation |
| `state.variable.declare` | Global variable declared (provisional, DEC-121): name, scope, type, writers and revision; never the value |
| `state.variable.correct` | Manual correction (CA-028.6): name, scope, flow id, old and new revision, and writers when they change; never the value |
| `state.variable.clear` | Variable cleared: name, scope, flow id and revision; never the value |

`user.create_first_administrator` stays the action of the initial setup through the local CLI (CA-019.6).

Read-only metadata routes do not need successful-action audits. They still audit authorization refusals.
Existing `flow.create`, `flow.version.create`, `run.create`, `run.cancel` and other route actions retain
their meanings. The OpenAPI `x-audit` names successful route actions; refusal actions are common middleware.

## Implementation progress

`LocalAuthentication` implements the transactional local identity component: password login and rehash,
rolling failure windows persisted by migration 2, sessions and idle expiry, deterministic CSRF derivation,
CLI person tokens, logout, account-disable checks and password-change revocation. The tests use real SQLite
and audit transactions, including audit-failure rollback. Credential result types redact their text
representation. This component does not expose HTTP routes yet. Origin checks, request/stream limits,
permission middleware, refusal aggregation and SSE authorization remain API-host integration work.
