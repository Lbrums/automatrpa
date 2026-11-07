-- AutomatRPA vault store, format arp-vault/1 (ADR-012, DEC-81). Schema version 1.
--
-- One SQLite file, vault.db, owned by the vault module (Data model, section 2). The platform database keeps
-- the metadata of each secret (secrets, secret_flows); this file keeps only encrypted material. Opened with
-- secure_delete on (ADR-012, decision 1; PoC-08 F-8) and synchronous FULL. PRAGMA user_version holds the schema
-- version.
--
-- Key hierarchy (ADR-012, decision 1):
--   protector (RSA key, CNG on Windows)  --wraps-->  master key (AES-256, one active)
--   recovery key (RSA-3072, private part kept off the server)  --wraps-->  every master key
--   master key  --wraps-->  one data key per secret version (AES-256-GCM)
--   data key    --encrypts-->  the value (AES-256-GCM)
-- Every AES-GCM blob is nonce (12 bytes) | tag (16 bytes) | ciphertext, and its associated data binds it to the
-- format, the vault, the secret, the version, the environment, the kind and, for a data key, the master key.
-- RSA-OAEP (SHA-256) wraps carry the vault id and the master key id inside the plaintext, checked on unwrap.

CREATE TABLE vault (
  singleton  INTEGER PRIMARY KEY CHECK (singleton = 1),
  id         TEXT    NOT NULL,                       -- vault id, in the associated data of every blob
  format     TEXT    NOT NULL CHECK (format = 'arp-vault/1'),
  created_at INTEGER NOT NULL
) STRICT;

-- Recovery key pairs (ADR-012, decision 3). Only the public key is here.
CREATE TABLE recovery_keys (
  id         TEXT PRIMARY KEY,
  public_key BLOB    NOT NULL,                       -- SubjectPublicKeyInfo (DER)
  state      TEXT    NOT NULL CHECK (state IN ('active', 'retired')),
  created_at INTEGER NOT NULL
) STRICT;
CREATE UNIQUE INDEX recovery_keys_one_active ON recovery_keys (state) WHERE state = 'active';

-- Master keys. A retired key keeps its recovery copy, so a backup from before a rotation stays restorable.
CREATE TABLE master_keys (
  id              TEXT PRIMARY KEY,
  state           TEXT    NOT NULL CHECK (state IN ('active', 'retired')),
  recovery_key_id TEXT    NOT NULL REFERENCES recovery_keys (id),
  recovery_copy   BLOB    NOT NULL,                  -- the key wrapped with the recovery public key
  created_at      INTEGER NOT NULL,
  retired_at      INTEGER
) STRICT;
CREATE UNIQUE INDEX master_keys_one_active ON master_keys (state) WHERE state = 'active';

-- Protectors of the master key (ADR-012, decision 2). A pending protector is registered by the administrator
-- with its public key only; the core wraps the master key for it and activates it (decision 5).
CREATE TABLE protectors (
  id           TEXT PRIMARY KEY,
  kind         TEXT    NOT NULL,                     -- key storage: 'cng', 'tpm', 'hsm', or a test kind
  key_name     TEXT    NOT NULL,                     -- name of the key in its store
  public_key   BLOB    NOT NULL,                     -- SubjectPublicKeyInfo (DER)
  state        TEXT    NOT NULL CHECK (state IN ('pending', 'active', 'retired')),
  created_at   INTEGER NOT NULL,
  activated_at INTEGER,
  retired_at   INTEGER,
  UNIQUE (kind, key_name)
) STRICT;

-- The active master key wrapped for each active protector. Retired keys and protectors have no row here.
CREATE TABLE master_key_wraps (
  master_key_id TEXT NOT NULL REFERENCES master_keys (id),
  protector_id  TEXT NOT NULL REFERENCES protectors (id),
  wrapped       BLOB NOT NULL,
  PRIMARY KEY (master_key_id, protector_id)
) STRICT, WITHOUT ROWID;

-- Secret values. Replacing a secret writes the next version and deletes the older ones in the same
-- transaction (Q-12.6); deleting the row deletes the data key, so the value can no longer be decrypted.
CREATE TABLE secret_values (
  secret_id      TEXT    NOT NULL,                   -- secrets.id of the platform database, or a vault-internal id
  version        INTEGER NOT NULL CHECK (version >= 1),
  environment_id TEXT    NOT NULL,
  kind           TEXT    NOT NULL,                   -- secrets.type, or 'second_factor' (RF-019)
  master_key_id  TEXT    NOT NULL REFERENCES master_keys (id),
  data_key       BLOB    NOT NULL,                   -- the data key wrapped with the master key
  value          BLOB    NOT NULL,                   -- the value encrypted with the data key
  created_at     INTEGER NOT NULL,
  PRIMARY KEY (secret_id, version)
) STRICT, WITHOUT ROWID;
CREATE INDEX secret_values_by_master_key ON secret_values (master_key_id);
