-- Included by 02_fake_tenants.sql once per fake tenant (not run on its own: the
-- sqlinit glob skips 02c_*). Idempotent.
-- sqlcmd variables: $(TenantDb), $(ReaderLogin).
--   schema ai (owned by dbo; its views come from 05_ai_views.sql)
--   role ai_reader with SELECT on SCHEMA::ai only; $(ReaderLogin) its only member
--   colorfly_migrator: db_datareader (dev/CI test-only admin path)
--   guest: CONNECT revoked, so a login without a user here cannot USE this DB (916)
USE [$(TenantDb)];
GO

IF SCHEMA_ID(N'ai') IS NULL
    EXEC (N'CREATE SCHEMA ai AUTHORIZATION dbo;');
GO

IF DATABASE_PRINCIPAL_ID(N'ai_reader') IS NULL
    CREATE ROLE ai_reader AUTHORIZATION dbo;
GO

GRANT SELECT ON SCHEMA::ai TO ai_reader;
GO

IF USER_ID(N'$(ReaderLogin)') IS NULL
    CREATE USER [$(ReaderLogin)] FOR LOGIN [$(ReaderLogin)] WITH DEFAULT_SCHEMA = ai;
GO

IF IS_ROLEMEMBER(N'ai_reader', N'$(ReaderLogin)') = 0
    ALTER ROLE ai_reader ADD MEMBER [$(ReaderLogin)];
GO

IF USER_ID(N'colorfly_migrator') IS NULL
    CREATE USER colorfly_migrator FOR LOGIN colorfly_migrator;
GO

IF IS_ROLEMEMBER(N'db_datareader', N'colorfly_migrator') = 0
    ALTER ROLE db_datareader ADD MEMBER colorfly_migrator;
GO

REVOKE CONNECT FROM guest;
GO

PRINT N'$(TenantDb): schema ai, role ai_reader and users ready';
GO
