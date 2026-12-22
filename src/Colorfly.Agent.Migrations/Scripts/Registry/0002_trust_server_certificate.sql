-- A tenant may skip the check of its SQL Server certificate (client decision of 2026-12-17, a relaxation of
-- E02 §7.4 for servers on the client's own infrastructure that have no certificate a client can check).
-- Off for every existing tenant. The connection stays encrypted; the CLI allows it with Encrypt=Mandatory only,
-- because SqlClient checks the certificate under Strict regardless.
ALTER TABLE tenant
    ADD COLUMN sql_trust_server_certificate INTEGER NOT NULL DEFAULT 0 CHECK (sql_trust_server_certificate IN (0, 1));
