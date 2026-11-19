-- M3 durable rolling login failure windows (RF-019, CA-019.3, DEC-112 provisional).
-- Migration 1 remains immutable. At most FailureLimit recent rows per active local user are retained.
CREATE TABLE auth_login_failures (
  id      INTEGER PRIMARY KEY,
  user_id TEXT NOT NULL REFERENCES users (id) ON DELETE CASCADE,
  at      INTEGER NOT NULL
) STRICT;
CREATE INDEX auth_login_failures_user_at ON auth_login_failures (user_id, at);
