# PoC-03 findings — web UI and IDE editor (ADR-008)

Date: 2026-10-30. Disposable prototype (DEC-50) on branch `poc/poc-03-web-ui`; never merged.
Scope: the validation plan of ADR-008 (items 1 to 5), with the stack the maintainers accepted (Q-08.1 to Q-08.6:
React + TypeScript, CodeMirror 6, core serves the UI on the same origin with IIS in front as an option,
Playwright traces by download only, the proposed common stack, Python highlighting only).

## Environments

| Where | What ran |
| --- | --- |
| Linux container (Ubuntu, 4 vCPU Xeon 2.8 GHz, .NET 10.0.13, Node 22.22) | Build, lint, typecheck, Vitest; Playwright 1.56.1 with Chromium and Firefox 142 (Playwright builds); throttled profile in Chromium |
| Azure VM, Windows Server 2025 Datacenter 10.0.26100, Standard_B4s_v2 (4 vCPU burstable, 16 GB), belgiumcentral | Self-contained `win-x64` host and `flowc`; Playwright with **Edge 156** (system install) and Firefox 142; host directly (Kestrel, :5080) and **IIS 10 + URL Rewrite + ARR 3.0** in front (:8080); throttled profile in Edge. VM deleted after the run |

Windows Server 2019 and 2022 were not tested. The server only serves files and the API; the browsers run on
workstations, and the Kestrel host is the same .NET 10 code on all three versions. NVDA was not run: the
VM was driven only through `az vm run-command`, with no interactive session.

## Results against the ADR-008 validation plan

| Item | Result |
| --- | --- |
| 1. Static package under IIS on Windows Server, reference CSP, no violations in Edge, Chrome, Firefox | **Confirmed, with a style nonce** (F-1). Zero CSP violations, dialogs or page errors on every screen and IDE tab, in Chromium (Linux), Edge and Firefox (Windows), with Kestrel directly and with IIS + ARR in front. Injected external and inline scripts are blocked. The UI makes no request to another origin (CA-024.5) |
| 2. CodeMirror editor: YAML and `${{ }}` highlighting, completion from the schema and the catalog, diagnostics from the API equal to the CLI for the 44 samples, version diff | **Confirmed.** 44 of 44 PoC-02 samples show exactly the CLI diagnostics (code, message, file, line, column, path) in all three browsers, including the publish-mode sample that needs the environment (CA-025.2). Completion offers step keys, `uses` values from the catalog, `with` keys from the step manifest, enum values and `${{ params.… }}` names |
| 3. Accessibility: axe without critical errors, keyboard-only use of the editor and navigation, NVDA if available | **Confirmed for axe and keyboard** after two fixes (F-2). axe (WCAG 2.0/2.1/2.2 A and AA): **zero violations of any impact** on 6 screens (runs, run detail, IDE with problems, Python editor, diff, completion open), 3 browsers, both platforms. Skip link, navigation, table rows, editor entry, completion, problem list "go to" and leaving the editor (Esc, then Tab) by keyboard. **NVDA not run** |
| 4. All texts externalized, with a test that fails on hard-coded text | **Confirmed.** Pseudo-locale test (`?locale=qps-ploc`) finds no unmarked visible text or `aria-label` on three screens (CA-016.3); ESLint `react/jsx-no-literals` blocks literals in JSX. Validator messages are still English (F-14) |
| 5. Initial bundle without the editor < 300 KB gzip; first screen ≤ 2 s; diagnostics ≤ 500 ms after the pause | **Met.** Initial 210 KB gzip, IDE chunk 170 KB gzip (lazy). First screen p95 ≤ 0.96 s even on the throttled profile. Diagnostics 305–330 ms after the last keystroke, of which 300 ms is the deliberate debounce; the API round trip is 5–30 ms |

Test totals:

| Run | Result |
| --- | --- |
| Linux, Chromium | 76/76 Playwright, 10/10 Vitest, ESLint and `tsc` clean |
| Linux, Firefox (Playwright build) | 72 passed, 3 flaky, 1 failed; all four from the driver, not the app (F-11) |
| Windows Server 2025, Kestrel, Edge + Firefox | **152/152**, 10/10 Vitest |
| Windows Server 2025, IIS + ARR in front, Edge + Firefox | **152/152** |
| Windows Server 2025, throttled profile, Edge | 4/4 (measurements) |

## Measurements

Milliseconds. "First screen" is the time from navigation start until the runs table shows rows. "IDE ready" is
the time from clicking IDE until the first validation result is shown. "Diagnostics" is the time from the
last keystroke until the result is shown, including the 300 ms debounce. n = 10 (first screen, IDE) and
20 (diagnostics). The throttled profile is 20 Mbit/s with 20 ms RTT via CDP, which works only in Chromium and Edge.

