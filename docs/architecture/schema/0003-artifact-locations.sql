-- M6 where each artifact is (RF-010, RF-013, CA-013.3, DEC-131 provisional): the run whose store holds it, so
-- GET /artifacts/{id}/content finds the file without opening every run store. No run data: the name, kind, size and
-- hash stay in the run store. Rows go with the run (purge leaves them, and the download answers 410 Purged).
-- Migration 1 remains immutable.
CREATE TABLE artifact_locations (
  artifact_id TEXT PRIMARY KEY,
  run_id      TEXT NOT NULL REFERENCES runs (id) ON DELETE CASCADE
) STRICT, WITHOUT ROWID;
CREATE INDEX artifact_locations_run ON artifact_locations (run_id);
