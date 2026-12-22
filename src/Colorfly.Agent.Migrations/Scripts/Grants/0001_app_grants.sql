-- Rights of the runtime login colorfly_app (BR-OPS-E01-13). Re-run on every
-- migrate, so every statement is idempotent. No DDL anywhere; on audit only
-- SELECT and INSERT, with UPDATE and DELETE denied (BR-AUD-E13-04).
IF USER_ID(N'colorfly_app') IS NULL
    CREATE USER colorfly_app FOR LOGIN colorfly_app;
GO

GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::app TO colorfly_app;
GRANT SELECT, INSERT ON SCHEMA::audit TO colorfly_app;
GRANT SELECT, INSERT, UPDATE, DELETE, EXECUTE ON SCHEMA::hangfire TO colorfly_app;
GRANT SELECT ON SCHEMA::ops TO colorfly_app;
DENY ALTER ON SCHEMA::app TO colorfly_app;
DENY UPDATE, DELETE, ALTER ON SCHEMA::audit TO colorfly_app;
DENY ALTER ON SCHEMA::ops TO colorfly_app;
GO

-- The calls refer to their price, so a price that was used must stay as it is.
DENY UPDATE, DELETE ON app.price TO colorfly_app;
GO

-- Row-level security (FR-SEC-009, E15 §3.7; objects from agent script 0026). The role colorfly_ops_role of the
-- system connection gets the rights of the app, and no more.
IF DATABASE_PRINCIPAL_ID(N'colorfly_ops_role') IS NOT NULL
BEGIN
    GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::app TO colorfly_ops_role;
    GRANT SELECT, INSERT ON SCHEMA::audit TO colorfly_ops_role;
    DENY ALTER ON SCHEMA::app TO colorfly_ops_role;
    DENY UPDATE, DELETE, ALTER ON SCHEMA::audit TO colorfly_ops_role;
    DENY UPDATE, DELETE ON app.price TO colorfly_ops_role;
END
GO

-- Without a login colorfly_ops (dev, CI), the service opens its system connection as colorfly_app and impersonates the
-- database user colorfly_ops, never pooled. Once that login exists (production, ConnectionStrings:AgentDbOps), the app
-- loses the right.
IF DATABASE_PRINCIPAL_ID(N'colorfly_ops') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'colorfly_ops' AND authentication_type = 0)
       AND SUSER_ID(N'colorfly_ops') IS NULL
        GRANT IMPERSONATE ON USER::colorfly_ops TO colorfly_app;
    ELSE
        REVOKE IMPERSONATE ON USER::colorfly_ops TO colorfly_app;
END
GO

-- The yes-or-no question about ids of other tenants (security.foreign_id_access). Nothing else in schema sec.
IF OBJECT_ID(N'sec.count_foreign_reference', N'P') IS NOT NULL
    GRANT EXECUTE ON sec.count_foreign_reference TO colorfly_app;
GO
