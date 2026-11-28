-- M6 one step of a flow version run alone from the IDE (RF-025, CA-025.4, DEC-132 provisional): the node the run
-- executes instead of the whole flow, with inputs given or captured from an earlier step run (kept in the run store
-- under the pseudo step run 'isolated:<node>'). NULL for every other run. Only in the development environment
-- (CA-025.3). Migration 1 remains immutable.
ALTER TABLE runs ADD COLUMN isolated_node_id TEXT;
