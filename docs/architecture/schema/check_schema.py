#!/usr/bin/env python3
"""Loads platform.sql and run-store.sql into SQLite and checks the invariants the data model relies on.

Usage: python3 check_schema.py        (exit code 1 if any check fails)

Proposal tooling for docs/architecture/data-model.md: it shows that the schema is loadable and that the
database itself refuses what the requirements forbid. It is not product code and not a replacement for the
tests of the product (RNF-009).
"""
import os
import sqlite3
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
failures = 0


def check(name, ok, detail=""):
    global failures
    if not ok:
        failures += 1
    print(f"{'PASS' if ok else 'FAIL'}  {name}{('  ' + detail) if detail and not ok else ''}")


def refused(db, sql, params=(), expect=None):
    """True when the statement is refused (constraint, trigger) and the message contains `expect`."""
    try:
        db.execute(sql, params)
    except sqlite3.DatabaseError as e:
        return expect is None or expect in str(e)
    return False


def accepted(db, sql, params=()):
    try:
        db.execute(sql, params)
        return True
    except sqlite3.DatabaseError:
        return False


def platform():
    db = sqlite3.connect(":memory:", isolation_level=None)
    db.execute("PRAGMA foreign_keys = ON")
    db.executescript(open(os.path.join(HERE, "platform.sql"), encoding="utf-8").read())
    return db


