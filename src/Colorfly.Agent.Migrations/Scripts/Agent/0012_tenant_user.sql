-- The users seen per tenant, and who is blocked (E14 sections 3.9 and 6). A run whose
-- row scope was resolved adds or updates the row, so last_role is a role that the user
-- really has (DR-0238). A blocked user gets 403 USER_BLOCKED (DR-0100). Times are UTC.
CREATE TABLE app.tenant_user
(
    tenant_id      uniqueidentifier NOT NULL,
    user_id        nvarchar(128)    COLLATE Latin1_General_100_BIN2 NOT NULL,
    last_role      varchar(16)      NOT NULL,
    first_seen_at  datetime2(3)     NOT NULL,
    last_seen_at   datetime2(3)     NOT NULL,
    status         varchar(8)       NOT NULL CONSTRAINT DF_tenant_user_status DEFAULT 'Active' CONSTRAINT CK_tenant_user_status CHECK (status IN ('Active', 'Blocked')),
    blocked_reason nvarchar(500)    NULL,
    blocked_by     nvarchar(128)    NULL,
    blocked_at     datetime2(3)     NULL,
    CONSTRAINT PK_tenant_user PRIMARY KEY (tenant_id, user_id),
    CONSTRAINT CK_tenant_user_blocked CHECK (status = 'Active' OR (blocked_reason IS NOT NULL AND blocked_by IS NOT NULL AND blocked_at IS NOT NULL))
);
GO

-- The users of the runs so far. Only a finished run proves that the scope was resolved.
WITH seen AS (
    SELECT tenant_id, user_id, role,
        MIN(started_at) OVER (PARTITION BY tenant_id, user_id) AS first_seen,
        MAX(started_at) OVER (PARTITION BY tenant_id, user_id) AS last_seen,
        ROW_NUMBER() OVER (PARTITION BY tenant_id, user_id ORDER BY started_at DESC, run_id) AS position
    FROM app.run WHERE status = 'Finished')
INSERT INTO app.tenant_user (tenant_id, user_id, last_role, first_seen_at, last_seen_at)
SELECT tenant_id, user_id, role, first_seen, last_seen FROM seen WHERE position = 1;
GO