| Platform, browser | First screen cold p50/p95 | Warm p50/p95 | IDE ready p50/p95 | Diagnostics p50/p95 | API round trip p50/p95 |
| --- | --- | --- | --- | --- | --- |
| Linux, Chromium | 297 / 328 | 292 / 325 | 578 / 654 | 307 / 313 | 8 / 11 |
| Linux, Chromium, throttled | 936 / 961 | 299 / 346 | 836 / 894 | 328 / 331 | 28 / 30 |
| Linux, Firefox | 433 / 707 | 427 / 586 | 740 / 1295 | 313 / 363 | 10 / 62 |
| WS 2025, Edge, Kestrel | 238 / 285 | 234 / 271 | ≤ 963 / 1012 * | ≤ 364 / 367 * | 5 / 6 |
| WS 2025, Edge, IIS + ARR | 238 / 285 | 235 / 286 | ≤ 978 / 998 * | ≤ 364 / 367 * | 5 / 6 |
| WS 2025, Firefox, Kestrel | 453 / 549 | 312 / 529 | ≤ 1084 / 1442 * | ≤ 385 / 395 * | 8 / 11 |
| WS 2025, Edge, throttled | 893 / 942 | 237 / 251 | ≤ 963 / 1003 * | ≤ 364 / 376 * | 28 / 49 |

\* Upper bounds. The Windows run timed these two with Playwright's `expect` polling, which adds up to about
400 ms (F-12). The corrected method, which takes in-page timestamps, ran only on Linux; on Linux it cut IDE
ready from about 990 ms to about 580 ms.

IIS + ARR adds no measurable latency on the same machine. The B4s_v2 is a burstable VM, so its numbers are
indicative only.

## Findings

**F-1 — A style nonce is required; script CSP stays strict.** CodeMirror (through `style-mod`) and React Aria
(`usePress`, `usePreventScroll`) inject `<style>` elements. With `style-src 'self'` there are violations on
every page. Both libraries read `<meta name="csp-nonce">`, and CodeMirror also takes `EditorView.cspNonce`.

The host generates a nonce per response, puts it in the CSP header and injects the meta tag into `index.html`.
With that there are no violations. `script-src 'self'` needs neither `unsafe-inline` nor `unsafe-eval`.

Consequence: `index.html` cannot be a plain static file. It has to be rendered per response and never cached.
The hashed assets stay static and immutable. This favors the core serving the UI (Q-08.3). IIS alone, serving
static files, would need a fixed nonce, which defeats its purpose.

**F-2 — Two accessibility fixes in how CodeMirror is configured.**

- axe reports `scrollable-region-focusable` on `.cm-scroller` when the content overflows: it does not count the
  `contenteditable` as focusable. Fixed by setting `tabindex="0"` on the content through `contentAttributes`.
- Read-only editors built with `EditorView.editable.of(false)` are not focusable, so the diff could not be
  scrolled or copied by keyboard. Use `EditorState.readOnly` only.

The editor's accessible name comes from `contentAttributes` (`aria-label`).

**F-3 — No keyboard trap.** Tab indents inside the editor. Esc then Tab leaves it (CodeMirror tab-focus mode,
announced in the hint text).

When no focusable element follows the editor, Chromium moves focus to the body and Firefox keeps it in place.
That is browser behavior at the end of the tab order, not a trap. The test now uses a page with a control after
the editor.

CodeMirror ignores Enter for 75 ms after the completion list opens (`interactionDelay`). This is intended, but a
fast scripted test must wait for it.

**F-4 — One validator, identical diagnostics by construction.** The IDE posts the buffer, the file name and the
mode. The core runs the same `FlowValidation.Validate` as the CLI. The tests compare against the CLI's JSON
output, not against stored goldens.

The PoC-02 golden for `credential_not_in_environment` was produced in local mode (`[]`), so the test now asks
the CLI in the mode each sample declares. Validation ran in 4–30 ms (API round trip).

**F-5 — The OpenAPI document needs strict JSON numbers.** The ASP.NET Core web defaults accept numbers as
strings, so the generated OpenAPI types every integer as `integer | string`. `NumberHandling = Strict` fixes it.

Endpoints that return raw text (schema, step types) have no response schema, so the client is untyped there.
In the product every response is typed. The CA-016.1 check (every `/api` path in the bundle exists in the
OpenAPI document) works on the built bundle.

**F-6 — Completion works from text alone; highlighting is line-based.** The cursor context is computed from
indentation and keys, so completion works on incomplete documents. Schema `oneOf` branches are narrowed by the
keys already written (a node with `uses` is a step).