db = platform()
print(f"SQLite {sqlite3.sqlite_version}")
tables = [r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'")]
check(f"platform.sql loads ({len(tables)} tables)", True)
check("foreign_key_check is clean", db.execute("PRAGMA foreign_key_check").fetchall() == [])
check("integrity_check is ok", db.execute("PRAGMA integrity_check").fetchone()[0] == "ok")
check("every table is STRICT", all(
    r[0] for r in db.execute("SELECT strict FROM pragma_table_list WHERE schema='main' AND name NOT LIKE 'sqlite_%'")))

# ---- fixtures
NOW = 1_800_000_000_000
db.execute("INSERT INTO installation VALUES (1, 'inst-1', 'test', 'mixed', ?, NULL)", (NOW,))
db.execute("INSERT INTO environments VALUES ('env-p', 'production', 'production')")
db.execute("INSERT INTO environments VALUES ('env-d', 'development', 'development')")
db.execute("INSERT INTO folders VALUES ('fo-1', 'env-p', 'root', NULL, ?)", (NOW,))
db.execute("INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('fl-1', 'env-p', 'fo-1', 'reconcile_orders', 'u', ?)", (NOW,))
db.execute("INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at) "
           "VALUES ('fv-1', 'fl-1', 1, 'schema: x', 'sha256:aa', 'automatrpa/flow/v1', 'ide', 'u', ?)", (NOW,))
db.execute("INSERT INTO agents (id, environment_id, name, created_at) VALUES ('ag-1', 'env-p', 'agent-1', ?)", (NOW,))


def new_run(run_id, state="queued", priority="normal", seq=None):
    seq = seq if seq is not None else int(run_id.split("-")[1])
    return db.execute(
        "INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, priority, queue_seq, trigger_kind, triggered_by, "
        "parameters_hash, requested_at, store_path) VALUES (?, 'env-p', 'fl-1', 'fv-1', ?, ?, ?, 'api', 'u', 'h', ?, 'runs/x')",
        (run_id, state, priority, seq, NOW))


# ---- identifiers and immutability
check("flow key must be an identifier [a-z][a-z0-9_]*", refused(db,
      "INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('fl-x', 'env-p', 'fo-1', 'Bad-Key', 'u', 0)"))
check("flow key is unique per environment", refused(db,
      "INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('fl-y', 'env-p', 'fo-1', 'reconcile_orders', 'u', 0)"))
check("a flow version cannot be updated (CA-001.1)", refused(db, "UPDATE flow_versions SET content = 'x' WHERE id = 'fv-1'", expect="immutable"))
check("a flow version cannot be deleted", refused(db, "DELETE FROM flow_versions WHERE id = 'fv-1'", expect="never deleted"))
check("version numbers are unique per flow", refused(db,
      "INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at) "
      "VALUES ('fv-2', 'fl-1', 1, 'y', 'sha256:bb', 'automatrpa/flow/v1', 'ide', 'u', 0)"))

# ---- run state machine (RF-023, CA-023.1)
check("a run must start queued", refused(db, "INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, queue_seq, trigger_kind, triggered_by, parameters_hash, requested_at, store_path) "
      "VALUES ('run-90', 'env-p', 'fl-1', 'fv-1', 'running', 90, 'api', 'u', 'h', 0, 'x')", expect="starts queued"))
new_run("run-1")
check("queued -> running", accepted(db, "UPDATE runs SET state = 'running' WHERE id = 'run-1'"))
check("running -> queued is refused", refused(db, "UPDATE runs SET state = 'queued' WHERE id = 'run-1'", expect="invalid run state"))
check("running -> failed", accepted(db, "UPDATE runs SET state = 'failed' WHERE id = 'run-1'"))
check("failed -> running (manual resume, the only way out of a final state)", accepted(db, "UPDATE runs SET state = 'running' WHERE id = 'run-1'"))
check("running -> succeeded", accepted(db, "UPDATE runs SET state = 'succeeded' WHERE id = 'run-1'"))
check("succeeded -> running is refused", refused(db, "UPDATE runs SET state = 'running' WHERE id = 'run-1'", expect="invalid run state"))
new_run("run-2")
check("queued -> expired", accepted(db, "UPDATE runs SET state = 'expired' WHERE id = 'run-2'"))
check("expired -> running is refused (only a failed run is resumed)", refused(db, "UPDATE runs SET state = 'running' WHERE id = 'run-2'"))
check("a state name outside the six is refused", refused(db, "UPDATE runs SET state = 'paused' WHERE id = 'run-2'"))

# ---- step run state machine
new_run("run-3")
db.execute("UPDATE runs SET state = 'running' WHERE id = 'run-3'")
db.execute("INSERT INTO step_runs (id, run_id, node_id, kind, state) VALUES ('sr-1', 'run-3', 'fetch', 'step', 'pending')")
check("a step run must start pending or skipped", refused(db,
      "INSERT INTO step_runs (id, run_id, node_id, kind, state) VALUES ('sr-x', 'run-3', 'other', 'step', 'running')", expect="starts pending"))
check("step run is unique per node and iteration (CA-010.4)", refused(db,
      "INSERT INTO step_runs (id, run_id, node_id, kind, state) VALUES ('sr-d', 'run-3', 'fetch', 'step', 'pending')"))
check("two iterations of a loop are two step runs", accepted(db,
      "INSERT INTO step_runs (id, run_id, node_id, iteration_path, kind, state) VALUES ('sr-i0', 'run-3', 'loop_body', '0', 'step', 'pending')") and accepted(db,
      "INSERT INTO step_runs (id, run_id, node_id, iteration_path, kind, state) VALUES ('sr-i1', 'run-3', 'loop_body', '1', 'step', 'pending')"))
check("pending -> running", accepted(db, "UPDATE step_runs SET state = 'running' WHERE id = 'sr-1'"))
check("running -> pending (dispatch refused, ADR-007 rule 9)", accepted(db, "UPDATE step_runs SET state = 'pending' WHERE id = 'sr-1'"))
db.execute("UPDATE step_runs SET state = 'running' WHERE id = 'sr-1'")
check("running -> waiting_retry -> pending", accepted(db, "UPDATE step_runs SET state = 'waiting_retry' WHERE id = 'sr-1'") and accepted(db, "UPDATE step_runs SET state = 'pending' WHERE id = 'sr-1'"))
db.execute("UPDATE step_runs SET state = 'running' WHERE id = 'sr-1'")
db.execute("UPDATE step_runs SET state = 'succeeded' WHERE id = 'sr-1'")
check("succeeded is final", refused(db, "UPDATE step_runs SET state = 'running' WHERE id = 'sr-1'", expect="invalid step run"))
check("pending -> failed is refused (a step fails while running)", refused(db, "UPDATE step_runs SET state = 'failed' WHERE id = 'sr-i0'", expect="invalid step run"))
db.execute("UPDATE step_runs SET state = 'running' WHERE id = 'sr-i0'")
db.execute("UPDATE step_runs SET state = 'failed' WHERE id = 'sr-i0'")
check("failed -> pending only (manual resume)", accepted(db, "UPDATE step_runs SET state = 'pending' WHERE id = 'sr-i0'"))

# ---- attempts: one live attempt per step run (AP-05), ownership token
db.execute("UPDATE step_runs SET state = 'running' WHERE id = 'sr-i0'")
db.execute("UPDATE sequences SET value = value + 1 WHERE name = 'dispatch'")
check("an attempt must start dispatched", refused(db,
      "INSERT INTO attempts (id, step_run_id, number, dispatch_seq, agent_id, state, dispatched_at) VALUES ('at-x', 'sr-i0', 1, 100, 'ag-1', 'running', 0)", expect="starts dispatched"))
db.execute("INSERT INTO attempts (id, step_run_id, number, dispatch_seq, agent_id, state, dispatched_at) VALUES ('at-1', 'sr-i0', 1, 1, 'ag-1', 'dispatched', ?)", (NOW,))
check("a second live attempt of the same step run is refused", refused(db,
      "INSERT INTO attempts (id, step_run_id, number, dispatch_seq, agent_id, state, dispatched_at) VALUES ('at-2', 'sr-i0', 2, 2, 'ag-1', 'dispatched', 0)"))
check("dispatch sequences are unique", refused(db,
      "INSERT INTO attempts (id, step_run_id, number, dispatch_seq, agent_id, state, dispatched_at) VALUES ('at-3', 'sr-i1', 1, 1, 'ag-1', 'dispatched', 0)"))
check("dispatched -> running -> failed", accepted(db, "UPDATE attempts SET state = 'running' WHERE id = 'at-1'") and accepted(db, "UPDATE attempts SET state = 'failed', failure_category = 'interrupted' WHERE id = 'at-1'"))
check("a failed attempt cannot come back", refused(db, "UPDATE attempts SET state = 'running' WHERE id = 'at-1'", expect="invalid attempt"))
check("the next attempt can be dispatched once the live one ended", accepted(db,
      "INSERT INTO attempts (id, step_run_id, number, dispatch_seq, agent_id, state, dispatched_at) VALUES ('at-4', 'sr-i0', 2, 4, 'ag-1', 'dispatched', 0)"))
check("a refused attempt must give its try number back (ADR-007 rule 9)", refused(db, "UPDATE attempts SET state = 'refused' WHERE id = 'at-4'") and
      accepted(db, "UPDATE attempts SET state = 'refused', number = NULL WHERE id = 'at-4'"))
check("a failure category outside the five is refused", refused(db, "UPDATE attempts SET failure_category = 'weird' WHERE id = 'at-4'"))

# ---- queue order and the index that serves it (CA-008.1)
for i, pr in enumerate(["low", "normal", "high", "normal", "high"], start=10):
    new_run(f"run-{i}", priority=pr)
order = [r[0] for r in db.execute("SELECT id FROM runs WHERE environment_id = 'env-p' AND state = 'queued' ORDER BY priority_rank, queue_seq LIMIT 10")]
check("dispatch order is priority, then arrival (CA-008.1)", order == ["run-12", "run-14", "run-11", "run-13", "run-10"], str(order))
plan = " ".join(r[3] for r in db.execute("EXPLAIN QUERY PLAN SELECT id FROM runs WHERE environment_id = 'env-p' AND state = 'queued' ORDER BY priority_rank, queue_seq LIMIT 10"))
check("the dispatch query uses the partial index and needs no sort", "runs_dispatch" in plan and "TEMP B-TREE" not in plan.upper(), plan)
check("strict arrival order key is unique", refused(db, "UPDATE runs SET queue_seq = 10 WHERE id = 'run-11'"))

# ---- idempotency, schedules (CA-017.2, CA-007.3)
db.execute("INSERT INTO idempotency_keys VALUES ('user:u|runs', 'k1', 'h1', 'run', 'run-10', 0, 1)")
check("an idempotency key is unique per scope", refused(db, "INSERT INTO idempotency_keys VALUES ('user:u|runs', 'k1', 'h1', 'run', 'run-11', 0, 1)"))
check("the same key in another scope is another key", accepted(db, "INSERT INTO idempotency_keys VALUES ('user:v|runs', 'k1', 'h1', 'run', 'run-11', 0, 1)"))
db.execute("INSERT INTO schedules (id, environment_id, flow_id, name, recurrence, time_zone, created_by, created_at, updated_at) "
           "VALUES ('sc-1', 'env-p', 'fl-1', 'daily', '{\"kind\":\"daily\"}', 'America/Sao_Paulo', 'u', 0, 0)")
db.execute("INSERT INTO schedule_fires VALUES ('sf-1', 'sc-1', 1000, 1001, 'run_created', NULL)")
check("a nominal fire time produces one fire across restarts", refused(db, "INSERT INTO schedule_fires VALUES ('sf-2', 'sc-1', 1000, 1002, 'run_created', NULL)"))
check("a recurrence must be valid JSON", refused(db,
      "INSERT INTO schedules (id, environment_id, flow_id, name, recurrence, time_zone, created_by, created_at, updated_at) VALUES ('sc-2', 'env-p', 'fl-1', 'x', 'not json', 'UTC', 'u', 0, 0)"))

# ---- access control
db.execute("INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES ('us-1', 'ana', 'Ana', 'local', 'hash', 0)")
db.execute("INSERT INTO role_grants VALUES ('rg-1', 'us-1', NULL, 'operator', 'env-p', NULL, 'admin', 0)")
check("the same grant on the whole environment cannot be repeated (NULL folder included)", refused(db, "INSERT INTO role_grants VALUES ('rg-2', 'us-1', NULL, 'operator', 'env-p', NULL, 'admin', 0)"))
check("the same role on a folder is another grant (DEC-37)", accepted(db, "INSERT INTO role_grants VALUES ('rg-3', 'us-1', NULL, 'operator', 'env-p', 'fo-1', 'admin', 0)"))
check("a grant needs exactly one of user or group", refused(db, "INSERT INTO role_grants VALUES ('rg-4', 'us-1', 'S-1-5-21', 'reader', 'env-p', NULL, 'admin', 0)"))
check("a role outside the six is refused", refused(db, "INSERT INTO role_grants VALUES ('rg-5', 'us-1', NULL, 'superuser', 'env-p', NULL, 'admin', 0)"))
check("a directory user needs a SID, a local user needs a password hash", refused(db,
      "INSERT INTO users (id, username, display_name, kind, created_at) VALUES ('us-2', 'bob', 'Bob', 'directory', 0)") and refused(db,
      "INSERT INTO users (id, username, display_name, kind, created_at) VALUES ('us-3', 'eve', 'Eve', 'local', 0)"))
check("a token has exactly one owner", refused(db,
      "INSERT INTO api_tokens (id, name, prefix, secret_hash, created_by, created_at, expires_at) VALUES ('tk-1', 't', 'p1', 'h', 'u', 0, 1)"))
check("a token always expires (RF-019): expires_at is required", refused(db,
      "INSERT INTO api_tokens (id, owner_user_id, name, prefix, secret_hash, created_by, created_at) VALUES ('tk-2', 'us-1', 't', 'p2', 'h', 'u', 0)"))

db.execute("INSERT INTO service_accounts (id, name, created_by, created_at) VALUES ('sa-1', 'erp-trigger', 'u', 0)")
db.execute("INSERT INTO api_tokens (id, owner_service_account_id, name, prefix, secret_hash, created_by, created_at, expires_at) VALUES ('tk-9', 'sa-1', 'erp', 'p9', 'h', 'u', 0, 1)")
check("a token scope names one flow of one environment (CA-017.4)", accepted(db,
      "INSERT INTO token_scopes VALUES ('tk-9', 'run.trigger', 'env-p', 'fl-1', NULL)"))
check("the same scope is not repeated (NULL folder included)", refused(db, "INSERT INTO token_scopes VALUES ('tk-9', 'run.trigger', 'env-p', 'fl-1', NULL)"))
check("a scope is a flow or a folder, not both", refused(db, "INSERT INTO token_scopes VALUES ('tk-9', 'history.view', 'env-p', 'fl-1', 'fo-1')"))
check("a service account cannot be given an administrative permission (Q-AP.6)", refused(db,
      "INSERT INTO token_scopes VALUES ('tk-9', 'secrets.write', 'env-p', NULL, NULL)"))
check("a revoked token's scopes go with the token", accepted(db, "DELETE FROM api_tokens WHERE id = 'tk-9'") and
      db.execute("SELECT COUNT(*) FROM token_scopes").fetchone()[0] == 0)

# ---- audit trail (RF-020)
db.execute("INSERT INTO audit_events (at, actor_kind, actor_label, action, source, result) VALUES (1, 'user', 'Ana', 'auth.login', 'ui', 'allowed')")
check("an audit record cannot be updated", refused(db, "UPDATE audit_events SET result = 'denied' WHERE id = 1", expect="append-only"))
check("an audit record cannot be deleted", refused(db, "DELETE FROM audit_events WHERE id = 1", expect="append-only"))
db.execute("INSERT INTO maintenance_flags VALUES ('audit_purge', 1)")
check("the retention purge can delete when the core raises the maintenance flag", accepted(db, "DELETE FROM audit_events WHERE id = 1"))
db.execute("UPDATE maintenance_flags SET on_ = 0 WHERE name = 'audit_purge'")
db.execute("INSERT INTO audit_events (at, actor_kind, actor_label, action, source, result) VALUES (2, 'user', 'Ana', 'auth.login', 'ui', 'allowed')")
check("with the flag lowered, deletion is refused again", refused(db, "DELETE FROM audit_events WHERE id = 2", expect="append-only"))
check("an audit detail must be valid JSON", refused(db,
      "INSERT INTO audit_events (at, actor_kind, actor_label, action, source, result, detail) VALUES (3, 'user', 'Ana', 'x', 'ui', 'allowed', 'oops')"))

# ---- promotion (ADR-010), catalog (RF-024)
db.execute("INSERT INTO promotion_keys (id, key_id, provider, key_name, spki, status, created_at) VALUES ('pk-1', 'sha256:a', 'p', 'k1', x'00', 'active', 0)")
check("only one active promotion key", refused(db, "INSERT INTO promotion_keys (id, key_id, provider, key_name, spki, status, created_at) VALUES ('pk-2', 'sha256:b', 'p', 'k2', x'00', 'active', 0)"))
check("a retired key can coexist with the active one", accepted(db, "INSERT INTO promotion_keys (id, key_id, provider, key_name, spki, status, created_at) VALUES ('pk-3', 'sha256:c', 'p', 'k3', x'00', 'retired', 0)"))
db.execute("INSERT INTO promotion_packages VALUES ('pp-1', 'pkg-uuid', 'imported', NULL, 'sha256:a', 'f', '1', 'sha256:aa', 'zz', 'imported', NULL, 0, 'os')")
check("a package id is imported once (ADR-010)", refused(db, "INSERT INTO promotion_packages VALUES ('pp-2', 'pkg-uuid', 'imported', NULL, 'sha256:a', 'f', '1', 'sha256:aa', 'zz', 'imported', NULL, 0, 'os')"))
check("re-importing is recorded as already_imported", accepted(db, "INSERT INTO promotion_packages VALUES ('pp-3', 'pkg-uuid', 'imported', NULL, 'sha256:a', 'f', '1', 'sha256:aa', 'zz', 'already_imported', NULL, 0, 'os')"))
db.execute("INSERT INTO catalog_entries VALUES ('ce-1', 'library', 'requests', '2.32.3', 'h', 'Apache-2.0', 'repository', NULL, 'admin', 0)")
db.execute("INSERT INTO step_types VALUES ('st-1', 'env-p', 'http.request', 'standard', NULL, 0)")
db.execute("INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, created_by, created_at) "
           "VALUES ('sv-1', 'st-1', '1.0.0', '{}', 'h', 'h', 'automatrpa/step/v1', 'u', 0)")
db.execute("INSERT INTO step_type_libraries VALUES ('sv-1', 'ce-1')")
check("a library used by a published step type cannot be removed (RF-024)", refused(db, "DELETE FROM catalog_entries WHERE id = 'ce-1'"))
check("a step type version cannot be updated", refused(db, "UPDATE step_type_versions SET idempotent = 1 WHERE id = 'sv-1'", expect="immutable"))
check("a step type is idempotent only when declared (Q-05): default is 0", db.execute("SELECT idempotent FROM step_type_versions WHERE id = 'sv-1'").fetchone()[0] == 0)

# ---- state variables (RF-028)
db.execute("INSERT INTO state_variables (id, environment_id, scope, flow_id, name, type, value, updated_by, updated_at) VALUES ('sv-a', 'env-p', 'flow', 'fl-1', 'last_id', 'int', '0', 'u', 0)")
check("a flow variable needs a flow, a global one must not have it", refused(db,
      "INSERT INTO state_variables (id, environment_id, scope, flow_id, name, type, value, updated_by, updated_at) VALUES ('sv-b', 'env-p', 'global', 'fl-1', 'g', 'int', '0', 'u', 0)"))
check("a variable name is unique per scope", refused(db,
      "INSERT INTO state_variables (id, environment_id, scope, flow_id, name, type, value, updated_by, updated_at) VALUES ('sv-c', 'env-p', 'flow', 'fl-1', 'last_id', 'int', '1', 'u', 0)"))
check("compare-and-set loses when the expected revision is stale (CA-028.3)",
      db.execute("UPDATE state_variables SET value = '5', value_revision = value_revision + 1 WHERE id = 'sv-a' AND value_revision = 99").rowcount == 0)

# ---- published state machines
sm = db.execute("SELECT entity_kind, COUNT(*) FROM state_machine GROUP BY entity_kind ORDER BY entity_kind").fetchall()
check("state machines are published as data (CA-023.3)", sm == [("attempt", 7), ("run", 7), ("step_run", 12)], str(sm))

# ---- run store
rs = sqlite3.connect(":memory:", isolation_level=None)
rs.executescript(open(os.path.join(HERE, "run-store.sql"), encoding="utf-8").read())
check("run-store.sql loads (FTS5 available)", True)
rs.execute("INSERT INTO step_outputs VALUES ('sr-1', 'body', 'object', '{\"a\":1}', NULL, NULL)")
check("a step output cannot be changed by another step (CA-010.2)", refused(rs, "UPDATE step_outputs SET value = '{}' WHERE step_run_id = 'sr-1'", expect="immutable"))
check("table names of tabular outputs are generated, never taken from the step", refused(rs,
      "INSERT INTO output_tables VALUES ('orders; DROP TABLE logs', 'sr-1', 'o', '[]', 0)") and accepted(rs, "INSERT INTO output_tables VALUES ('t_1', 'sr-1', 'orders', '[]', 0)"))
rs.execute("INSERT INTO logs VALUES ('at-1', 1, 0, 'info', 'step', 'event: forged\ndata: {}', NULL, 0)")
check("a log line with newlines is stored as one row (T-09)", rs.execute("SELECT COUNT(*) FROM logs").fetchone()[0] == 1)
check("log lines are resumed by position (ADR-009)", [r[0] for r in rs.execute("SELECT seq FROM logs WHERE attempt_id = 'at-1' AND seq > 0 ORDER BY seq")] == [1])
check("log level outside the four is refused", refused(rs, "INSERT INTO logs VALUES ('at-1', 2, 0, 'fatal', 'step', 'x', NULL, 0)"))

print(f"\n{'ALL CHECKS PASSED' if not failures else str(failures) + ' CHECK(S) FAILED'}")
sys.exit(1 if failures else 0)
