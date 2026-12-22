-- Tamper evidence of the audit tables (E13 BR-AUD-E13-05/06, FR-AUD-002).
--
-- Hash-chain mode (Audit:Mode = hashchain, or auto on a server before SQL Server 2022): every row of audit_run and of
-- audit_event gets its place in the chain of its table, chain_seq 1, 2, 3 ..., and
--     row_hash = SHA-256(prev_hash || canonical JSON of the row),
-- where prev_hash is the row_hash of row chain_seq - 1 (32 zero bytes for row 1). One writer at a time, under
-- sp_getapplock('audit-chain'). Rows of ledger mode keep chain_seq, prev_hash and row_hash NULL. A ledger table takes no
-- new column that is NOT NULL (see 0013), so chain_seq is NULL-able; the filtered unique indexes keep one row per place
-- and per prev_hash.
--
-- Ledger mode: `audit verify` and the daily `ledger-digest-export` run on the system connection (colorfly_ops_role),
-- which may read the ledger and generate its digest (VIEW LEDGER CONTENT covers both). sp_verify_database_ledger also needs snapshot isolation, which the
-- migration runner turns on outside a transaction (ALTER DATABASE cannot run in one).
ALTER TABLE audit.audit_run ADD chain_seq bigint NULL;
ALTER TABLE audit.audit_event ADD chain_seq bigint NULL;
GO

CREATE UNIQUE INDEX UX_audit_run_chain_seq ON audit.audit_run (chain_seq) WHERE chain_seq IS NOT NULL;
CREATE UNIQUE INDEX UX_audit_run_prev_hash ON audit.audit_run (prev_hash) WHERE prev_hash IS NOT NULL;
CREATE UNIQUE INDEX UX_audit_event_chain_seq ON audit.audit_event (chain_seq) WHERE chain_seq IS NOT NULL;
CREATE UNIQUE INDEX UX_audit_event_prev_hash ON audit.audit_event (prev_hash) WHERE prev_hash IS NOT NULL;
GO

GRANT VIEW LEDGER CONTENT TO colorfly_ops_role;
GO