The `${{ }}` decorator is line-based: multi-line expressions (folded `>-` values) are not highlighted. The
product should use a real mixed-language parser (Lezer YAML with a CEL sub-language) for highlighting and
bracket matching.

**F-7 — Untrusted content (T-09).**

- Markup in run messages and logs (`<img onerror>`, `<script>`, `<b onmouseover>`) appears as text, and no
  dialog opens.
- Screenshots are served only after a PNG magic-number check, with `nosniff`. A file that pretends to be a PNG
  is refused with 422 and the UI shows a message.
- ESLint blocks `dangerouslySetInnerHTML`, `innerHTML`, `outerHTML`, `insertAdjacentHTML`, `eval`,
  `new Function` and `document.write`.

**F-8 — Session and CSRF (RF-016).**

- The cookie `__Host-automatrpa-session` is HttpOnly, Secure and SameSite=Strict, and is invisible to
  `document.cookie`.
- A POST without the anti-forgery header gets 403.
- A per-identity token-bucket limit (40 burst, 20/s) sits in front of the API. It is not load-tested here.

HTTPS was not used: all runs were on `localhost`, which browsers treat as a secure context.

**F-9 — IIS + ARR in front works but adds installer work.** CSP, nonce and cookies pass through unchanged, and
all 152 tests pass. IIS adds `Server: Microsoft-IIS/10.0` and ARR adds `X-Powered-By: ARR/3.0`. Removing
`X-Powered-By` in `customHeaders` does not remove ARR's header; that needs extra configuration.

URL Rewrite and ARR are separate downloads, which matters on offline servers. This supports Q-08.3: the core
serves the UI by default, and IIS in front is a documented option.

**F-10 — Edge does not start as LocalSystem.** `az vm run-command` runs as SYSTEM, and Edge exits with code 1002
there. The suite runs as a standard local user through a scheduled task. Windows CI runners for the UI tests
must use a normal account.

**F-11 — Playwright's Firefox driver is flaky in the Linux container.** Sometimes a navigation on a fresh
context is never reported (`goto` or `waitForSelector` hang) although the page has rendered, as the error
snapshots show. On Windows there were no flakes in 152 runs. Firefox gets one retry, and flaky tests are
reported, not hidden.

**F-12 — Measure in the page.** Timing with Playwright's `expect` polling added up to about 400 ms. In-page
timestamps from a `MutationObserver` (`perf.spec.ts`) give the real values.

**F-13 — IDE ready is dominated by the debounce.** The breakdown in Chromium on Linux, from the click:

| Step | ms |
| --- | --- |
| IDE chunk loaded | about 100 |
| Schema, catalog and samples (in parallel) | about 170 |
| Sample loaded | about 230 |
| Editor created | about 260 |
| Request sent after the 300 ms debounce | 558 |
| Result shown | 577 |

The product should validate immediately when a file opens and debounce only edits, which would save about
300 ms. It could also load schema and catalog together with the chunk.

**F-14 — Validator messages are not externalized.** The diagnostics' `message` is English text from the C#
validator. The pseudo-locale test treats it as data. For RNF-017 the product needs message codes and arguments
in the API, with texts in the UI catalog. The `code` (V001…) already exists.

**F-15 — Supply chain (RNF-012).**

- Runtime dependencies: 0 known vulnerabilities (`npm audit --omit=dev`). Licenses are MIT (48), Apache-2.0 (9),
  BSD-3-Clause (3), ISC and 0BSD, all compatible with Apache-2.0.
- Development dependencies: Vitest 3.2.7 pulls `tinypool` (advisory rated critical) and `@vitest/mocker`
  (moderate). These are test-time only and never shipped. Upgrading to Vitest 4 hit an npm 10.9 resolver crash
  (`Cannot read properties of null (reading 'edgesOut')`) in this environment; the product CI should pin a
  newer npm and Vitest 4.
- axe-core is MPL-2.0 and test-only.

**F-16 — Bundle split.** These make up the initial 210 KB gzip:

| Chunk | KB gzip |
| --- | --- |
| Main chunk (React DOM and the app) | 85 |
| React Aria | 86 |
| Shared code | 25 |
| `react` chunk | 17 |
| CSS | 1 |

CodeMirror and its languages load only with the IDE (170 KB).

## Not verified

- NVDA or any screen reader (no interactive session on the VM).
- Windows Server 2019 and 2022, HTTPS with a real certificate, a real internal network (latency only emulated),
  Chrome on Windows (Edge is Chromium-based; Chrome was covered on Linux).
- Load on the per-identity rate limit with many IDE users.
