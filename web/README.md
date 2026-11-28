# AutomatRPA web interface

The operations interface (RF-015, RF-016, RF-007, RF-022; ADR-008, ADR-009): login, flows list, runs history
with its filters and run detail, live state and attempt logs (M3); schedules with their next fire, fire history,
form and preview, calendars and holidays, health and metrics, and the notification rules of a flow (M5). It is a static application: the core serves these
files and the public API on the same origin, and the interface talks to nothing but `/api/v1`
(AP-06, CA-016.1).

Stack (ADR-008): React 19 with strict TypeScript, built by Vite; React Aria Components; FormatJS
(`react-intl`) with every visible text in `src/i18n/pt-BR.json` (the only locale of v1, RNF-017); TanStack
Query; the API client generated from `docs/api/openapi.yaml` by `openapi-typescript` and called through
`openapi-fetch`. Tests: Vitest with jsdom and axe-core, Playwright with `@axe-core/playwright`.

## Commands

Node 22.12 or later. Every dependency is pinned to an exact version and `package-lock.json` carries the
integrity hash of each package (RNF-012).

```sh
npm ci                  # install exactly what package-lock.json lists
npm run generate:api    # regenerate src/api/schema.gen.ts from docs/api/openapi.yaml
npm run check:api       # fails when src/api/schema.gen.ts is out of date with docs/api/openapi.yaml
npm run typecheck       # tsc, strict
npm run lint            # ESLint (with the project rules in eslint-rules/) and Prettier --check
npm run test            # Vitest: unit tests, jsdom screens over a fake core, axe-core
npm run build           # vite build into dist/, then scripts/check-dist.mjs
npm run test:e2e        # Playwright, headless Chromium, against dist/ (build first)
python3 ../eng/npm_license_check.py   # licenses of every npm package in package-lock.json
```

`test:e2e` uses Playwright's own Chromium; set `PLAYWRIGHT_CHROMIUM` to the executable of a preinstalled one
instead. `dist/`, `node_modules/` and the test reports are not committed.

`npm run lint` enforces, besides the TypeScript rules:

- `automatrpa/no-raw-html`: no `dangerouslySetInnerHTML`, `innerHTML`/`outerHTML` writes,
  `insertAdjacentHTML`, `setHTMLUnsafe`, `document.write`, `createContextualFragment` or `DOMParser`
  anywhere (T-09), plus `no-eval`, `no-implied-eval` and `no-new-func`;
- `automatrpa/no-literal-text`: no visible text in the screens (JSX text, string children, and the
  `aria-label`, `title`, `placeholder`, `alt`, `label` attributes); text comes from the catalog (CA-016.3).

`tests/source-scan.test.ts` runs both rules over `src/` as tests, and checks that nothing but the generated
client and the two SSE routes reaches the network. `tests/contract-scan.test.ts` reads the source with the
TypeScript parser: every call of the client must name, as a literal, a method and path of
`docs/api/openapi.yaml` (CA-016.1); no JSX text or literal in a shown attribute is allowed, and every message id
used must exist in every catalog (CA-016.3).

## Operation screens (M5)

- **Actions by role**: `src/app/permissions.ts` holds the role matrix of RF-019 with the permissions the API
  added (api-specification, section 3), and the screens offer an action only when a grant of the session allows
  it (folder grants count for the folder of the flow). It is a display hint: the API decides (CA-016.2).
- **Changes with `If-Match`**: schedules (change, pause, resume, delete) and calendars (rename, business days,
  holidays, import, seed, delete) send the `version` of the resource read as `If-Match`; a 412 shows the
  catalog message asking for a reload.
- **The API is the only validator** (ADR-008): the schedule form builds the recurrence rule from what was typed
  (daily, weekly, monthly, once, cron, or the rule as JSON) without judging it; a JSON text that does not parse is
  sent as text. A 422 shows the catalog message of its `code` and the `errors[]` diagnostics of the API as text.
  Only required fields are marked by the browser.
- **Times**: a schedule's next fire and each fire are shown twice, in the schedule's zone as the core wrote it
  (`nextFireLocal`, `dueLocal`, the `local` of the preview) and in the viewer's zone (RNF-007). The history
  period fields take the viewer's local time and send an instant.
- **Health** answers 503 with a body when the database is down; the screen shows that body. Metrics are the
  Prometheus text of `GET /metrics`, listed as samples (at most 300), comments skipped.
- **Calendar import** posts the text as `text/csv; charset=utf-8`, from a chosen file or pasted.

## How the core serves it

- **Same origin** (ADR-008): the core serves `dist/` and `/api/v1` under the same scheme, host and port. The
  session is the cookie `__Host-arp_session` (`HttpOnly`, `Secure`, `SameSite=Strict`), so there is no CORS
  and no token in the browser storage.
