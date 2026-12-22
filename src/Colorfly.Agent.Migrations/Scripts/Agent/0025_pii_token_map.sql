-- The PII token map of a thread (E15 section 6.1, BR-SEC-E15-06, DR-0153). The model sees only tokens
-- [[PII:<kind>:<n>]]; the map turns them back into values for display and for filters. value_enc is
-- encrypted with Data Protection (purpose Colorfly.Pii.TokenMap.v1, tenant and thread), value_hash is
-- an HMAC of the value for the lookup of the same value, seq is n. The rows go with the thread: its
-- deletion and the purge remove them. Times are UTC.
CREATE TABLE app.pii_token_map
(
    tenant_id  uniqueidentifier NOT NULL,
    thread_id  nvarchar(64)     COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_pii_token_map_thread REFERENCES app.thread (thread_id),
    token      varchar(40)      COLLATE Latin1_General_100_BIN2 NOT NULL,
    seq        int              NOT NULL CONSTRAINT CK_pii_token_map_seq CHECK (seq > 0),
    kind       varchar(10)      NOT NULL CONSTRAINT CK_pii_token_map_kind CHECK (kind IN ('name', 'phone', 'email', 'address', 'govId', 'other')),
    value_hash binary(32)       NOT NULL,
    value_enc  varbinary(1024)  NOT NULL,
    created_at datetime2(3)     NOT NULL,
    CONSTRAINT PK_pii_token_map PRIMARY KEY (tenant_id, thread_id, token),
    CONSTRAINT UQ_pii_token_map_value UNIQUE (tenant_id, thread_id, value_hash),
    CONSTRAINT UQ_pii_token_map_seq UNIQUE (tenant_id, thread_id, seq)
);

CREATE INDEX IX_pii_token_map_thread ON app.pii_token_map (thread_id);
GO
