-- Idempotency-Key of the mutating admin API calls (E14 section 5.1): a repeated key of the
-- same admin key within 24 hours gets the stored answer of the first call. status_code is
-- NULL while the first call runs. The body never holds a secret: fields that the API shows
-- only once are removed before it is stored. Expired rows are removed by the next claim.
-- The guards let a database that ran this script under its first name (0020) take it again.
IF OBJECT_ID(N'app.admin_idempotency', N'U') IS NULL
CREATE TABLE app.admin_idempotency
(
    admin_key_id    char(8)         COLLATE Latin1_General_100_BIN2 NOT NULL,
    idempotency_key nvarchar(100)   COLLATE Latin1_General_100_BIN2 NOT NULL,
    request_hash    binary(32)      NOT NULL,
    status_code     smallint        NULL,
    content_type    nvarchar(100)   NULL,
    response_body   nvarchar(max)   NULL,
    response_headers nvarchar(2000) NULL,
    created_at      datetime2(3)    NOT NULL,
    CONSTRAINT PK_admin_idempotency PRIMARY KEY (admin_key_id, idempotency_key)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_admin_idempotency_created' AND object_id = OBJECT_ID(N'app.admin_idempotency'))
CREATE INDEX IX_admin_idempotency_created ON app.admin_idempotency (created_at);
GO