- **Client-side routes**: `/`, `/runs`, `/runs/{runId}`, `/runs/{runId}/attempts/{attemptId}`, `/flows`,
  `/flows/{flowId}/notifications`, `/schedules`, `/schedules/new`, `/schedules/{scheduleId}`,
  `/schedules/{scheduleId}/edit`, `/calendars`, `/calendars/{calendarId}`, `/health` and the IDE's
  `/ide/flows/new`, `/ide/flows/{flowId}` and `/ide/step-types/new` are screens of the application. Any GET that is not under `/api/` and is not a file of `dist/` answers
  `index.html`.
- **Caching**: files under `dist/assets/` carry a content hash in their name and can be served with
  `Cache-Control: public, max-age=31536000, immutable`. `index.html` is never cached (`no-store`).
- **CSP nonce placeholder**: `dist/index.html` contains `<meta name="csp-nonce" content="__CSP_NONCE__">`.
  The core renders `index.html` per response: it generates a fresh random nonce (at least 128 bits,
  base64), replaces the placeholder with it and sends the reference policy of ADR-008 with the same nonce:

  ```text
  default-src 'self'; script-src 'self'; style-src 'self' 'nonce-<nonce>'; img-src 'self' blob:;
  font-src 'self'; connect-src 'self'; worker-src 'self'; frame-ancestors 'none'; base-uri 'none';
  form-action 'self'
  ```

  The application ships only external scripts and one external stylesheet, but React Aria injects `<style>`
  elements at run time (`usePress`, `usePreventScroll`) and sets on them the nonce it reads from
  `<meta name="csp-nonce" content>`, so the nonce is required: without it those styles are blocked.
  `src/csp.ts` reads the same value for our own code that will create `<style>` elements (CodeMirror in the
  IDE). In `src/csp.ts` the placeholder left as is means "no nonce". `npm run build` fails if the output gets an inline script or
  style, a `style` attribute, an inline event handler, an external or `data:` resource, `eval` or
  `new Function`, more than 300 KB of compressed JavaScript and CSS loaded by `index.html` (ADR-008 budget;
  now about 213 KB), or a chunk loaded later, the IDE's editor, above 200 KB (now about 144 KB).

- **IDE editor** (RF-025, DEC-132 provisional): CodeMirror 6, imported lazily by the IDE screens only. It shows
  the diagnostics of `POST /flows/validate` and nothing of its own (CA-025.2), completes from the bundled
  `schemas/flow/v1.schema.json`, the step types of `GET /step-types` and their manifests, and replaces the
  `data:` images of `@codemirror/lint` with CSS, since `img-src` refuses them.

- **Headers the interface relies on**: `X-CSRF-Token` on POST, PUT, PATCH and DELETE, with the `csrfToken` of
  `GET /session` or of the login answer (api-security.md); `X-Arp-Background: 1` on every refetch caused by an
  event notice, a `reset` or the degraded polling, retries included, so an open screen does not renew the
  session (ADR-009). It is sent only where the OpenAPI declares it (`GET /runs`, `GET /runs/{runId}`,
  `GET /runs/{runId}/step-runs`); `GET /flows` and `GET /attempts/{attemptId}/logs` do not declare it, so
  the degraded log polling renews the session (an open API question). Refetches on window focus or network
  reconnect are disabled, so no automatic request goes out unmarked;
  problems in `application/problem+json` with `code` and `correlationId`, whose text the interface takes from
  its own catalog by `code`, never from the server.

## Live state (ADR-009)

`src/events/` is the event layer; screens see notices, resets and the update mode, never the transport.

- Each screen opens `GET /api/v1/events` (filtered by environment, flow or run) from the `position` of its
  snapshot (`?lastEventId=`); the browser reconnects with `Last-Event-ID`, and when it gives up the layer
  reopens from the last id it received.
- Ids are `<epoch>-<sequence>`. A notice already seen in the same epoch is dropped, and a notice makes a
  snapshot stale only when its `version` is newer than the cached resource. Stale queries are refetched,
  coalesced within 200 ms, as background requests.
- `reset` refetches the queries of the screen; `session-expired` closes the stream and returns to the login.
- Three failures within 30 s switch to polling the screen every 3 s, with the reduced-update notice on
  screen, and the stream is tried again every 15 s.
- A failed refetch (the core down or in maintenance) keeps the last data on screen with a non-blocking
  notice; the stream client and the polling stay alive, so the screen recovers by itself when the core is
  back. Only a screen that never had data shows the error with "try again".
- The run detail reads the run in parallel with the step runs, whose `position` starts the stream, so the
  run is read again each time the stream opens: a change committed between the two reads is not missed.
- Attempt logs: `GET /attempts/{id}/logs` page by page (up to 50 pages), then, for a running attempt,
  `GET /attempts/{id}/logs/stream?after=<seq>`; every reconnection asks for the lines after the last one
  held, duplicates are dropped by `seq`, and the same degraded polling applies. An attempt that already ended
  is not followed: further stored lines are offered by "load more", and the log is called complete only once
  the last page was read; an attempt whose state could not be read is never called complete. Log lines are
  untrusted text, checked against the `LogLine` contract (REST and stream alike) and rendered as React text
  nodes only, with control characters, terminal escapes, bidirectional overrides and zero-width or other
  invisible characters made visible (`src/logs/logText.ts`).
