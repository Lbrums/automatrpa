# Initial catalog

Standard step types the core ships and publishes, unchanged, into every environment of the installation
when it starts (origin `standard`; DEC-116, provisional). They cover one simple case of each automation
kind of the v1 for the M3 demonstration: an API call, a data transformation and a page read by a browser in
the background (RF-013, part). Each folder is `<name>/<version>/` with `manifest.json` (`step-type/v1`) and the
step's files; the build adds the Python step SDK under `sdk/`, so the steps need nothing beyond the standard
library, except `std.web.page_title`, which needs the `playwright` package and its Chromium in the agent's
interpreter (`--python`, until the homologated catalog of M6, DEC-110).

A version never changes once released: a change is a new version folder.
