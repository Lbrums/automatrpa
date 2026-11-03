-- AutomatRPA run store, schema version 1. PROPOSAL (not approved): see docs/architecture/data-model.md.
--
-- One SQLite file per run (RF-010, DEC-39, AP-07): <data>/runs/<yyyy>/<mm>/<run id>/run.db, next to the
-- artifact files of the run. It holds every piece of data a run can carry (parameters, step inputs and
-- outputs, error messages, log lines, tabular outputs, artifact names). The platform database keeps none of
-- it. Deleting the directory at the end of the data retention is what makes the data unrecoverable (CA-010.5).
-- The core is the only writer (AP-04). PRAGMA user_version holds the schema version.
--
-- Write order (AP-05): data goes into the run store first, the state change commits in platform.db after it.
-- Every write here is idempotent by an id the platform allocates (result_id, attempt id, seq), so that a result
-- re-sent by the agent after a crash does not duplicate anything (ADR-007 rule 7).
-- Everything an attempt sends is untrusted (T-09): values are bound as parameters, names of user tables are
-- generated (t_<n>), never taken from the step.

CREATE TABLE run_meta (
  singleton      INTEGER PRIMARY KEY CHECK (singleton = 1),
  run_id         TEXT    NOT NULL,
  flow_key       TEXT    NOT NULL,
  flow_version   INTEGER NOT NULL,
  created_at     INTEGER NOT NULL
) STRICT;

-- Parameters as validated at the trigger (CA-010.1); immutable.
CREATE TABLE run_parameters (
  name  TEXT PRIMARY KEY,
  type  TEXT NOT NULL,
  value TEXT NOT NULL CHECK (json_valid(value))
) STRICT, WITHOUT ROWID;

-- Final result of the run: status, the message of a stop block, the mapped flow outputs.
CREATE TABLE run_result (
  singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
  status    TEXT    NOT NULL,
  message   TEXT,
  outputs   TEXT    NOT NULL DEFAULT '{}' CHECK (json_valid(outputs)),
  at        INTEGER NOT NULL
) STRICT;

-- Resolved inputs of each step run, secrets excluded (CA-025.4: re-run a step with captured inputs).
CREATE TABLE step_inputs (
  step_run_id TEXT PRIMARY KEY,
  inputs      TEXT NOT NULL CHECK (json_valid(inputs))
) STRICT, WITHOUT ROWID;

-- Outputs are immutable once written (RF-010, CA-010.2). A table output points to a generated table t_<n>;
-- a file output points to an artifact. A value above the message limit is delivered as an artifact (CA-010.3).
CREATE TABLE step_outputs (
  step_run_id TEXT NOT NULL,
  name        TEXT NOT NULL,
  type        TEXT NOT NULL,
  value       TEXT CHECK (value IS NULL OR json_valid(value)),
  table_name  TEXT,
  artifact_id TEXT,
  PRIMARY KEY (step_run_id, name)
) STRICT, WITHOUT ROWID;
CREATE TRIGGER step_outputs_immutable BEFORE UPDATE ON step_outputs
BEGIN SELECT RAISE(ABORT, 'step outputs are immutable (CA-010.2)'); END;

-- Registry of the generated tables of tabular outputs.
CREATE TABLE output_tables (
  table_name  TEXT PRIMARY KEY CHECK (table_name GLOB 't_[0-9]*' AND table_name NOT GLOB '*[^a-z0-9_]*'),
  step_run_id TEXT    NOT NULL,
  output_name TEXT    NOT NULL,
  columns     TEXT    NOT NULL CHECK (json_valid(columns)),     -- original column names and types
  row_count   INTEGER NOT NULL DEFAULT 0,
  UNIQUE (step_run_id, output_name)
) STRICT, WITHOUT ROWID;

-- Error of an attempt, after secret masking (RF-003, CA-003.6). May hold personal data: it lives here.
CREATE TABLE attempt_errors (
  attempt_id TEXT PRIMARY KEY,
  category   TEXT    NOT NULL CHECK (category IN ('transient', 'timeout', 'permanent', 'interrupted', 'internal')),
  message    TEXT    NOT NULL,
  details    TEXT    NOT NULL DEFAULT '{}' CHECK (json_valid(details)),
  at         INTEGER NOT NULL
) STRICT, WITHOUT ROWID;

-- Artifacts: the bytes are files in the run directory, named by artifact id; names are untrusted text.
CREATE TABLE artifacts (
  id          TEXT PRIMARY KEY,
  step_run_id TEXT,
  attempt_id  TEXT,
  name        TEXT    NOT NULL,
  kind        TEXT    NOT NULL CHECK (kind IN ('file', 'screenshot', 'trace', 'table_export', 'other')),
  media_type  TEXT    NOT NULL,
  size_bytes  INTEGER NOT NULL CHECK (size_bytes >= 0),
  sha256      TEXT    NOT NULL,
  created_at  INTEGER NOT NULL
) STRICT, WITHOUT ROWID;

-- Log lines of the attempts. seq is the position of the log stream (ADR-009): resuming is exact and does not
-- depend on the event buffer. Lines are untrusted text, rendered as text only (T-09); long lines are cut and
-- marked.
CREATE TABLE logs (
  attempt_id TEXT    NOT NULL,
  seq        INTEGER NOT NULL,
  at         INTEGER NOT NULL,
  level      TEXT    NOT NULL CHECK (level IN ('debug', 'info', 'warning', 'error')),
  source     TEXT    NOT NULL CHECK (source IN ('step', 'stdout', 'stderr', 'agent', 'core')),
  message    TEXT    NOT NULL,
  fields     TEXT CHECK (fields IS NULL OR json_valid(fields)),
  truncated  INTEGER NOT NULL DEFAULT 0 CHECK (truncated IN (0, 1)),
  PRIMARY KEY (attempt_id, seq)
) STRICT;                                   -- a rowid table: the full-text index below needs the rowid
CREATE INDEX logs_by_level ON logs (attempt_id, level, seq);

-- Text search in logs (RF-015). External-content table kept in step with logs by the triggers below.
CREATE VIRTUAL TABLE logs_fts USING fts5 (message, content = 'logs', content_rowid = 'rowid');
CREATE TRIGGER logs_ai AFTER INSERT ON logs BEGIN
  INSERT INTO logs_fts (rowid, message) VALUES (new.rowid, new.message);
END;
