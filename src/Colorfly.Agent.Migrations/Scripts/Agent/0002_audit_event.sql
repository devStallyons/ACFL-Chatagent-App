-- Audit events (E13 §6), append-only by ledger: SQL Server itself refuses
-- UPDATE and DELETE for every login (BR-AUD-E13-05, SQL Server 2022 or later).
-- prev_hash and row_hash belong to the hash-chain mode of older servers and
-- stay NULL here. payload_json holds the fields of the event, never a password,
-- secret, hash or ciphertext (BR-AUD-E13-08).
CREATE TABLE audit.audit_event
(
    audit_id      varchar(30)      NOT NULL CONSTRAINT PK_audit_event PRIMARY KEY,
    event_type    varchar(40)      NOT NULL,
    tenant_id     uniqueidentifier NULL,
    actor         varchar(128)     NOT NULL,
    run_id        nvarchar(64)     NULL,
    origin_run_id nvarchar(64)     NULL,
    time_utc      datetime2(3)     NOT NULL,
    outcome       varchar(16)      NOT NULL,
    payload_json  nvarchar(max)    NOT NULL CONSTRAINT CK_audit_event_payload CHECK (ISJSON(payload_json) = 1),
    prev_hash     binary(32)       NULL,
    row_hash      binary(32)       NULL
)
WITH (LEDGER = ON (APPEND_ONLY = ON));
GO
