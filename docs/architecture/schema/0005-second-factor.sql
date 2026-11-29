-- M7 optional second factor of local people (RF-019, DEC-144 provisional): the secret itself is a value of the vault
-- module (vault.db, kind 'second_factor', ADR-012), never in this database, so users.second_factor_secret stays
-- NULL. 'pending' between the start of the enrollment and its first code; 'active' once a code was given. The last
-- step accepted refuses a code given twice. Migration 1 remains immutable.
ALTER TABLE users ADD COLUMN second_factor_state TEXT CHECK (second_factor_state IN ('pending', 'active'));
ALTER TABLE users ADD COLUMN second_factor_step INTEGER;
