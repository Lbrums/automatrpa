# JSON Schema Test Suite (vendored subset)

Files from the official [JSON-Schema-Test-Suite](https://github.com/json-schema-org/JSON-Schema-Test-Suite), draft 2020-12, at commit `ed0ebd31d0a83fd79e99a32aa0c884b966ada057` (the commit PoC-07 used). Only the files of the keywords in the ADR-011 vocabulary are kept. They are unchanged, under the suite's MIT license (`LICENSE`).

`JsonSchemaSuiteTests` runs every case whose schema uses only that vocabulary, except the cases that need a remote server. Every update of the validation library must keep this suite green (ADR-011, decision 4).
