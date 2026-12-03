/* eslint-disable */
// GENERATED FILE - DO NOT EDIT.
// Source: docs/api/openapi.yaml, by openapi-typescript (npm run generate:api).
// npm run check:api fails when this file is out of date.

export interface paths {
    "/artifacts/{artifactId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Read the metadata of an artifact */
        get: operations["getArtifact"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/artifacts/{artifactId}/content": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Download an artifact
         * @description Always an attachment with `X-Content-Type-Options: nosniff` and a sandboxing `Content-Security-Policy`,
         *     because the content is untrusted (T-09). Screenshots (kind `screenshot`, such as the page of a failed
         *     browser step, CA-013.3, and those of the IDE, CA-025.5) are the only type served inline, as `image/png`,
         *     after the core checked that the bytes are a PNG. Every download is audited (RNF-016).
         */
        get: operations["downloadArtifact"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/attempts/{attemptId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Read an attempt, including refused late results */
        get: operations["getAttempt"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/attempts/{attemptId}/logs": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Log lines of an attempt
         * @description Lines are untrusted text: render them as text only (T-09). Filter by level and search by text (RF-015).
         *     `position` is the `seq` of the last line read; ask again with `after`.
         */
        get: operations["listAttemptLogs"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/attempts/{attemptId}/logs/stream": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Follow the log of an attempt live (Server-Sent Events)
         * @description Resumed by position, not by the event buffer: `after` is the `seq` of the last line the client has
         *     (ADR-009). Each `data` is one JSON on one line (T-09). The stream ends when the attempt ends.
         */
        get: operations["streamAttemptLogs"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/audit/events": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Audit records, newest first
         * @description Every field the trail keeps, with the hashes of the chain (RF-020, DEC-135). The records of an environment need
         *     `audit.read` there; the records of the installation (logins, local commands, the mode) need it in every
         *     environment. `environment=none` gives only the installation's records. No route changes or removes a record
         *     (CA-020.2).
         */
        get: operations["listAuditEvents"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/audit/events/export": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Every matching audit record, oldest first, as NDJSON
         * @description One JSON object per line, the same as an item of `GET /audit/events`, so the chain of hashes can be checked
         *     away from the core. The export is itself audited as `audit.export`, with its filter.
         */
        get: operations["exportAuditEvents"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/calendars": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Business calendars of an environment
         * @description The calendars schedules and flow expressions use (RF-022), by name, without their holidays. Reading also
         *     accepts `schedule.manage` on the environment (section 3.2 of the API specification).
         */
        get: operations["listCalendars"];
        put?: never;
        /**
         * Create a calendar
         * @description A name unique in the environment, the business days of the week (Monday to Friday when omitted) and,
         *     optionally, its holidays. Audited as `calendar.create` with the name and the count of holidays. Cookie
         *     authentication needs CSRF.
         */
        post: operations["createCalendar"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/calendars/{calendarId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * A calendar with its holidays
         * @description Reading also accepts `schedule.manage` on the calendar's environment.
         */
        get: operations["getCalendar"];
        /**
         * Rename a calendar or change its business days
         * @description A schedule or a flow that names the calendar by its old name no longer finds it. Audited as
         *     `calendar.update` with the names and the versions. With `If-Match`, a stale ETag is a 412. Cookie
         *     authentication needs CSRF.
         */
        put: operations["updateCalendar"];
        post?: never;
        /**
         * Delete a calendar and its holidays
         * @description Refused with 409 `calendar.in_use` while a schedule uses the calendar. Audited as `calendar.delete` with the
         *     name, the last version and the count of holidays. Cookie authentication needs CSRF.
         */
        delete: operations["deleteCalendar"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/calendars/{calendarId}/holidays": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Holidays of a calendar
         * @description By date. Reading also accepts `schedule.manage` on the calendar's environment.
         */
        get: operations["listCalendarHolidays"];
        /**
         * Replace the holidays of a calendar
         * @description The list becomes the calendar's holidays; a date twice or a bad date refuses the whole list. Audited as
         *     `calendar.holidays.replace` with the counts added, renamed, removed and kept. With `If-Match`, a stale ETag
         *     is a 412. Cookie authentication needs CSRF.
         */
        put: operations["replaceCalendarHolidays"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/calendars/{calendarId}/holidays/import": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Import holidays from a file
         * @description The body is the file: UTF-8 text of at most 64 KiB (a byte order mark is allowed), one holiday per line as
         *     `YYYY-MM-DD;name`, lines ended by LF or CRLF, empty lines ignored, no header and no quoting. The first bad
         *     line refuses the whole file with its number. The holidays are added; a date the calendar already has takes
         *     the file's name. Audited as `calendar.holidays.import` with the counts. With `If-Match`, a stale ETag is a
         *     412. Cookie authentication needs CSRF.
         */
        post: operations["importCalendarHolidays"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/calendars/{calendarId}/seed": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Add the Brazilian national holidays of a range of years
         * @description The optional national seed of RF-022: the fixed national holidays, November 20 from 2024 on and Good Friday
         *     computed from Easter. Carnival Monday and Tuesday and Corpus Christi are optional days off, added only with
         *     `optionalDaysOff`. Dates the calendar already has stay as they are. State and municipal holidays are the
         *     company's. Audited as `calendar.seed` with the years and the counts. With `If-Match`, a stale ETag is a 412.
         *     Cookie authentication needs CSRF.
         */
        post: operations["seedCalendarHolidays"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/catalog/entries": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The homologated catalog, read only
         * @description Libraries, interpreters and browsers of the installation (RF-024), each with its exact version, hash,
         *     license, source, who homologated it and when, the entries it depends on and the known vulnerabilities from
         *     the configurable base (P-03). The catalog belongs to the installation, not to an environment: `catalog.read`
         *     on any environment reads it. It changes only through the local CLI of the server: every write method under
         *     `/catalog` answers 405 `catalog.local_only` and is audited (CA-024.1).
         */
        get: operations["listCatalogEntries"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/catalog/entries/{entryId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** One catalog entry */
        get: operations["getCatalogEntry"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/catalog/export": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The catalog as a hashed requirements file
         * @description The libraries as `name==version --hash=sha256:...` lines, which `pip install --require-hashes` and the
         *     local SDK read to reproduce the environment (RF-024, RF-005); interpreters and browsers as comment lines.
         */
        get: operations["exportCatalog"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/configs": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Configuration values of an environment
         * @description The values flows read as `config.<name>` in expressions (RF-010). Never secrets: those live in the vault
         *     (RF-011). Ordered by name.
         */
        get: operations["listConfigValues"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/configs/{name}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        /**
         * Create or replace a configuration value
         * @description CA-010.6: needs `settings.manage` on the whole environment (the Administrator) and is audited in the same
         *     transaction with the name and the versions, never the value. A run reads the values as they are when its
         *     step starts. With `If-Match`, a stale ETag is a 412 (`"0"` creates only). Cookie authentication needs CSRF.
         */
        put: operations["putConfigValue"];
        post?: never;
        /**
         * Remove a configuration value
         * @description Audited as `config.delete` with the name and the last version. Cookie authentication needs CSRF.
         */
        delete: operations["deleteConfigValue"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/events": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Real-time notices (Server-Sent Events)
         * @description Notices, not data: the API stays the source of truth (ADR-009). Ids are `<epoch>-<sequence>`. Start from
         *     the `position` of the snapshot you read (`lastEventId`); a browser reconnects with the `Last-Event-ID`
         *     header. After a restart or a long gap the server sends `reset`: reload what the screen shows.
         *     The stream does not renew the session; when it expires the server sends `session-expired` and closes.
         *     Each event is authorized against the caller's folders and token scope (CA-015.4, CA-017.4).
         */
        get: operations["streamEvents"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flow-versions/{versionId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Read an immutable flow version */
        get: operations["getFlowVersion"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flow-versions/{versionId}/content": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Download the normalized UTF-8 flow source */
        get: operations["downloadFlowVersionContent"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flow-versions/{versionId}/package": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Export the signed promotion package of a version
         * @description A ZIP with `manifest.json` (the SHA-256 of every file, the content hash of CA-027.4, the step types with
         *     their files, the libraries by catalog hash and the credentials by name only) and `signature.dsse.json`, a
         *     DSSE envelope signed with this installation's ECDSA P-256 key (ADR-010). No key yet is a 409
         *     `promotion.no_key`; a key the core cannot open is a 503 `promotion.key_unavailable`. Every export is
         *     recorded and audited.
         */
        post: operations["exportPromotionPackage"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** List flows visible to the caller */
        get: operations["listFlows"];
        put?: never;
        /**
         * Create a flow with its first version
         * @description The flow key is the `id` of the YAML document. The content goes through the same validator as everywhere
         *     (CA-001.3); a refused document answers 422 with the diagnostics.
         */
        post: operations["createFlow"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows/{flowId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** A flow, its active version and its runtime settings */
        get: operations["getFlow"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows/{flowId}/active-version": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        /**
         * Activate an existing version of this flow
         * @description Only in development; production activation requires promotion. The version must belong to
         *     this flow and environment. If-Match is required; existing runs
         *     keep their pinned version. No version content is modified. Cookie authentication needs CSRF.
         */
        put: operations["setActiveFlowVersion"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows/{flowId}/notifications": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Who is told by mail about a flow
         * @description The notification rules of the flow (RF-015, DEC-43): for each event, the users who get a mail when a run fails
         *     or expires, or when a fire of one of its schedules is missed. A rule shows whether the user has an address,
         *     never the address. Directory groups come with the Active Directory integration (M7).
         */
        get: operations["getFlowNotifications"];
        /**
         * Replace who is told by mail about a flow
         * @description Replaces every rule of the flow. A rule names an event and a user of the installation; an unknown user is a
         *     422. A rule with `groupSid` answers 422 `notification.groups_not_supported` until the Active Directory
         *     integration (M7). The mail carries the flow, the run, the failed step and a link to the run, never outputs,
         *     parameters or secrets (CA-015.5). Cookie authentication needs CSRF.
         */
        put: operations["replaceFlowNotifications"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows/{flowId}/revert": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Reactivate the version active before the current one
         * @description One operation, audited with both versions (CA-027.5). An optional If-Match guards against a change in
         *     between. A flow with no earlier active version is a 409 `flow.no_previous_version`.
         */
        post: operations["revertFlowVersion"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows/{flowId}/settings": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The runtime settings of a flow in its environment
         * @description Limit of concurrent runs, overlap policy, maximum queue wait and default priority (RF-008). A flow whose
         *     settings were never set answers the defaults (no limit of the flow, `queue`, no maximum wait, `normal`)
         *     with the ETag `"0"`.
         */
        get: operations["getFlowSettings"];
        /**
         * Replace the runtime settings of a flow
         * @description No new flow version is created (ADR-005). A field left out takes its default. `maxConcurrentRuns` applies
         *     under `allow`; `queue` runs the flow's runs one at a time, in queue order; `drop` discards a trigger while
         *     the flow has a run queued or running (409 `run.dropped_by_overlap_policy` on `POST /runs`, audited). A new
         *     `maxQueueWaitMs` applies to the runs queued after the change. With `If-Match`, a stale ETag is a 412.
         *     Cookie authentication needs CSRF.
         */
        put: operations["replaceFlowSettings"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows/{flowId}/versions": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Versions of a flow, newest first */
        get: operations["listFlowVersions"];
        put?: never;
        /**
         * Save a new version of a flow
         * @description Versions are immutable (CA-001.1). Content identical to the latest version creates no new version: the
         *     latest one is returned with 200. In the development environment the new version becomes the active one.
         */
        post: operations["publishFlowVersion"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/flows/validate": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Validate a flow document without publishing
         * @description The editor and the CLI use this route: the diagnostics are exactly those of the publication
         *     (CA-025.2). Nothing is stored. Valid or not, the answer is 200; `valid` says which.
         */
        post: operations["validateFlow"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/folders": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Folders of an environment visible to the caller
         * @description The folders that hold flows and scope role grants (DEC-37), by name. Folder administration comes later; until
         *     then every environment has at least the folder `default` (DEC-117, provisional). A caller without a role in
         *     the environment gets an empty list.
         */
        get: operations["listFolders"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/health": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Health of the core, the database, the agents and the notifications
         * @description `up`, `degraded` (an environment without a connected agent, a notification that gave up, or one pending
         *     for more than 15 minutes) or `down` (the database does not answer, with 503) (RNF-006). Agents appear for the
         *     environments the caller reads as a whole.
         */
        get: operations["getHealth"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/health/live": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The core is running
         * @description The only route without authentication, and it answers nothing but status. RNF-002 allows this single
         *     exception (Q-AP.8, DEC-80).
         */
        get: operations["getLiveness"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/installation": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Mode, environments, API and product versions
         * @description Tells the client whether the environment parameter is required (mixed mode). The mode changes only through
         *     the local CLI of the server (DEC-35, DEC-134): every write method on `/installation` answers 405
         *     `mode.local_only` and is audited (CA-026.4).
         */
        get: operations["getInstallation"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/metrics": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Metrics in the Prometheus text format
         * @description Runs by environment, flow and state, durations, failure ratio by flow, queue size, slot use, agents and the
         *     notification backlog (RF-015), in the Prometheus text exposition format 0.0.4. Runs are counted with the
         *     conditions of `GET /runs`: the environment, the folders the caller reads, and `requestedFrom` and
         *     `requestedTo` on the time the run was requested, so the numbers match the history for the same period
         *     (CA-015.6). Agents, available slots and the notification backlog appear only for an environment the caller
         *     reads as a whole.
         */
        get: operations["getMetrics"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/network-allowlist": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Allowed network destinations of an environment
         * @description RF-029, DEC-141: the destinations the slots of the environment's attempts may reach, each a DNS name or an IP
         *     address and a TCP port; everything else is blocked by the per-slot firewall rule (ADR-006). The digest names
         *     the exact list and is the ETag. The list reaches the agents in the session welcome and in each dispatch; an
         *     agent starts no attempt until its local CLI applied the slot rule for the same digest (fail closed).
         */
        get: operations["getNetworkAllowlist"];
        /**
         * Replace the allowed network destinations of an environment
         * @description CA-029.3: only the Administrator (`network.manage`), audited in the same transaction with the destinations
         *     added and removed and the digests before and after. The whole list is replaced; at most 1000 destinations,
         *     no wildcard, range, URL or entry for one flow (DEC-141). With `If-Match`, a stale ETag is a 412. Cookie
         *     authentication needs CSRF.
         */
        put: operations["putNetworkAllowlist"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotion-packages": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Import a signed promotion package into production
         * @description Verifies the package in the order of ADR-010 (ZIP structure, limits and entry names; the signature with an
         *     active pinned key; the manifest from the signed payload, equal to `manifest.json`, of the key's origin,
         *     every file with its hash and nothing extra), then the RF-027 checks in production. Any failure refuses the
         *     whole package with 422 `promotion.package_refused` and one error whose `code` is stable (CA-027.2):
         *     structure, limits, entry-name, malformed-json, payload-type, unknown-key, removed-key, bad-signature,
         *     manifest-mismatch, origin-mismatch, file-missing, file-hash, file-extra, content-hash, step-type-conflict,
         *     step-type-refused, library-hash-mismatch, missing-credential, missing-subflow, version-conflict. An
         *     accepted package leaves the version available with a pending promotion request; activation is still an
         *     approval (DEC-27). The same package again answers 200 `already_imported`. At most 100 MB.
         */
        post: operations["importPromotionPackage"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotion/key": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The fingerprint of this installation's promotion key, read only
         * @description The key changes only through the local CLI (`automatrpa promotion key create`, RF-018).
         */
        get: operations["getPromotionKey"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotion/origins": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The origins this installation imports from, read only
         * @description Origins are pinned and their keys removed only through the local CLI, with fingerprint confirmation (RF-018).
         */
        get: operations["listPromotionOrigins"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotions": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Promotion requests to an environment
         * @description Newest first, of the flows the caller may read in the source or the target environment. Without
         *     `environment`, the production environment of the installation.
         */
        get: operations["listPromotions"];
        put?: never;
        /**
         * Ask to promote a tested development version to production
         * @description Internal promotion of mixed mode. The version (by default the active one of the flow) is checked against
         *     production first: libraries in the catalog, credentials registered there, subflows there with the same
         *     content, step types without another content under the same version (RF-027). A failed check is a 409
         *     `promotion.validation_failed` listing each problem (CA-027.3); nothing is recorded. A second request of a
         *     version still pending answers the first with 200. Without a production environment, 409
         *     `promotion.no_target`: separate installations promote with a signed package (ADR-010).
         */
        post: operations["requestPromotion"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotions/{promotionId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** A promotion request with its checks */
        get: operations["getPromotion"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotions/{promotionId}/approve": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Approve and activate in production
         * @description Checks the version again, copies the step types production lacks, then copies the version with the same
         *     content, hash and number (CA-027.4, DEC-139) and makes it active, with the decision and its record in one
         *     transaction. Needs `promotion.approve` in the target environment (CA-027.1). The requester approving its own
         *     request is recorded as self-approval (DEC-27, DEC-53), or refused with 403
         *     `promotion.self_approval_disabled` when the local CLI turned it off. A decided request is a 409
         *     `promotion.not_pending`.
         */
        post: operations["approvePromotion"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotions/{promotionId}/reject": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /** Reject a pending request */
        post: operations["rejectPromotion"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/promotions/{promotionId}/withdraw": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Withdraw one's own pending request
         * @description Only the requester; anyone else who sees the request is refused with 403.
         */
        post: operations["withdrawPromotion"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/role-grants": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Role grants to people in the environments the caller administers
         * @description The grants of the environments where the caller holds `users.manage` on the whole environment (provisional,
         *     M3), most recent first. Naming an environment the caller does not administer answers 403.
         */
        get: operations["listRoleGrants"];
        put?: never;
        /**
         * Grant a role to a person in an environment, optionally in one folder
         * @description RF-019, DEC-37. The caller needs `users.manage` on the whole of the grant's environment (provisional, M3).
         *     The environment is required in mixed mode and implied otherwise. An unknown role or environment answers
         *     422; an unknown user, or a folder that is not of the environment, 404; a grant that exists, 409
         *     `role_grant.exists`. It takes effect at the person's next request: roles are read on every request, for
         *     sessions and tokens alike.
         */
        post: operations["createRoleGrant"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/role-grants/{grantId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        post?: never;
        /**
         * Revoke a role grant, at the person's next request
         * @description A grant of an environment the caller does not administer answers 404. The last environment-wide
         *     Administrator grant of an active person in an environment is never removed: 409
         *     `role_grant.last_administrator` (provisional, M3).
         */
        delete: operations["deleteRoleGrant"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/runs": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Run history and queue
         * @description Filters of the history (CA-015.3). A queued run carries its position and the reason it waits
         *     (CA-015.2). The answer carries `position`, the id of the last event read before the query, for the event
         *     stream to start from (ADR-009). A request marked as background does not renew the session.
         */
        get: operations["listRuns"];
        put?: never;
        /**
         * Trigger a run
         * @description Parameters are validated against the declared types before the run is queued (CA-010.1). The same
         *     `Idempotency-Key` with the same body returns the run already created (CA-017.2). A token restricted to one
         *     flow can trigger only that flow (CA-017.4). Triggering in a production-only installation from the IDE is
         *     refused (CA-026.3). When the flow's overlap policy is `drop` and it already has a run queued or running, no
         *     run is created: the answer is 409 `run.dropped_by_overlap_policy` and the drop is audited as `run.dropped`
         *     (CA-008.5). The priority defaults to the flow's `defaultPriority`.
         */
        post: operations["createRun"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/runs/{runId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** A run */
        get: operations["getRun"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/runs/{runId}/artifacts": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Artifacts of a run
         * @description The files the run's steps produced or kept, including the evidence of a failed attempt such as the page's
         *     screenshot (RF-013, CA-013.3, DEC-131). Names come from the step: render them as text only (T-09).
         */
        get: operations["listRunArtifacts"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/runs/{runId}/cancel": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Request the cancellation of a queued or running run
         * @description A queued run becomes `cancelled` at once. A running run stays `running` with `cancelRequestedAt` set until
         *     its attempts end. Cancelling a run in a final state is a conflict. A developer holds `run.control` only for
         *     the runs they triggered in development (Q-AP.3).
         */
        post: operations["cancelRun"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/runs/{runId}/resume": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Resume a failed run from the step that failed
         * @description The run keeps its id and goes back to `running`, reusing the outputs of the finished steps while they are
         *     inside the retention (CA-009.6). Only a `failed` run can be resumed.
         */
        post: operations["resumeRun"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/runs/{runId}/step-runs": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Step runs of a run, with the attempts
         * @description The read-only diagram of the run detail is built from these and the flow version (DEC-44).
         */
        get: operations["listStepRuns"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/schedules": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Schedules of an environment, with their next fire
         * @description RF-007, CA-007.2: `nextFireAt` is the instant the scheduler fires at, computed once when the schedule is
         *     saved or resumed and after each fire; null when the schedule is paused or a single run has finished. Only the
         *     schedules of flows in folders the caller sees are listed (CA-019.7). Oldest first.
         */
        get: operations["listSchedules"];
        put?: never;
        /**
         * Create a schedule of a flow
         * @description RF-007, DEC-32: the schedule belongs to the environment of its flow and never travels in a promotion package.
         *     Needs `schedule.manage` in the flow's folder. The rule is checked against the published schema
         *     `urn:automatrpa:schema:recurrence:v1` (schemas/recurrence/v1.schema.json, ADR-011) and the parameters
         *     against the flow's active version, as `POST /runs` checks them (CA-010.1): `schedule.recurrence_invalid` or
         *     `params.invalid` with `errors[]`. Audited as `schedule.create` in the same transaction (RF-020). Cookie
         *     authentication needs CSRF.
         */
        post: operations["createSchedule"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/schedules/{scheduleId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * A schedule, with its next fire
         * @description CA-007.2, CA-007.6. 404 when the caller does not see the folder of its flow.
         */
        get: operations["getSchedule"];
        /**
         * Change a schedule
         * @description Replaces the definition; the flow and the status stay (pause and resume have their own operations). An active
         *     schedule gets its next fire computed again from now. Checked as at the creation. With `If-Match`, a stale ETag
         *     is a 412. Audited as `schedule.update` with the rule before and after. Cookie authentication needs CSRF.
         */
        put: operations["replaceSchedule"];
        post?: never;
        /**
         * Delete a schedule
         * @description Its fire history goes with it; its runs stay in the history without a schedule. Audited as `schedule.delete`.
         *     With `If-Match`, a stale ETag is a 412. Cookie authentication needs CSRF.
         */
        delete: operations["deleteSchedule"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/schedules/{scheduleId}/fires": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Fire history of a schedule, missed and skipped fires included
         * @description CA-007.5, DEC-29: one record per nominal time, unique by schedule and time, with its outcome — `run_created`,
         *     `run_created_late` (the latest missed fire, within the tolerance), `dropped_overlap` (CA-007.4),
         *     `missed_ignored` or `skipped_non_business_day` (RF-022). The latest time first.
         */
        get: operations["listScheduleFires"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/schedules/{scheduleId}/pause": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Pause a schedule
         * @description CA-007.6: a paused schedule never fires and has no next fire (`nextFireAt` null, `status` paused). Pausing a
         *     paused schedule changes nothing and is not audited; otherwise audited as `schedule.pause`. Cookie
         *     authentication needs CSRF.
         */
        post: operations["pauseSchedule"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/schedules/{scheduleId}/resume": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Resume a paused schedule
         * @description The next fire is the rule's first time after now; the times that passed while it was paused are not fires and
         *     leave no record. A single run in the past stays without a next fire. Audited as `schedule.resume`. Cookie
         *     authentication needs CSRF.
         */
        post: operations["resumeSchedule"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/schedules/preview": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Next fire times of a recurrence rule
         * @description Lets the interface show the next runs before saving a schedule (CA-007.1, CA-007.2): the same calculator as
         *     the scheduler, from now. The calendar must be one of the environment. Needs `schedule.manage` in some folder of
         *     the environment.
         */
        post: operations["previewSchedule"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/secrets": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Metadata of the secrets
         * @description Names, types, dates and usage. No route ever returns a value (CA-011.1).
         */
        get: operations["listSecrets"];
        put?: never;
        /**
         * Create a secret (the value is write-only)
         * @description The value is read from the request bytes and zeroed after it reaches the vault; the body has at most
         *     64 KiB. Every flow must be authorized separately: the API creates no free list (DEC-138, provisional).
         */
        post: operations["createSecret"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/secrets/{secretId}/flows": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        /**
         * Replace the flows that may receive a secret
         * @description CA-011.3: the whole list, each id a flow of the secret's environment; no wildcard (DEC-138). A step of a
         *     flow outside the list receives no value and fails as a permanent error (`secret_not_authorized`). Each flow
         *     added or taken off is audited as `secret.authorize_flow` or `secret.unauthorize_flow` in the same
         *     transaction. Cookie authentication needs CSRF.
         */
        put: operations["setSecretFlows"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/secrets/{secretId}/value": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        /**
         * Replace the value of a secret
         * @description Flows do not change; the next delivery uses the new revision. Audited without the value.
         */
        put: operations["replaceSecretValue"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/service-accounts": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Service accounts of the installation
         * @description RF-019, DEC-136. Every service account, by name. The caller needs `users.manage` on the whole of some
         *     environment. A service account has no role: each of its tokens carries its own scope.
         */
        get: operations["listServiceAccounts"];
        put?: never;
        /**
         * Create a service account for an external system
         * @description RF-017, RF-019, DEC-136. The name has 2 to 64 lowercase letters, digits, dots, dashes and underscores; a
         *     name in use answers 409 `service_account.exists`.
         */
        post: operations["createServiceAccount"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/service-accounts/{accountId}": {
        parameters: {
            query?: never;
            header?: never;
            path: {
                accountId: string;
            };
            cookie?: never;
        };
        /** One service account */
        get: operations["getServiceAccount"];
        put?: never;
        post?: never;
        /**
         * Remove the account and every token of it
         * @description DEC-136. The caller needs `users.manage` in every environment the account's active tokens reach.
         */
        delete: operations["deleteServiceAccount"];
        options?: never;
        head?: never;
        /**
         * Change the description or disable and enable the account
         * @description DEC-136. A disabled account's tokens are refused from the next request on (CA-019.4). The caller needs
         *     `users.manage` in every environment the account's active tokens reach.
         */
        patch: operations["updateServiceAccount"];
        trace?: never;
    };
    "/service-accounts/{accountId}/tokens": {
        parameters: {
            query?: never;
            header?: never;
            path: {
                accountId: string;
            };
            cookie?: never;
        };
        /** The tokens of an account, revoked ones included, never their values */
        get: operations["listServiceAccountTokens"];
        put?: never;
        /**
         * Issue a token with a scope and an expiry; its value appears only in this answer
         * @description RF-017, CA-017.4, CA-019.5, Q-AP.6, DEC-136. Each scope entry gives one of `run.trigger`, `history.view`,
         *     `data.view` or `metrics.read` in one environment, on one flow (`flowId`), one folder (`folderId`) or, with
         *     neither, the whole environment; the caller needs `users.manage` on the whole of each environment named. The
         *     token expires within 366 days. The value has the form `arp_<prefix>_<secret>`; the core keeps only the
         *     prefix and the SHA-256 of the secret, and the audit record keeps the scope, never the value.
         */
        post: operations["createServiceAccountToken"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/service-accounts/{accountId}/tokens/{tokenId}": {
        parameters: {
            query?: never;
            header?: never;
            path: {
                accountId: string;
                tokenId: string;
            };
            cookie?: never;
        };
        get?: never;
        put?: never;
        post?: never;
        /**
         * Revoke a token, with immediate effect
         * @description CA-019.4, DEC-136. The next request with the token answers 401, and an open event or log stream of it ends
         *     at its next check. The caller needs `users.manage` in every environment of the token's scope. Revoking a
         *     revoked token answers 204 again.
         */
        delete: operations["revokeServiceAccountToken"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/session": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Identity, roles and the CSRF token of the current session */
        get: operations["getSession"];
        put?: never;
        /**
         * Log in and open a browser session
         * @description Sets the session cookie. Repeated failures lock the account (CA-019.3). The first administrator cannot be
         *     created here (CA-019.6). A name that is not a local account logs in through the Active Directory over LDAPS
         *     when the local CLI set one (DEC-137); with the directory down it answers 503 `auth.directory_unavailable`,
         *     and local accounts keep logging in (CA-019.9).
         */
        post: operations["createSession"];
        /** Log out */
        delete: operations["deleteSession"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/session/password": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Change the authenticated local user's password
         * @description Requires the current password, a local identity and CSRF for cookie authentication.
         *     Commits the password change and revocation of all sessions and person tokens of the user
         *     together. The caller must log in again. Never logs either password.
         */
        post: operations["changeOwnPassword"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/session/second-factor": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Start enrolling the caller's optional second factor
         * @description A local person gives the current password and receives a new time-based secret once (RFC 6238: SHA-1,
         *     30 s, 6 digits), as Base32 and as an `otpauth` URI for the authenticator; it is never shown again. The
         *     secret is kept in the vault (ADR-012, DEC-144), and it waits for its first code before the login asks for
         *     it. A second factor already on must be turned off first (409 `auth.second_factor_active`).
         */
        post: operations["startSecondFactor"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/session/second-factor/confirm": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /** Turn the pending second factor on with its first code */
        post: operations["confirmSecondFactor"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/session/second-factor/disable": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Turn the caller's second factor off
         * @description The current password and a code of the moment (only the password while it is still pending).
         */
        post: operations["disableSecondFactor"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/settings": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Settings of an environment
         * @description In M4 only the three retention levels of run data, in days, counted from the end of the run (DEC-79): data
         *     (outputs, tables, logs, artifacts; default 30), detail (step runs and their history; default 90) and summary
         *     (the run in the history; default 365). A key never set answers its default.
         */
        get: operations["listSettings"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/settings/{key}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        /**
         * Change a setting of an environment
         * @description A run's data expiry is fixed when the run ends, so a new data retention applies to the runs that end after
         *     the change; the detail and summary levels are counted at each purge. Audited as `settings.update` with the
         *     values before and after. Cookie authentication needs CSRF.
         */
        put: operations["putSetting"];
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/settings/notifications/mail": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The mail server of the notifications
         * @description Of the whole installation (RF-015, DEC-126), so it needs `settings.manage` on every environment. It holds no
         *     password: the credential is the name of a `username_password` secret of an environment's vault.
         */
        get: operations["getMailSettings"];
        /**
         * Set the mail server of the notifications
         * @description The server is reached only over TLS 1.2 or later, from the first byte (`implicit`) or through a mandatory
         *     `STARTTLS` (RNF-002). Audited as `settings.update` with the host, port, mode and secret name. Cookie
         *     authentication needs CSRF.
         */
        put: operations["putMailSettings"];
        post?: never;
        /**
         * Remove the mail server of the notifications
         * @description Mails then wait in the outbox. Audited as `settings.delete`. Cookie authentication needs CSRF.
         */
        delete: operations["deleteMailSettings"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/state/variables": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * The persistent variables of an environment, with their values
         * @description Flow variables and global ones (RF-028), ordered by scope, flow and name. Values are returned: state never
         *     holds secrets. The caller needs `state.manage` on the whole environment; naming one where it lacks it
         *     answers 403, audited.
         */
        get: operations["listStateVariables"];
        put?: never;
        /**
         * Declare a global variable of an environment, with its writers (provisional, DEC-121)
         * @description Provisional (DEC-121). A global variable is declared by an administrator with its type, first value and
         *     the flows of the environment that may write it (CA-028.4); flow variables are declared by their flow. A
         *     name in use in the environment answers 409 `resource.name_taken`; a writer that is not a flow of the
         *     environment, 422 `state.writer_unknown`; a value not of the type, 422 `state.value_wrong_type`; a value
         *     over 64 KiB in its encoding, 422 `state.value_too_large`.
         */
        post: operations["declareGlobalStateVariable"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/state/variables/{variableId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * One persistent variable, with its value
         * @description A variable of an environment where the caller holds no role answers 404.
         */
        get: operations["getStateVariable"];
        /**
         * Correct the value of a variable by hand, audited (CA-028.6)
         * @description Needs `If-Match` with the `revision` of the variable (412 when stale, 428 when missing). The value must be
         *     of the variable's type (422 `state.value_wrong_type`) and at most 64 KiB in its encoding (422
         *     `state.value_too_large`). `writers` replaces the writers of a global variable. Audited in the same
         *     transaction as `state.variable.correct`, with the variable and its old and new revisions, never the value.
         */
        put: operations["correctStateVariable"];
        post?: never;
        /**
         * Clear a variable, audited
         * @description A flow variable returns to the default its flow declares; a global one is removed with its writers.
         *     `If-Match` is optional; a stale one answers 412. Audited as `state.variable.clear`, never with the value.
         */
        delete: operations["clearStateVariable"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-executions": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Run one step of a flow version alone (IDE)
         * @description RF-025, CA-025.4, DEC-132 (provisional). Runs one step of a version of a flow of the development environment
         *     alone, with `inputs` checked against its step type's manifest or with the inputs captured from `fromStepRun`,
         *     a step run of the same flow and step (which needs `data.view` on that run). The answer is a run of trigger
         *     `ide` whose `isolatedStep` names the step; it runs nothing else of the flow, not even the final action, and
         *     ends as the step ends, with no outputs of its own. A flow outside the development environment answers 403
         *     `run.environment_not_allowed`, so the IDE never uses production agents or credentials (CA-025.3).
         */
        post: operations["createStepExecution"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-runs/{stepRunId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Read a step run and its attempts */
        get: operations["getStepRun"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-type-versions/{versionId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** A step type version with its manifest and files */
        get: operations["getStepTypeVersion"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-type-versions/{versionId}/files": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Files of a step type version */
        get: operations["listStepTypeVersionFiles"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-type-versions/{versionId}/files/{path}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * One file of a step type version
         * @description The bytes as a download (`application/octet-stream`, `nosniff`); never rendered (T-09).
         */
        get: operations["getStepTypeVersionFile"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-types": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * Step types of an environment
         * @description The step types with their versions, oldest first (RF-004).
         */
        get: operations["listStepTypes"];
        put?: never;
        /**
         * Create a step type with its first version
         * @description The body is a ZIP with `manifest.json` (`step-type/v1`) at its root and the step's files. `ide.use` exists
         *     only in development environments, so a step type is published only there (CA-005.4); production gets it
         *     through promotion (RF-027). A manifest whose dependencies or interpreter the catalog lacks is refused with
         *     422 `catalog.dependency_missing`, listing what is missing (CA-024.2). Audited as `step_type.publish`.
         *     Cookie authentication needs CSRF.
         */
        post: operations["createStepType"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-types/{stepTypeId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** A step type with its versions */
        get: operations["getStepType"];
        put?: never;
        post?: never;
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-types/{stepTypeId}/versions": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** Versions of a step type */
        get: operations["listStepTypeVersions"];
        put?: never;
        /**
         * Publish a new version of a step type
         * @description As `POST /step-types`, for a type that exists; the manifest's name must be the type's. A version never
         *     changes: the same version with the same content answers the existing one, with another content 409
         *     `step_type.version_exists`. Cookie authentication needs CSRF.
         */
        post: operations["publishStepTypeVersion"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/step-types/validate": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Validate a manifest and its dependencies against the catalog
         * @description The structural errors of the manifest (ADR-011) and what the catalog lacks for it (CA-024.2), without
         *     publishing. Cookie authentication needs CSRF.
         */
        post: operations["validateStepType"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/tokens": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        /**
         * Authenticate the CLI and issue a person token once
         * @description Uses the same credentials, lockout and login limits as POST /session. The token expires after
         *     12 hours and is never returned again. Bearer requests do not require CSRF.
         */
        post: operations["createPersonToken"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/tokens/{tokenId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        post?: never;
        /** Revoke one of the caller's tokens, at once */
        delete: operations["deleteToken"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/users": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /**
         * List the users of the installation
         * @description Users belong to the installation, not to an environment: the caller needs `users.manage` on the whole of at
         *     least one environment (provisional, M3). Most recent first. Never carries a password or its hash.
         */
        get: operations["listUsers"];
        put?: never;
        /**
         * Create a local user, without any role
         * @description A local account with a password (RF-019). Roles come from `POST /role-grants`. A password outside the
         *     policy answers 422 `auth.password_policy`; a name in use, in any letter case, answers 409
         *     `resource.name_taken`. The password is never returned, audited or kept in the idempotency record: a repeat
         *     with the same key and another password is a 422 `idempotency_key_reused`. Directory (AD) users come from their first login (DEC-137); `PATCH /users/{userId}` changes a person (DEC-156).
         */
        post: operations["createUser"];
        delete?: never;
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
    "/users/{userId}": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        /** One user */
        get: operations["getUser"];
        put?: never;
        post?: never;
        /**
         * Erase a person's personal data
         * @description LGPD, RNF-016, DEC-156. Removes the person's name, login name, mail address, password, directory SID, second
         *     factor, sessions, personal tokens, role grants, directory groups and notification rules. The user stays,
         *     disabled, as `erased-<id>` named "Erased user", because runs and the append-only audit trail refer to it; the
         *     audit records written before keep what they recorded, within their retention. The login name is free again,
         *     and a person of the directory who logs in later is a new user. Same rules as disabling; an erased user is a
         *     404 for every change.
         */
        delete: operations["eraseUser"];
        options?: never;
        head?: never;
        /**
         * Change a person's name, mail address or status
         * @description RNF-016, DEC-156. `disabled` refuses the person's logins, sessions and tokens from the next request and ends
         *     the sessions and personal tokens at once; `active` lets the person in again with the same roles. The caller
         *     needs `users.manage` in every environment where the person holds a role. Nobody disables their own account
         *     (409 `user.self`), and the last environment-wide Administrator of an environment is never disabled (409
         *     `role_grant.last_administrator`). The audit names the fields that changed, never the values of the name or
         *     the address. A person of the directory gets the name of the directory back at the next login.
         */
        patch: operations["updateUser"];
        trace?: never;
    };
    "/users/{userId}/second-factor": {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        get?: never;
        put?: never;
        post?: never;
        /**
         * Turn off the second factor of a person who lost it
         * @description An Administrator turns off a local person's second factor and its secret is deleted from the vault
         *     (DEC-144); the person may enable a new one after logging in with the password. The caller holds
         *     users.manage in every environment where the person has a role (403 otherwise). 404 when the person has none.
         */
        delete: operations["resetSecondFactor"];
        options?: never;
        head?: never;
        patch?: never;
        trace?: never;
    };
}
export type webhooks = Record<string, never>;
export interface components {
    schemas: {
        AllowedDestination: {
            description: string | null;
            host: string;
            port: number;
        };
        Artifact: {
            /** Format: uuid */
            attemptId: string;
            /** Format: uuid */
            id: string;
            /** @enum {string} */
            kind: "file" | "screenshot" | "trace" | "table_export" | "other";
            /** @description Declared by the step; the download is never served with it, except a checked PNG screenshot. */
            mediaType: string;
            /** @description Chosen by the step: untrusted text. Render as text only. */
            name: string;
            /** Format: uuid */
            runId: string;
            sha256: string;
            sizeBytes: number;
            /** Format: uuid */
            stepRunId?: string | null;
        };
        Attempt: {
            /** @description Agent name. */
            agent?: string;
            /** Format: date-time */
            dispatchedAt?: string;
            /** @description DEC-161: the error recorded for the attempt, already masked (CA-003.6); untrusted text, shown as text (T-09). Only in `GET /attempts/{attemptId}`, and null without `data.view` on the run, once its data is erased, or when the attempt recorded no error. */
            error?: null | {
                category: string;
                message: string;
            };
            failureCategory?: components["schemas"]["FailureCategory"] | null;
            /** Format: date-time */
            finishedAt?: string | null;
            /** Format: uuid */
            id: string;
            number?: number | null;
            /** @description Results that arrived after the attempt was reassigned (DEC-59, CA-015.7). */
            rejectedResults?: {
                /** @enum {string} */
                reason: "obsolete" | "wrong_agent" | "wrong_state";
                /** Format: date-time */
                receivedAt: string;
            }[];
            /** Format: date-time */
            startedAt?: string | null;
            state: components["schemas"]["AttemptState"];
            version: number;
        };
        /** @enum {string} */
        AttemptState: "dispatched" | "running" | "succeeded" | "failed" | "cancelled" | "refused";
        AuditEvent: {
            action: string;
            actor: {
                id?: string | null;
                /** @enum {string} */
                kind: "user" | "service_account" | "system" | "os_user" | "agent";
                label: string;
            };
            at: string;
            correlationId?: string | null;
            detail: {
                [key: string]: unknown;
            };
            environment?: string | null;
            hash: string;
            id: number;
            previousHash?: string | null;
            /** @enum {string} */
            result: "allowed" | "denied" | "failed";
            /** @enum {string} */
            source: "ui" | "api" | "cli" | "agent" | "system";
            sourceAddress?: string | null;
            target?: {
                id?: string | null;
                kind?: string | null;
                label?: string | null;
            } | null;
        };
        AuditEventList: {
            items: components["schemas"]["AuditEvent"][];
            page: components["schemas"]["PageInfo"];
        };
        Calendar: components["schemas"]["CalendarSummary"] & {
            holidays: components["schemas"]["Holiday"][];
        };
        CalendarList: {
            items: components["schemas"]["CalendarSummary"][];
        };
        /** @description How schedules and flow expressions name the calendar, for example `br-national`. */
        CalendarName: string;
        CalendarSeed: {
            fromYear: number;
            /**
             * @description Also add Carnival Monday and Tuesday and Corpus Christi.
             * @default false
             */
            optionalDaysOff: boolean;
            /** @description At most 50 years from fromYear, inclusive. */
            toYear: number;
        };
        CalendarSummary: {
            businessDays: components["schemas"]["Weekday"][];
            environment: string;
            holidayCount: number;
            /** Format: uuid */
            id: string;
            name: components["schemas"]["CalendarName"];
            /** Format: date-time */
            updatedAt: string;
            version: number;
        };
        CalendarUpdate: {
            /** @description Monday to Friday when omitted; an empty list makes no day a business day. */
            businessDays?: components["schemas"]["Weekday"][];
            name: components["schemas"]["CalendarName"];
        };
        CatalogEntry: {
            /** Format: date-time */
            approvedAt: string;
            /** @description The operating-system user who homologated it. */
            approvedBy: string;
            /** @description Ids of the entries of its resolved closure (CA-024.7). */
            dependsOn: string[];
            id: string;
            /** @enum {string} */
            kind: "library" | "python" | "browser";
            license?: string | null;
            /** @description Normalized (PEP 503) for libraries. */
            name: string;
            sha256: string;
            source?: string | null;
            /** @enum {string} */
            sourceKind: "repository" | "local_package";
            version: string;
            vulnerabilities: components["schemas"]["CatalogVulnerability"][];
        };
        CatalogEntryList: {
            items: components["schemas"]["CatalogEntry"][];
        };
        CatalogVulnerability: {
            advisoryId: string;
            /** Format: date-time */
            foundAt: string;
            severity: string;
            source: string;
            /** @description Text of the vulnerability base; render as text. */
            summary?: string | null;
        };
        ConfigValue: {
            description?: string | null;
            environment: string;
            name: string;
            /** Format: date-time */
            updatedAt: string;
            updatedBy: string;
            /** @description Any JSON value of at most 64 KiB, read by flows as `config.<name>`. */
            value: unknown;
            version: number;
        };
        ConfigValueList: {
            items: components["schemas"]["ConfigValue"][];
        };
        ConfigValueUpdate: {
            description?: string | null;
            /** @description Any JSON value but null, of at most 64 KiB. */
            value: unknown;
        };
        /**
         * @description A validation error with its place (CA-001.2). The message comes from the platform catalog in the language
         *     of the caller, never from a library (ADR-011).
         */
        Diagnostic: {
            /** @description For example S002 (structure) or V004 (types). */
            code: string;
            column?: number;
            file?: string;
            line?: number;
            message: string;
            /** @description For example steps[0].retry.max. */
            path?: string;
        };
        /** @enum {string} */
        EnvironmentName: "production" | "development";
        /**
         * @description A small notice. It never carries outputs, parameters, variable values or secrets (ADR-009). Apply it to
         *     the cache only when `version` is greater than the cached one; the state itself comes from the API.
         */
        EventNotice: {
            /** Format: date-time */
            at: string;
            environment?: components["schemas"]["EnvironmentName"];
            /** Format: uuid */
            flowId?: string | null;
            /** Format: uuid */
            folderId?: string | null;
            /** @description Previous state (CA-023.2). */
            from?: string | null;
            /**
             * Format: uuid
             * @description Id of the resource.
             */
            id?: string;
            /** Format: uuid */
            runId?: string | null;
            /** @description New state. */
            to?: string;
            type: components["schemas"]["EventType"];
            /** @description Version of the resource after the change. */
            version?: number;
        };
        /** @enum {string} */
        EventType: "run.state" | "step.state" | "attempt.state" | "queue.changed" | "agent.state" | "reset" | "session-expired";
        /** @enum {string} */
        FailureCategory: "transient" | "timeout" | "permanent" | "interrupted" | "internal";
        Flow: {
            activeVersion?: components["schemas"]["FlowVersionSummary"] | null;
            /** Format: date-time */
            archivedAt?: string | null;
            description?: string | null;
            environment: components["schemas"]["EnvironmentName"];
            /** Format: uuid */
            folderId: string;
            /** Format: uuid */
            id: string;
            key: string;
            settings?: components["schemas"]["FlowSettings"];
            /** @description Resource version, also the ETag. */
            version: number;
        };
        FlowCreate: {
            content: string;
            environment?: components["schemas"]["EnvironmentName"];
            /** Format: uuid */
            folderId: string;
            message?: string;
        };
        FlowNotifications: {
            rules: {
                displayName: string | null;
                event: components["schemas"]["NotificationEvent"];
                /** @description Whether the user has an address; a user without one gets no mail. */
                hasEmail: boolean;
                /** Format: uuid */
                userId: string;
                username: string | null;
            }[];
        };
        FlowNotificationsUpdate: {
            rules: {
                event: components["schemas"]["NotificationEvent"];
                /** Format: uuid */
                userId: string;
            }[];
        };
        FlowPage: {
            items: components["schemas"]["Flow"][];
            page: components["schemas"]["PageInfo"];
        };
        FlowSettings: {
            defaultPriority?: components["schemas"]["Priority"];
            maxConcurrentRuns?: number | null;
            maxQueueWaitMs?: number | null;
            /** @enum {string} */
            overlapPolicy?: "allow" | "queue" | "drop";
        };
        /** @description Every field is optional; one left out takes its default (null, `queue`, null, `normal`). */
        FlowSettingsUpdate: {
            defaultPriority?: components["schemas"]["Priority"];
            /** @description Most runs of the flow at once under `allow`; null for no limit of the flow. */
            maxConcurrentRuns?: number | null;
            /** @description A queued run that waits longer ends as `expired` (CA-008.6). */
            maxQueueWaitMs?: number | null;
            /**
             * @default queue
             * @enum {string}
             */
            overlapPolicy: "allow" | "queue" | "drop";
        };
        FlowValidate: {
            content: string;
            environment?: components["schemas"]["EnvironmentName"];
            fileName?: string;
        };
        FlowVersion: components["schemas"]["FlowVersionSummary"] & {
            /** @description Normalized text of the flow file (UTF-8, LF). Omitted in lists. */
            content?: string;
            /** Format: uuid */
            flowId?: string;
            message?: string | null;
        };
        FlowVersionCreate: {
            content: string;
            message?: string;
        };
        FlowVersionPage: {
            items: components["schemas"]["FlowVersionSummary"][];
            page: components["schemas"]["PageInfo"];
        };
        FlowVersionSummary: {
            contentHash: string;
            /** Format: date-time */
            createdAt: string;
            createdBy?: string;
            /** Format: uuid */
            id: string;
            number: number;
            /** @enum {string} */
            origin?: "ide" | "sdk" | "cli" | "api" | "promotion";
        };
        Folder: {
            environment: components["schemas"]["EnvironmentName"];
            /** Format: uuid */
            id: string;
            name: string;
        };
        FolderList: {
            items: components["schemas"]["Folder"][];
        };
        Health: {
            /** Format: date-time */
            checkedAt: string;
            core: {
                /** @enum {string} */
                status?: "up";
            };
            database: {
                /** @enum {string} */
                status?: "up" | "down";
            };
            environments: {
                agents: {
                    connected?: number;
                    disconnected?: number;
                    draining?: number;
                    lost?: number;
                    /** @description Slots of the connected agents that take new attempts. */
                    slots?: number;
                };
                environment: components["schemas"]["EnvironmentName"];
                /** @enum {string} */
                status: "up" | "degraded";
            }[];
            notifications: {
                failed?: number | null;
                mailConfigured?: boolean;
                /** Format: date-time */
                oldestPendingAt?: string | null;
                pending?: number | null;
                /** @enum {string} */
                status?: "up" | "degraded" | "unknown";
            };
            /** @enum {string} */
            status: "up" | "degraded" | "down";
            version: string;
        };
        Holiday: {
            /** @description A local date, YYYY-MM-DD, from 1900 to 2199. */
            date: string;
            name: string;
        };
        HolidayList: {
            items: components["schemas"]["Holiday"][];
            version: number;
        };
        HolidayListUpdate: {
            items: components["schemas"]["Holiday"][];
        };
        HolidayMerge: {
            added: number;
            calendar: components["schemas"]["Calendar"];
            /** @description Dates the calendar had, unchanged. */
            kept: number;
            /** @description Dates the calendar had, renamed by the file. */
            updated: number;
        };
        Installation: {
            /** @example v1 */
            apiVersion: string;
            environments: components["schemas"]["EnvironmentName"][];
            /** @example pt-BR */
            locale?: string;
            /** @enum {string} */
            mode: "production" | "development" | "mixed";
            name?: string;
            productVersion: string;
        };
        IssuedServiceToken: components["schemas"]["ServiceToken"] & {
            /** @description arp_<prefix>_<secret>; shown only here. */
            value: string;
        };
        Liveness: {
            /** @enum {string} */
            status: "ok";
        };
        /** @enum {string} */
        LogLevel: "debug" | "info" | "warning" | "error";
        LogLine: {
            /** Format: date-time */
            at: string;
            fields?: {
                [key: string]: unknown;
            } | null;
            level: components["schemas"]["LogLevel"];
            /** @description Untrusted text. Render as text only. */
            message: string;
            seq: number;
            /** @enum {string} */
            source: "step" | "stdout" | "stderr" | "agent" | "core";
            truncated?: boolean;
        };
        LogPage: {
            items: components["schemas"]["LogLine"][];
            /** @description `seq` of the last line returned; use it as `after`. */
            position: number;
        };
        MailSettings: {
            credential?: {
                environment: string;
                secret: string;
            } | null;
            /** @description DNS name of the SMTP server, checked against its certificate. */
            host: string;
            port: number;
            /** @description https address of the web UI, used in the run links of the mails. */
            runLinkBase: string;
            sender: string;
            /** @enum {string} */
            tls: "starttls" | "implicit";
        };
        NetworkAllowlist: {
            digest: string;
            environment: string;
            items: components["schemas"]["AllowedDestination"][];
        };
        NetworkAllowlistUpdate: {
            items: {
                description?: string | null;
                /** @description A DNS name or an IP address; stored in lower case or canonical form. */
                host: string;
                port: number;
            }[];
        };
        NewCalendar: components["schemas"]["CalendarUpdate"] & {
            holidays?: components["schemas"]["Holiday"][];
        };
        /** @description Provisional (DEC-121). */
        NewGlobalStateVariable: {
            /** @description Required in mixed mode; implied otherwise. */
            environment?: components["schemas"]["EnvironmentName"];
            name: string;
            /** @enum {string} */
            scope: "global";
            /** @description A type of the flow format, such as decimal or list<int>. */
            type: string;
            /** @description The first value, of the type; omitted or null means never written. */
            value?: unknown;
            /** @description Flows of the environment that may write it. */
            writers?: string[];
        };
        /**
         * @description Exactly one of `userId` (a person) and `groupSid` (a directory group, DEC-137: its members hold the role from
         *     their next login, CA-019.8).
         */
        NewRoleGrant: {
            /** @description Required in mixed mode; implied otherwise. */
            environment?: components["schemas"]["EnvironmentName"];
            /**
             * Format: uuid
             * @description Omitted or null: the whole environment.
             */
            folderId?: string | null;
            groupSid?: string;
            role: components["schemas"]["Role"];
            /** Format: uuid */
            userId?: string;
        };
        NewServiceAccount: {
            description?: string | null;
            name: string;
        };
        NewServiceToken: {
            /** Format: date-time */
            expiresAt: string;
            name: string;
            scopes: components["schemas"]["TokenScope"][];
        };
        NewUser: {
            /**
             * @description Stored trimmed of leading and trailing white space; it must not be only white space. Control characters and
             *     bidirectional embeddings, overrides and isolates (U+202A to U+202E, U+2066 to U+2069) are refused (422).
             */
            displayName: string;
            /** @description The address notifications go to (RF-015, DEC-43); a plain address, without a display name. */
            email?: string | null;
            /**
             * Format: password
             * @description Provisional policy (DEC-99, DEC-100); never returned or audited.
             */
            password: string;
            /** @description Unique in any letter case. */
            username: string;
        };
        /**
         * @description With a calendar, what a fire on a non-business day does (RF-022); skip when the calendar is given without it.
         * @enum {string|null}
         */
        NonBusinessDayPolicy: "skip" | "previous" | "next" | null;
        /** @enum {string} */
        NotificationEvent: "run_failed" | "run_expired" | "schedule_missed";
        PageInfo: {
            limit: number;
            nextCursor?: string | null;
        };
        PasswordChange: {
            /** Format: password */
            currentPassword: string;
            /** Format: password */
            newPassword: string;
        };
        PersonToken: {
            /** Format: date-time */
            expiresAt: string;
            /**
             * Format: uuid
             * @description The token id, for DELETE /tokens/{tokenId}.
             */
            id: string;
            /** @description Random 8-byte lookup prefix and 32-byte secret. Shown once; only a hash is stored. */
            token: string;
        };
        /** @enum {string} */
        Priority: "high" | "normal" | "low";
        /** @description RFC 9457 problem details. Never carries a stack trace or an internal path (CA-017.3). */
        Problem: {
            /** @description Stable machine code, for example `run.not_resumable`. */
            code: string;
            correlationId: string;
            detail?: string;
            /** @description Diagnostics of a refused document, or the fields of a refused parameter. */
            errors?: components["schemas"]["Diagnostic"][];
            status: number;
            title: string;
            /** @description Stable URI-like identifier of the kind of problem. */
            type: string;
        };
        PromotionKey: {
            /** Format: date-time */
            createdAt: string;
            installationId?: string | null;
            keyId: string;
            /** @description cng, tpm, or dev-file on the Linux development platform */
            provider: string;
        };
        PromotionNote: {
            note?: string;
        };
        PromotionOrigins: {
            items: {
                /** Format: date-time */
                addedAt?: string;
                addedBy?: string;
                installationId: string;
                keys: {
                    active: boolean;
                    keyId: string;
                }[];
                name: string;
            }[];
        };
        PromotionPackageImport: {
            contentHash: string;
            flowKey: string;
            /** @description sha256: and the hex of the signing public key */
            keyId: string;
            origin?: {
                installationId?: string;
                name?: string;
            };
            /** @enum {string} */
            outcome: "imported" | "already_imported";
            /** Format: uuid */
            packageId: string;
            /** Format: uuid */
            promotionId?: string | null;
            /** Format: uuid */
            targetFlowId: string;
            /** Format: uuid */
            targetVersionId: string;
            versionNumber: number;
        };
        /** @description A promotion request with the RF-027 checks of the request or of the decision. */
        PromotionRequest: {
            contentHash?: string | null;
            /** Format: date-time */
            decidedAt?: string | null;
            decidedBy?: string | null;
            flowKey?: string | null;
            /** Format: uuid */
            id: string;
            note?: string | null;
            /** Format: date-time */
            requestedAt?: string;
            /** @description The user id of the requester. */
            requestedBy?: string;
            /** @description Whether self-approval is on; the interface warns while it is, recommending to turn it off (P-04). */
            selfApprovalAllowed?: boolean;
            selfApproved?: boolean | null;
            sourceEnvironment?: string | null;
            /** Format: uuid */
            sourceFlowId?: string | null;
            /** Format: uuid */
            sourceVersionId?: string | null;
            /** @enum {string} */
            status: "pending" | "approved" | "rejected" | "withdrawn";
            targetEnvironment?: string | null;
            /** Format: uuid */
            targetFlowId?: string | null;
            /** Format: uuid */
            targetVersionId?: string | null;
            /** @description What was checked; `ok` is false only in a refused answer, which is not recorded. */
            validation?: {
                contentHash?: string;
                credentials?: string[];
                ok?: boolean;
                stepTypes?: {
                    contentHash?: string;
                    /** @description Production lacked it, so the approval copies it. */
                    copied?: boolean;
                    name?: string;
                    version?: string;
                }[];
                subflows?: string[];
            } | null;
            version: number;
            versionNumber?: number | null;
        };
        /**
         * @description The recurrence rule of RF-007 and RF-022, defined by the published schema
         *     `urn:automatrpa:schema:recurrence:v1` (schemas/recurrence/v1.schema.json). Exactly one member names the kind:
         *     `daily`, `weekly`, `monthly` (by `days`, negative from the end, or by `businessDays` of the calendar),
         *     `once` (a local date and time) or `cron` (five fields); `businessDaysOnly` keeps only the business days.
         *     Times are local `HH:MM` in the schedule's zone: a time that does not exist when summer time starts fires at
         *     the first valid instant after it, and a repeated time fires once (CA-007.3).
         * @example {
         *       "daily": {
         *         "every": {
         *           "minutes": 15,
         *           "from": "08:00",
         *           "to": "18:00"
         *         }
         *       }
         *     }
         * @example {
         *       "monthly": {
         *         "businessDays": [
         *           5
         *         ],
         *         "at": [
         *           "06:00"
         *         ]
         *       }
         *     }
         */
        Recurrence: {
            [key: string]: unknown;
        };
        /** @enum {string} */
        Role: "administrator" | "developer" | "approver" | "operator" | "reader" | "auditor";
        /**
         * @description A role of a person, or of a directory group (DEC-36, DEC-137), in an environment and, optionally, one folder
         *     of it (RF-019, DEC-37). Exactly one of `userId` and `groupSid` is set.
         */
        RoleGrant: {
            environment: components["schemas"]["EnvironmentName"];
            /**
             * Format: uuid
             * @description Null: the whole environment.
             */
            folderId: string | null;
            /** Format: date-time */
            grantedAt: string;
            /** @description The id of the user who granted it, or the operating-system user of the initial setup. */
            grantedBy: string;
            /** @description The SID of the directory group, for a grant to a group. */
            groupSid?: string | null;
            /** Format: uuid */
            id: string;
            role: components["schemas"]["Role"];
            /** Format: uuid */
            userId: string | null;
        };
        RoleGrantList: {
            items: components["schemas"]["RoleGrant"][];
            page: components["schemas"]["PageInfo"];
        };
        Run: {
            artifacts?: {
                bytes?: number;
                count?: number;
            };
            /** Format: date-time */
            cancelRequestedAt?: string | null;
            /** Format: date-time */
            dataExpiresAt?: string | null;
            dataPurged?: boolean;
            environment: components["schemas"]["EnvironmentName"];
            failureCategory?: components["schemas"]["FailureCategory"] | null;
            /** Format: date-time */
            finishedAt?: string | null;
            flow: {
                /** Format: uuid */
                id: string;
                key: string;
            };
            flowVersion: {
                /** Format: uuid */
                id: string;
                number: number;
            };
            /** Format: uuid */
            id: string;
            /** @description The step a run of the IDE ran alone (CA-025.4, DEC-132); null for a run of the whole flow. */
            isolatedStep?: string | null;
            /** Format: uuid */
            parentStepRunId?: string | null;
            priority: components["schemas"]["Priority"];
            /** @description Present while the run is queued (CA-015.2). */
            queue?: null | {
                position: number;
                /** @enum {string} */
                reason: "waiting_global_limit" | "waiting_flow_limit" | "waiting_slot" | "missing_capability" | "no_agent";
            };
            /** Format: date-time */
            requestedAt: string;
            resumeCount?: number;
            /** Format: uuid */
            retryOfRunId?: string | null;
            /** Format: uuid */
            scheduleId?: string | null;
            /** Format: date-time */
            startedAt?: string | null;
            state: components["schemas"]["RunState"];
            /** @description Label of who or what triggered the run. */
            triggeredBy?: string;
            triggerKind: components["schemas"]["TriggerKind"];
            version: number;
        };
        RunCreate: {
            /** @description The flow by id, or by key in an environment. */
            flow: {
                environment?: components["schemas"]["EnvironmentName"];
                /** Format: uuid */
                id?: string;
                key?: string;
            };
            parameters?: {
                [key: string]: unknown;
            };
            priority?: components["schemas"]["Priority"];
            /** @description A specific version. Allowed only in the development environment; elsewhere the active version runs. */
            version?: number;
        };
        RunPage: {
            items: components["schemas"]["Run"][];
            page: components["schemas"]["PageInfo"];
            /** @description Id of the last event read before this query (ADR-009). */
            position: string;
        };
        /** @enum {string} */
        RunState: "queued" | "running" | "succeeded" | "failed" | "cancelled" | "expired";
        Schedule: {
            /** Format: uuid */
            calendarId?: string | null;
            /** Format: date-time */
            createdAt: string;
            createdBy: string;
            environment: components["schemas"]["EnvironmentName"];
            /** Format: uuid */
            flowId: string;
            flowKey: string;
            /** Format: uuid */
            id: string;
            /**
             * Format: date-time
             * @description The latest nominal time the scheduler handled, whatever its outcome.
             */
            lastFireAt?: string | null;
            missedFireToleranceMs: number;
            name: string;
            /**
             * Format: date-time
             * @description The next fire, the instant the scheduler fires at (CA-007.2); null when paused or finished (CA-007.6).
             */
            nextFireAt: string | null;
            /** @description The next fire in the schedule's zone, with its offset. */
            nextFireLocal?: string | null;
            nonBusinessDayPolicy?: components["schemas"]["NonBusinessDayPolicy"];
            parameters: {
                [key: string]: unknown;
            };
            recurrence: components["schemas"]["Recurrence"];
            /** @enum {string} */
            status: "active" | "paused";
            timeZone: string;
            /** Format: date-time */
            updatedAt: string;
            /** @description Version of the definition and the status, also the ETag; a fire does not change it. */
            version: number;
        };
        ScheduleCreate: {
            /** Format: uuid */
            calendarId?: string | null;
            /** Format: uuid */
            flowId: string;
            /** @default 0 */
            missedFireToleranceMs: number;
            name: string;
            nonBusinessDayPolicy?: components["schemas"]["NonBusinessDayPolicy"];
            parameters?: {
                [key: string]: unknown;
            };
            recurrence: components["schemas"]["Recurrence"];
            /**
             * @default active
             * @enum {string}
             */
            status: "active" | "paused";
            /** @example America/Sao_Paulo */
            timeZone: string;
        };
        ScheduleFire: {
            /**
             * Format: date-time
             * @description The nominal time.
             */
            dueAt: string;
            /** @description The nominal time in the schedule's zone, with its offset. */
            dueLocal?: string | null;
            /**
             * Format: date-time
             * @description When the scheduler handled it.
             */
            firedAt: string;
            /** Format: uuid */
            id: string;
            /** @enum {string} */
            outcome: "run_created" | "run_created_late" | "dropped_overlap" | "missed_ignored" | "skipped_non_business_day";
            /** Format: uuid */
            runId?: string | null;
        };
        ScheduleFirePage: {
            items: components["schemas"]["ScheduleFire"][];
            page: components["schemas"]["PageInfo"];
        };
        SchedulePage: {
            items: components["schemas"]["Schedule"][];
            page: components["schemas"]["PageInfo"];
        };
        SchedulePreview: {
            fires: {
                /** Format: date-time */
                at: string;
                /** @description Local time with the offset of the schedule time zone. */
                local: string;
            }[];
        };
        SchedulePreviewRequest: {
            /** Format: uuid */
            calendarId?: string | null;
            /** @default 10 */
            count: number;
            nonBusinessDayPolicy?: components["schemas"]["NonBusinessDayPolicy"];
            recurrence: components["schemas"]["Recurrence"];
            /** @example America/Sao_Paulo */
            timeZone: string;
        };
        ScheduleUpdate: {
            /**
             * Format: uuid
             * @description A calendar of the flow's environment (RF-022).
             */
            calendarId?: string | null;
            /**
             * Format: uuid
             * @description Optional on a change, and then the same: a schedule keeps its flow.
             */
            flowId?: string;
            /**
             * @description How late the latest missed fire still runs, as run_created_late (DEC-29).
             * @default 0
             */
            missedFireToleranceMs: number;
            name: string;
            nonBusinessDayPolicy?: components["schemas"]["NonBusinessDayPolicy"];
            /** @description The parameters of every run, checked against the active version (CA-010.1). */
            parameters?: {
                [key: string]: unknown;
            };
            recurrence: components["schemas"]["Recurrence"];
            /** @description IANA zone name (RNF-007)., example: America/Sao_Paulo */
            timeZone: string;
        };
        /** @description Metadata only. There is no field that holds the value (CA-011.1). */
        Secret: {
            allFlowsAllowed?: boolean;
            /** Format: date-time */
            createdAt?: string;
            description?: string | null;
            environment?: components["schemas"]["EnvironmentName"];
            /** Format: uuid */
            id: string;
            name: string;
            /** Format: date-time */
            replacedAt?: string | null;
            revision: number;
            /** @enum {string} */
            type: "username_password" | "token" | "certificate" | "ssh_key" | "oauth_client" | "generic";
        };
        SecretCreate: {
            description?: string;
            environment?: components["schemas"]["EnvironmentName"];
            name: string;
            /** @enum {string} */
            type: "username_password" | "token" | "certificate" | "ssh_key" | "oauth_client" | "generic";
            value: components["schemas"]["SecretValue"];
        };
        SecretFlows: {
            flows: string[];
            /** Format: uuid */
            secretId: string;
        };
        SecretFlowsUpdate: {
            flows: string[];
        };
        SecretPage: {
            items: components["schemas"]["Secret"][];
            page: components["schemas"]["PageInfo"];
        };
        /** @description Write-only. The fields depend on the secret type. */
        SecretValue: {
            [key: string]: unknown;
        };
        ServiceAccount: {
            /** Format: date-time */
            createdAt: string;
            createdBy: string;
            description?: string | null;
            /** Format: uuid */
            id: string;
            name: string;
            /** @enum {string} */
            status: "active" | "disabled";
            /** Format: int64 */
            version: number;
        };
        ServiceAccountChange: {
            description?: string | null;
            /** @enum {string} */
            status?: "active" | "disabled";
        };
        ServiceAccountList: {
            items: components["schemas"]["ServiceAccount"][];
        };
        ServiceToken: {
            /** Format: date-time */
            createdAt: string;
            createdBy: string;
            /** Format: date-time */
            expiresAt: string;
            /** Format: uuid */
            id: string;
            /** Format: date-time */
            lastUsedAt?: string | null;
            name: string;
            prefix: string;
            /** Format: date-time */
            revokedAt?: string | null;
            scopes: components["schemas"]["TokenScope"][];
        };
        ServiceTokenList: {
            items: components["schemas"]["ServiceToken"][];
        };
        Session: {
            csrfToken: string;
            /** Format: date-time */
            expiresAt: string;
            /**
             * Format: int64
             * @description Idle time after which the session ends; each request that is not a background one (X-Arp-Background) renews it. The interface warns before it ends (WCAG 2.2.1, DEC-158).
             */
            idleTimeoutMs?: number;
            roles: {
                environment: components["schemas"]["EnvironmentName"];
                /** Format: uuid */
                folderId?: string | null;
                /** @enum {string} */
                role: "administrator" | "developer" | "approver" | "operator" | "reader" | "auditor";
            }[];
            /**
             * @description The state of a local person's second factor (DEC-144); null for a person of the directory.
             * @enum {string|null}
             */
            secondFactor?: "none" | "pending" | "active" | null;
            user: {
                displayName: string;
                /** Format: uuid */
                id: string;
                username: string;
            };
        };
        SessionLogin: {
            /** @description Time-based code when the second factor is on (DEC-144); without it such a login answers 401 auth.second_factor_required. */
            otp?: string;
            /** Format: password */
            password: string;
            username: string;
        };
        Setting: {
            /** @enum {string} */
            key: "retention.data_days" | "retention.detail_days" | "retention.summary_days";
            value: number;
        };
        SettingList: {
            items: components["schemas"]["Setting"][];
        };
        SettingUpdate: {
            value: number;
        };
        /**
         * @description A persistent variable (RF-028). Its value is in the value encoding of the step contract (decimal as text,
         *     datetime as RFC 3339); null before the first write. State never holds secrets.
         */
        StateVariable: {
            environment: components["schemas"]["EnvironmentName"];
            /**
             * Format: uuid
             * @description The flow of a flow variable; null for a global one.
             */
            flowId: string | null;
            /** Format: uuid */
            id: string;
            name: string;
            /** @description Grows at every write; the `ETag` of the variable. */
            revision: number;
            /** @enum {string} */
            scope: "flow" | "global";
            /** @description A type of the flow format, such as decimal or list<int>. */
            type: string;
            /** Format: date-time */
            updatedAt: string;
            /** @description Who wrote it last: `step_run:<id>` or `user:<id>`. */
            updatedBy: string;
            /** @description The current value, of the variable's type. */
            value: unknown;
            /** @description The flows that may write a global variable (CA-028.4); empty for a flow variable. */
            writers: string[];
        };
        StateVariableCorrection: {
            /** @description The new value, of the variable's type; null means never written. */
            value: unknown;
            /** @description Only for a global variable; replaces its writers. */
            writers?: string[];
        };
        StateVariableList: {
            items: components["schemas"]["StateVariable"][];
        };
        StepRun: {
            attempts?: components["schemas"]["Attempt"][];
            attemptsUsed?: number;
            /** Format: uuid */
            childRunId?: string | null;
            failureCategory?: components["schemas"]["FailureCategory"] | null;
            /** Format: date-time */
            finishedAt?: string | null;
            /** Format: uuid */
            id: string;
            iterationPath?: string;
            /** @enum {string} */
            kind: "step" | "choose" | "parallel" | "foreach" | "try" | "stop" | "subflow" | "finally";
            maxAttempts?: number;
            /** Format: date-time */
            nextAttemptAt?: string | null;
            nodeId: string;
            /** Format: uuid */
            parentStepRunId?: string | null;
            /** @enum {string|null} */
            pendingReason?: "waiting_dependencies" | "waiting_slot" | "missing_capability" | null;
            /** Format: date-time */
            startedAt?: string | null;
            state: components["schemas"]["StepRunState"];
            stepType?: null | {
                name?: string;
                version?: string;
            };
            version: number;
        };
        StepRunList: {
            items: components["schemas"]["StepRun"][];
            position?: string;
        };
        /** @enum {string} */
        StepRunState: "pending" | "running" | "waiting_retry" | "succeeded" | "failed" | "skipped" | "cancelled";
        StepType: {
            /** Format: date-time */
            createdAt: string;
            description?: string | null;
            environment: string;
            id: string;
            name: string;
            /** @enum {string} */
            origin: "standard" | "custom";
            versions: components["schemas"]["StepTypeVersionSummary"][];
        };
        StepTypeFile: {
            path: string;
            sha256: string;
            /** Format: int64 */
            sizeBytes: number;
        };
        StepTypeFileList: {
            items: components["schemas"]["StepTypeFile"][];
        };
        StepTypeList: {
            items: components["schemas"]["StepType"][];
        };
        StepTypeValidation: {
            errors: {
                code: string;
                message: string;
                path: string;
            }[];
            /** @description What the catalog lacks (CA-024.2), as name==version or python x.y. */
            missing: string[];
            valid: boolean;
        };
        StepTypeVersion: {
            contentHash: string;
            /** Format: date-time */
            createdAt: string;
            createdBy: string;
            files: components["schemas"]["StepTypeFile"][];
            id: string;
            /** @description The step-type/v1 manifest. */
            manifest: Record<string, never>;
            name: string;
            stepTypeId: string;
            version: string;
        };
        StepTypeVersionSummary: {
            contentHash: string;
            /** Format: date-time */
            createdAt: string;
            createdBy: string;
            id: string;
            version: string;
        };
        StepTypeVersionSummaryList: {
            items: components["schemas"]["StepTypeVersionSummary"][];
        };
        TokenScope: {
            environment: components["schemas"]["EnvironmentName"];
            /** Format: uuid */
            flowId?: string | null;
            /** Format: uuid */
            folderId?: string | null;
            /** @enum {string} */
            permission: "run.trigger" | "history.view" | "data.view" | "metrics.read";
        };
        /** @enum {string} */
        TriggerKind: "manual" | "schedule" | "api" | "subflow" | "retry_run" | "ide";
        /** @description A person's account (RF-019). There is no field that holds the password or its hash. */
        User: {
            /** Format: date-time */
            createdAt: string;
            displayName: string;
            /** @description The address notifications go to (RF-015, DEC-43). */
            email?: string | null;
            /** Format: uuid */
            id: string;
            /** @enum {string} */
            kind: "local" | "directory";
            /** Format: date-time */
            lastLoginAt: string | null;
            /** @enum {string} */
            status: "active" | "disabled";
            username: string;
            /** @description The `ETag` of the user. */
            version: number;
        };
        UserList: {
            items: components["schemas"]["User"][];
            page: components["schemas"]["PageInfo"];
        };
        UserUpdate: {
            /** @description The same rules as at creation. */
            displayName?: string;
            /** @description A plain address, or null to remove it. */
            email?: string | null;
            /** @enum {string} */
            status?: "active" | "disabled";
        };
        ValidationResult: {
            /** @description Hash the content would have as a version (CA-025.6). */
            contentHash?: string | null;
            diagnostics: components["schemas"]["Diagnostic"][];
            valid: boolean;
        };
        /** @enum {string} */
        Weekday: "monday" | "tuesday" | "wednesday" | "thursday" | "friday" | "saturday" | "sunday";
    };
    responses: {
        /** @description The state of the resource does not allow the operation, or the name is taken. */
        Conflict: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /**
         * @description Authenticated but not allowed on this resource (RF-019). A resource outside the caller's folders answers
         *     404, not 403, so its existence is not revealed (CA-019.7). Every refusal is audited.
         */
        Forbidden: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description Parameters or content refused, with the diagnostics (CA-001.2, CA-010.1). */
        Invalid: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description Account locked after failed attempts (CA-019.3). */
        Locked: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description Maintenance mode; no operation is dispatched. Code installation.maintenance. */
        Maintenance: {
            headers: {
                "Retry-After"?: number;
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description The body is not a JSON object; request.malformed. */
        Malformed: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description No such resource, or not visible to the caller. */
        NotFound: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description The `If-Match` version is stale. */
        PreconditionFailed: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description Required If-Match header missing; precondition.required. */
        PreconditionRequired: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description The data of the run is past its retention and was erased (CA-010.5). */
        Purged: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description Too many requests or open streams for this identity (RF-017, P1). */
        RateLimited: {
            headers: {
                "Retry-After"?: number;
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description The body is larger than the operation accepts (`request.too_large`). */
        TooLarge: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
        /** @description No valid credential. The token may be expired or revoked (CA-019.4). */
        Unauthorized: {
            headers: {
                [name: string]: unknown;
            };
            content: {
                "application/problem+json": components["schemas"]["Problem"];
            };
        };
    };
    parameters: {
        ArtifactId: string;
        AttemptId: string;
        /** @description The action's code; ending with a dot, every action of that family. */
        AuditAction: string;
        /** @description The identity's name at the time. */
        AuditActor: string;
        /** @description An environment's name, or `none` for the installation's records. */
        AuditEnvironment: string;
        /** @description From this moment, included (RFC 3339 with offset). */
        AuditFrom: string;
        AuditResult: "allowed" | "denied" | "failed";
        AuditTargetId: string;
        AuditTargetKind: string;
        /** @description Until this moment, excluded (RFC 3339 with offset). */
        AuditTo: string;
        /** @description Marks a refetch caused by an event notice. It does not renew the idle timeout of the session (ADR-009). */
        Background: "1";
        CalendarId: string;
        ConfigName: string;
        /**
         * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
         *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
         *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
         *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
         */
        CsrfToken: string;
        /** @description Opaque keyset cursor from `page.nextCursor`. */
        Cursor: string;
        /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
        Environment: "production" | "development";
        FlowId: string;
        GrantId: string;
        /**
         * @description Repeats of the same request return the same result (CA-017.2). Kept for at least 24 hours (provisional,
         *     configurable). The same key with another body is a 422 `idempotency_key_reused`.
         */
        IdempotencyKey: string;
        /** @description ETag of the resource the change is based on. A stale one is a 412. */
        IfMatch: string;
        Limit: number;
        PromotionId: string;
        RunId: string;
        ScheduleId: string;
        SecretId: string;
        StepRunId: string;
        StepTypeId: string;
        StepTypeVersionId: string;
        UserId: string;
        VariableId: string;
        VersionId: string;
    };
    requestBodies: never;
    headers: {
        /** @description Version of the resource (`version` column). Send it back in `If-Match` to change the resource. */
        ETag: string;
    };
    pathItems: never;
}
export type $defs = Record<string, never>;
export interface operations {
    getArtifact: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                artifactId: components["parameters"]["ArtifactId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The artifact's metadata; the bytes are at its content. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Artifact"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            410: components["responses"]["Purged"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    downloadArtifact: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                artifactId: components["parameters"]["ArtifactId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The bytes of the artifact. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/octet-stream": string;
                    "image/png": string;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            410: components["responses"]["Purged"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getAttempt: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                attemptId: components["parameters"]["AttemptId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Attempt detail (DEC-59); secrets are never returned. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Attempt"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listAttemptLogs: {
        parameters: {
            query?: {
                /** @description Return lines with `seq` greater than this. */
                after?: number;
                level?: components["schemas"]["LogLevel"];
                limit?: components["parameters"]["Limit"];
                /** @description Full-text search in the message. */
                q?: string;
            };
            header?: never;
            path: {
                attemptId: components["parameters"]["AttemptId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of lines. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["LogPage"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            410: components["responses"]["Purged"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    streamAttemptLogs: {
        parameters: {
            query?: {
                after?: number;
            };
            header?: never;
            path: {
                attemptId: components["parameters"]["AttemptId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Server-Sent Events. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "text/event-stream": unknown;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listAuditEvents: {
        parameters: {
            query?: {
                /** @description The action's code; ending with a dot, every action of that family. */
                action?: components["parameters"]["AuditAction"];
                /** @description The identity's name at the time. */
                actor?: components["parameters"]["AuditActor"];
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                /** @description An environment's name, or `none` for the installation's records. */
                environment?: components["parameters"]["AuditEnvironment"];
                /** @description From this moment, included (RFC 3339 with offset). */
                from?: components["parameters"]["AuditFrom"];
                limit?: components["parameters"]["Limit"];
                result?: components["parameters"]["AuditResult"];
                targetId?: components["parameters"]["AuditTargetId"];
                targetKind?: components["parameters"]["AuditTargetKind"];
                /** @description Until this moment, excluded (RFC 3339 with offset). */
                to?: components["parameters"]["AuditTo"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of records. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["AuditEventList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
        };
    };
    exportAuditEvents: {
        parameters: {
            query?: {
                /** @description The action's code; ending with a dot, every action of that family. */
                action?: components["parameters"]["AuditAction"];
                /** @description The identity's name at the time. */
                actor?: components["parameters"]["AuditActor"];
                /** @description An environment's name, or `none` for the installation's records. */
                environment?: components["parameters"]["AuditEnvironment"];
                /** @description From this moment, included (RFC 3339 with offset). */
                from?: components["parameters"]["AuditFrom"];
                result?: components["parameters"]["AuditResult"];
                targetId?: components["parameters"]["AuditTargetId"];
                targetKind?: components["parameters"]["AuditTargetKind"];
                /** @description Until this moment, excluded (RFC 3339 with offset). */
                to?: components["parameters"]["AuditTo"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The records. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/x-ndjson": string;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
        };
    };
    listCalendars: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The calendars. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["CalendarList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createCalendar: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["NewCalendar"];
            };
        };
        responses: {
            /** @description Created. */
            201: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Calendar"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getCalendar: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                calendarId: components["parameters"]["CalendarId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The calendar, with its version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Calendar"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    updateCalendar: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                calendarId: components["parameters"]["CalendarId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["CalendarUpdate"];
            };
        };
        responses: {
            /** @description The calendar as stored, with its new version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Calendar"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteCalendar: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                calendarId: components["parameters"]["CalendarId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Deleted. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listCalendarHolidays: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                calendarId: components["parameters"]["CalendarId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The holidays, with the calendar's version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["HolidayList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    replaceCalendarHolidays: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                calendarId: components["parameters"]["CalendarId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["HolidayListUpdate"];
            };
        };
        responses: {
            /** @description The holidays as stored, with the new version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["HolidayList"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    importCalendarHolidays: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                calendarId: components["parameters"]["CalendarId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "text/csv": string;
            };
        };
        responses: {
            /** @description What changed and the calendar, with its new version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["HolidayMerge"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    seedCalendarHolidays: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                calendarId: components["parameters"]["CalendarId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["CalendarSeed"];
            };
        };
        responses: {
            /** @description What changed and the calendar, with its new version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["HolidayMerge"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listCatalogEntries: {
        parameters: {
            query?: {
                kind?: "library" | "python" | "browser";
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The entries. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["CatalogEntryList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
        };
    };
    getCatalogEntry: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                entryId: string;
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The entry. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["CatalogEntry"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
        };
    };
    exportCatalog: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The requirements file. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "text/plain": string;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            429: components["responses"]["RateLimited"];
        };
    };
    listConfigValues: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The values. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ConfigValueList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    putConfigValue: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                name: components["parameters"]["ConfigName"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["ConfigValueUpdate"];
            };
        };
        responses: {
            /** @description The value as stored, with its new version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ConfigValue"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteConfigValue: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                name: components["parameters"]["ConfigName"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Removed. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    streamEvents: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
                flow?: string;
                folder?: string;
                /** @description Where to start; the first connection of a browser cannot send the header. */
                lastEventId?: string;
                run?: string;
            };
            header?: {
                "Last-Event-ID"?: string;
            };
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Server-Sent Events. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "text/event-stream": unknown;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getFlowVersion: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                versionId: components["parameters"]["VersionId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Version and content visible to the caller. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowVersion"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    downloadFlowVersionContent: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                versionId: components["parameters"]["VersionId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description UTF-8 YAML with LF line endings; rendered as text, never HTML. */
            200: {
                headers: {
                    "Content-Disposition"?: string;
                    "X-Content-Type-Options"?: "nosniff";
                    [name: string]: unknown;
                };
                content: {
                    "text/yaml": string;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    exportPromotionPackage: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                versionId: components["parameters"]["VersionId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The signed package. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/zip": string;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listFlows: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
                folder?: string;
                limit?: components["parameters"]["Limit"];
                /** @description Substring of the flow key. */
                q?: string;
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of flows. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowPage"];
                };
            };
            401: components["responses"]["Unauthorized"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createFlow: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Repeats of the same request return the same result (CA-017.2). Kept for at least 24 hours (provisional,
                 *     configurable). The same key with another body is a 422 `idempotency_key_reused`.
                 */
                "Idempotency-Key"?: components["parameters"]["IdempotencyKey"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["FlowCreate"];
            };
        };
        responses: {
            /** @description Flow and version 1 created. */
            201: {
                headers: {
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Flow"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getFlow: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The flow. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Flow"];
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    setActiveFlowVersion: {
        parameters: {
            query?: never;
            header: {
                "If-Match": string;
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": {
                    /** Format: uuid */
                    versionId: string;
                };
            };
        };
        responses: {
            /** @description Flow with the active version and updated resource version. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Flow"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            428: components["responses"]["PreconditionRequired"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getFlowNotifications: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The rules. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowNotifications"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    replaceFlowNotifications: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["FlowNotificationsUpdate"];
            };
        };
        responses: {
            /** @description The rules as stored. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowNotifications"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    revertFlowVersion: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The flow with the reactivated version. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Flow"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getFlowSettings: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The settings. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowSettings"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    replaceFlowSettings: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["FlowSettingsUpdate"];
            };
        };
        responses: {
            /** @description The settings as stored, with their new version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowSettings"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listFlowVersions: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                limit?: components["parameters"]["Limit"];
            };
            header?: never;
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of versions, without the content. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowVersionPage"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    publishFlowVersion: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Repeats of the same request return the same result (CA-017.2). Kept for at least 24 hours (provisional,
                 *     configurable). The same key with another body is a 422 `idempotency_key_reused`.
                 */
                "Idempotency-Key"?: components["parameters"]["IdempotencyKey"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                flowId: components["parameters"]["FlowId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["FlowVersionCreate"];
            };
        };
        responses: {
            /** @description The content equals the latest version; nothing was created. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowVersion"];
                };
            };
            /** @description Version created. */
            201: {
                headers: {
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FlowVersion"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    validateFlow: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["FlowValidate"];
            };
        };
        responses: {
            /** @description Result of the validation. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ValidationResult"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listFolders: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The folders. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["FolderList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getHealth: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The health. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Health"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            429: components["responses"]["RateLimited"];
            /** @description The database does not answer, or maintenance mode. */
            503: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Health"];
                };
            };
        };
    };
    getLiveness: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Alive. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Liveness"];
                };
            };
            429: components["responses"]["RateLimited"];
            /** @description Not alive. */
            503: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
        };
    };
    getInstallation: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The installation. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Installation"];
                };
            };
            401: components["responses"]["Unauthorized"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getMetrics: {
        parameters: {
            query?: {
                /** @description Only this environment; all the caller reads when left out. */
                environment?: components["schemas"]["EnvironmentName"];
                requestedFrom?: string;
                requestedTo?: string;
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The metrics. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "text/plain": string;
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getNetworkAllowlist: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The list, ordered by host and port. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["NetworkAllowlist"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    putNetworkAllowlist: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["NetworkAllowlistUpdate"];
            };
        };
        responses: {
            /** @description The list as stored, with its digest as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["NetworkAllowlist"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    importPromotionPackage: {
        parameters: {
            query?: {
                /** @description The production environment to import into; the installation's production one by default. */
                environment?: string;
            };
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/zip": string;
            };
        };
        responses: {
            /** @description This package was imported before. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionPackageImport"];
                };
            };
            /** @description Imported; the promotion request waits for an Approver. */
            201: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionPackageImport"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            413: components["responses"]["TooLarge"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getPromotionKey: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The active key. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionKey"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listPromotionOrigins: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The pinned origins and their keys. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionOrigins"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listPromotions: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
                limit?: components["parameters"]["Limit"];
                status?: "pending" | "approved" | "rejected" | "withdrawn";
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The requests. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": {
                        items: components["schemas"]["PromotionRequest"][];
                    };
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    requestPromotion: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Repeats of the same request return the same result (CA-017.2). Kept for at least 24 hours (provisional,
                 *     configurable). The same key with another body is a 422 `idempotency_key_reused`.
                 */
                "Idempotency-Key"?: components["parameters"]["IdempotencyKey"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": {
                    /**
                     * Format: uuid
                     * @description The development flow.
                     */
                    flowId: string;
                    note?: string;
                    /**
                     * Format: uuid
                     * @description A version of the flow; by default its active one.
                     */
                    versionId?: string;
                };
            };
        };
        responses: {
            /** @description The pending request of the same version, or the replay of an idempotency key. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionRequest"];
                };
            };
            /** @description Requested. */
            201: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionRequest"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getPromotion: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                promotionId: components["parameters"]["PromotionId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The request. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionRequest"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    approvePromotion: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                promotionId: components["parameters"]["PromotionId"];
            };
            cookie?: never;
        };
        requestBody?: {
            content: {
                "application/json": components["schemas"]["PromotionNote"];
            };
        };
        responses: {
            /** @description The request after the decision. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionRequest"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    rejectPromotion: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                promotionId: components["parameters"]["PromotionId"];
            };
            cookie?: never;
        };
        requestBody?: {
            content: {
                "application/json": components["schemas"]["PromotionNote"];
            };
        };
        responses: {
            /** @description The request after the decision. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionRequest"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    withdrawPromotion: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                promotionId: components["parameters"]["PromotionId"];
            };
            cookie?: never;
        };
        requestBody?: {
            content: {
                "application/json": components["schemas"]["PromotionNote"];
            };
        };
        responses: {
            /** @description The request after the decision. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PromotionRequest"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listRoleGrants: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                environment?: components["schemas"]["EnvironmentName"];
                limit?: components["parameters"]["Limit"];
                userId?: string;
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of grants. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["RoleGrantList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createRoleGrant: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Repeats of the same request return the same result (CA-017.2). Kept for at least 24 hours (provisional,
                 *     configurable). The same key with another body is a 422 `idempotency_key_reused`.
                 */
                "Idempotency-Key"?: components["parameters"]["IdempotencyKey"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["NewRoleGrant"];
            };
        };
        responses: {
            /** @description A repeat of an earlier request with the same `Idempotency-Key` (`Idempotent-Replayed`). */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["RoleGrant"];
                };
            };
            /** @description Granted. */
            201: {
                headers: {
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["RoleGrant"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteRoleGrant: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                grantId: components["parameters"]["GrantId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Revoked. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listRuns: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
                flow?: string;
                folder?: string;
                limit?: components["parameters"]["Limit"];
                requestedFrom?: string;
                requestedTo?: string;
                /** @description Only the runs fired by this schedule (RF-007). */
                schedule?: string;
                /** @description `-requestedAt` (default) or `queue` (dispatch order of the queued runs). */
                sort?: "-requestedAt" | "queue";
                state?: components["schemas"]["RunState"][];
                trigger?: components["schemas"]["TriggerKind"];
            };
            header?: {
                /** @description Marks a refetch caused by an event notice. It does not renew the idle timeout of the session (ADR-009). */
                "X-Arp-Background"?: components["parameters"]["Background"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of runs. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["RunPage"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createRun: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Repeats of the same request return the same result (CA-017.2). Kept for at least 24 hours (provisional,
                 *     configurable). The same key with another body is a 422 `idempotency_key_reused`.
                 */
                "Idempotency-Key"?: components["parameters"]["IdempotencyKey"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["RunCreate"];
            };
        };
        responses: {
            /** @description The idempotency key was already used with this body; the original run is returned. */
            200: {
                headers: {
                    "Idempotent-Replayed"?: boolean;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Run"];
                };
            };
            /** @description Run created in state `queued`. */
            201: {
                headers: {
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Run"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getRun: {
        parameters: {
            query?: never;
            header?: {
                /** @description Marks a refetch caused by an event notice. It does not renew the idle timeout of the session (ADR-009). */
                "X-Arp-Background"?: components["parameters"]["Background"];
            };
            path: {
                runId: components["parameters"]["RunId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The run. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Run"];
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listRunArtifacts: {
        parameters: {
            query?: never;
            header?: {
                /** @description Marks a refetch caused by an event notice. It does not renew the idle timeout of the session (ADR-009). */
                "X-Arp-Background"?: components["parameters"]["Background"];
            };
            path: {
                runId: components["parameters"]["RunId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The artifacts, by step run and attempt. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": {
                        items: components["schemas"]["Artifact"][];
                    };
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            410: components["responses"]["Purged"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    cancelRun: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                runId: components["parameters"]["RunId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Cancellation requested. */
            202: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Run"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    resumeRun: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                runId: components["parameters"]["RunId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Resumed. */
            202: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Run"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            410: components["responses"]["Purged"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listStepRuns: {
        parameters: {
            query?: never;
            header?: {
                /** @description Marks a refetch caused by an event notice. It does not renew the idle timeout of the session (ADR-009). */
                "X-Arp-Background"?: components["parameters"]["Background"];
            };
            path: {
                runId: components["parameters"]["RunId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description All step runs of the run. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepRunList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listSchedules: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
                /** @description Only the schedules of this flow. */
                flowId?: string;
                limit?: components["parameters"]["Limit"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of schedules. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["SchedulePage"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createSchedule: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["ScheduleCreate"];
            };
        };
        responses: {
            /** @description The schedule, with its version as the ETag. */
            201: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Schedule"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getSchedule: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                scheduleId: components["parameters"]["ScheduleId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The schedule, with its version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Schedule"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    replaceSchedule: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                scheduleId: components["parameters"]["ScheduleId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["ScheduleUpdate"];
            };
        };
        responses: {
            /** @description The schedule as stored, with its new version as the ETag. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Schedule"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteSchedule: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                scheduleId: components["parameters"]["ScheduleId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Deleted. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listScheduleFires: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                limit?: components["parameters"]["Limit"];
            };
            header?: never;
            path: {
                scheduleId: components["parameters"]["ScheduleId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of fires. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ScheduleFirePage"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    pauseSchedule: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                scheduleId: components["parameters"]["ScheduleId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The schedule. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Schedule"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    resumeSchedule: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                scheduleId: components["parameters"]["ScheduleId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The schedule. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Schedule"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    previewSchedule: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["SchedulePreviewRequest"];
            };
        };
        responses: {
            /** @description The next fire times, in UTC and in the schedule time zone. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["SchedulePreview"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listSecrets: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
                limit?: components["parameters"]["Limit"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of secret metadata. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["SecretPage"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createSecret: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["SecretCreate"];
            };
        };
        responses: {
            /** @description Created. The value is not in the answer. */
            201: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Secret"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            413: components["responses"]["TooLarge"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    setSecretFlows: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                secretId: components["parameters"]["SecretId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["SecretFlowsUpdate"];
            };
        };
        responses: {
            /** @description The list as stored. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["SecretFlows"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    replaceSecretValue: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                secretId: components["parameters"]["SecretId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["SecretValue"];
            };
        };
        responses: {
            /** @description Replaced. The answer carries the new revision, never the value. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Secret"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            413: components["responses"]["TooLarge"];
            422: components["responses"]["Invalid"];
            428: components["responses"]["PreconditionRequired"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listServiceAccounts: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The accounts. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ServiceAccountList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createServiceAccount: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["NewServiceAccount"];
            };
        };
        responses: {
            /** @description Created. */
            201: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ServiceAccount"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getServiceAccount: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                accountId: string;
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The account, with its version in `ETag`. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ServiceAccount"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteServiceAccount: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                accountId: string;
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Removed. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    updateServiceAccount: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                accountId: string;
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["ServiceAccountChange"];
            };
        };
        responses: {
            /** @description Changed. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ServiceAccount"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listServiceAccountTokens: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                accountId: string;
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The tokens, newest first. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["ServiceTokenList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createServiceAccountToken: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                accountId: string;
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["NewServiceToken"];
            };
        };
        responses: {
            /** @description Issued, with its value, which is never shown again. */
            201: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["IssuedServiceToken"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    revokeServiceAccountToken: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                accountId: string;
                tokenId: string;
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Revoked. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getSession: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The current session. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Session"];
                };
            };
            401: components["responses"]["Unauthorized"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createSession: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["SessionLogin"];
            };
        };
        responses: {
            /** @description Session open. The cookie is HttpOnly, Secure and SameSite=Strict. */
            200: {
                headers: {
                    "Set-Cookie"?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Session"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            423: components["responses"]["Locked"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteSession: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Session closed. Open event streams of the session are closed. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    changeOwnPassword: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["PasswordChange"];
            };
        };
        responses: {
            /** @description Password changed; all sessions and person tokens revoked. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    startSecondFactor: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": {
                    /** Format: password */
                    password: string;
                };
            };
        };
        responses: {
            /** @description The secret, once. Response carries Cache-Control no-store. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": {
                        secret: string;
                        uri: string;
                    };
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    confirmSecondFactor: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": {
                    otp: string;
                };
            };
        };
        responses: {
            /** @description The second factor is on; every later login asks for a code. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    disableSecondFactor: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": {
                    otp?: string;
                    /** Format: password */
                    password: string;
                };
            };
        };
        responses: {
            /** @description The second factor is off and its secret deleted from the vault. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listSettings: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The settings. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["SettingList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    putSetting: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                key: "retention.data_days" | "retention.detail_days" | "retention.summary_days";
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["SettingUpdate"];
            };
        };
        responses: {
            /** @description The setting as stored. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Setting"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getMailSettings: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The mail settings. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["MailSettings"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    putMailSettings: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["MailSettings"];
            };
        };
        responses: {
            /** @description The mail settings as stored. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["MailSettings"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteMailSettings: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Removed. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    listStateVariables: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
                /** @description Only the variables of this flow. */
                flowId?: string;
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The variables. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StateVariableList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    declareGlobalStateVariable: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["NewGlobalStateVariable"];
            };
        };
        responses: {
            /** @description Declared. */
            201: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StateVariable"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getStateVariable: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                variableId: components["parameters"]["VariableId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The variable. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StateVariable"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    correctStateVariable: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                variableId: components["parameters"]["VariableId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["StateVariableCorrection"];
            };
        };
        responses: {
            /** @description Corrected, with the new revision. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StateVariable"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            428: components["responses"]["PreconditionRequired"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    clearStateVariable: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                variableId: components["parameters"]["VariableId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Cleared. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            412: components["responses"]["PreconditionFailed"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createStepExecution: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": {
                    flow: {
                        /** Format: uuid */
                        id: string;
                    };
                    /**
                     * Format: uuid
                     * @description A step run of the same flow and step whose inputs are reused.
                     */
                    fromStepRun?: string;
                    /** @description Inputs in the value encoding (DEC-89); give this or fromStepRun. */
                    inputs?: {
                        [key: string]: unknown;
                    };
                    /** @description The id of a step of the version. */
                    step: string;
                    version: number;
                };
            };
        };
        responses: {
            /** @description Run created in state `queued`. */
            201: {
                headers: {
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["Run"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            410: components["responses"]["Purged"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getStepRun: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                stepRunId: components["parameters"]["StepRunId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Step detail; data outputs require data.view separately. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepRun"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getStepTypeVersion: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                versionId: components["parameters"]["StepTypeVersionId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The version. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepTypeVersion"];
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
        };
    };
    listStepTypeVersionFiles: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                versionId: components["parameters"]["StepTypeVersionId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The files, by path. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepTypeFileList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
        };
    };
    getStepTypeVersionFile: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                /** @description The file's relative path; slashes separate folders. */
                path: string;
                versionId: components["parameters"]["StepTypeVersionId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The file. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/octet-stream": string;
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
        };
    };
    listStepTypes: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The step types. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepTypeList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
        };
    };
    createStepType: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/zip": string;
            };
        };
        responses: {
            /** @description Published. */
            201: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepTypeVersion"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            415: components["responses"]["Malformed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
        };
    };
    getStepType: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                stepTypeId: components["parameters"]["StepTypeId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The step type. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepType"];
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
        };
    };
    listStepTypeVersions: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                stepTypeId: components["parameters"]["StepTypeId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The versions, oldest first. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepTypeVersionSummaryList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
        };
    };
    publishStepTypeVersion: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                stepTypeId: components["parameters"]["StepTypeId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/zip": string;
            };
        };
        responses: {
            /** @description Published. */
            201: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepTypeVersion"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            415: components["responses"]["Malformed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
        };
    };
    validateStepType: {
        parameters: {
            query?: {
                /** @description Environment name. Required when the installation is in mixed mode; implied otherwise. */
                environment?: components["parameters"]["Environment"];
            };
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": {
                    [key: string]: unknown;
                };
            };
        };
        responses: {
            /** @description The result. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["StepTypeValidation"];
                };
            };
            400: components["responses"]["Malformed"];
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
        };
    };
    createPersonToken: {
        parameters: {
            query?: never;
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["SessionLogin"];
            };
        };
        responses: {
            /** @description Token issued once. Response carries Cache-Control no-store. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["PersonToken"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            423: components["responses"]["Locked"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    deleteToken: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                tokenId: string;
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Revoked. The next request with it is a 401. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            404: components["responses"]["NotFound"];
        };
    };
    listUsers: {
        parameters: {
            query?: {
                /** @description Opaque keyset cursor from `page.nextCursor`. */
                cursor?: components["parameters"]["Cursor"];
                limit?: components["parameters"]["Limit"];
            };
            header?: never;
            path?: never;
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description A page of users. */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["UserList"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    createUser: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Repeats of the same request return the same result (CA-017.2). Kept for at least 24 hours (provisional,
                 *     configurable). The same key with another body is a 422 `idempotency_key_reused`.
                 */
                "Idempotency-Key"?: components["parameters"]["IdempotencyKey"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path?: never;
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["NewUser"];
            };
        };
        responses: {
            /** @description A repeat of an earlier request with the same `Idempotency-Key` (`Idempotent-Replayed`). */
            200: {
                headers: {
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["User"];
                };
            };
            /** @description Created. */
            201: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    Location?: string;
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["User"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            409: components["responses"]["Conflict"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    getUser: {
        parameters: {
            query?: never;
            header?: never;
            path: {
                userId: components["parameters"]["UserId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The user. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["User"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    eraseUser: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                userId: components["parameters"]["UserId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description Erased. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    updateUser: {
        parameters: {
            query?: never;
            header?: {
                /** @description ETag of the resource the change is based on. A stale one is a 412. */
                "If-Match"?: components["parameters"]["IfMatch"];
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                userId: components["parameters"]["UserId"];
            };
            cookie?: never;
        };
        requestBody: {
            content: {
                "application/json": components["schemas"]["UserUpdate"];
            };
        };
        responses: {
            /** @description Changed. */
            200: {
                headers: {
                    ETag: components["headers"]["ETag"];
                    [name: string]: unknown;
                };
                content: {
                    "application/json": components["schemas"]["User"];
                };
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            409: components["responses"]["Conflict"];
            412: components["responses"]["PreconditionFailed"];
            422: components["responses"]["Invalid"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
    resetSecondFactor: {
        parameters: {
            query?: never;
            header?: {
                /**
                 * @description Required for unsafe cookie-authenticated requests, absent for Bearer. Synchronizer token:
                 *     32 pseudorandom bytes encoded as 43 unpadded base64url characters, bound to the session.
                 *     HMAC-SHA256 of the domain label automatrpa csrf v1, keyed by the random cookie bytes.
                 *     Constant-time comparison; failure is 403 csrf.invalid. Login instead checks Origin.
                 */
                "X-CSRF-Token"?: components["parameters"]["CsrfToken"];
            };
            path: {
                userId: components["parameters"]["UserId"];
            };
            cookie?: never;
        };
        requestBody?: never;
        responses: {
            /** @description The second factor is off. */
            204: {
                headers: {
                    [name: string]: unknown;
                };
                content?: never;
            };
            401: components["responses"]["Unauthorized"];
            403: components["responses"]["Forbidden"];
            404: components["responses"]["NotFound"];
            429: components["responses"]["RateLimited"];
            503: components["responses"]["Maintenance"];
        };
    };
}
