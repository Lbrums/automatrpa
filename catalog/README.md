# Initial catalog

Standard step types the core ships and publishes, unchanged, into every environment of the installation
when it starts (origin `standard`; DEC-116, provisional). They cover one simple case of each automation
kind of the v1 for the M3 demonstration: an API call, a data transformation and a page read by a browser in
the background (RF-013, part). Each folder is `<name>/<version>/` with `manifest.json` (`step-type/v1`) and the
step's files; the build adds the Python step SDK under `sdk/`, so the steps need nothing beyond the standard
library, except `std.web.page_title`, which needs the `playwright` package and its Chromium in the agent's
interpreter (`--python`, until the homologated catalog of M6, DEC-110).

The standard library of RF-014 (DEC-130, provisional) adds `std.http.request`, `std.files.operation`,
`std.table.read`, `std.table.write`, `std.sql.local` and `std.mail.send`, with the standard library of Python
only. Each folder has a `README.md` with an example, its inputs, outputs and credentials (CA-014.1); the tests,
with doubles of the servers, are in `sdk/python/tests/test_std_steps.py`. The file, table and mail steps use
paths inside the attempt directory, or inside the folders the environment's configuration value
`files_allowed_paths` lists (a JSON array of absolute paths); any other path fails the step as permanent
(CA-014.4). Text and CSV take the encodings `utf-8`, `utf-8-bom`, `iso-8859-1`, `windows-1252` and `ascii`
(RNF-008). SQL on external databases (SQL Server, PostgreSQL) needs drivers in the homologated catalog and is
not part of this version.

A version never changes once released: a change is a new version folder.
