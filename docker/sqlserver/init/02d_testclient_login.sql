-- Login check of the web test chat client (testclient-relay, Development only). Idempotent.
-- Included by 02_fake_tenants.sql once per fake tenant (the sqlinit glob skips 02d_*). For another tenant database,
-- such as a restored copy, run it by hand as SA:
--   sqlcmd ... -v TenantDb=<database> -v TenantPassword=<COLORFLY_DEV_SQL_TENANT_PASSWORD> -i 02d_testclient_login.sql
-- sqlcmd variables: $(TenantDb), $(TenantPassword).
--
-- testclient_login may read only the columns the sign-in needs, of dbo.TBL_USER_MAS only. It cannot read the ai
-- schema, any other table, or the other columns of TBL_USER_MAS (mobile, IMEI, FCM token, ...).
USE [master];
GO

IF SUSER_ID(N'testclient_login') IS NULL
    CREATE LOGIN testclient_login
        WITH PASSWORD = N'$(TenantPassword)', DEFAULT_DATABASE = [master],
             CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
ELSE
    ALTER LOGIN testclient_login WITH PASSWORD = N'$(TenantPassword)';
GO

USE [$(TenantDb)];
GO

IF USER_ID(N'testclient_login') IS NULL
    CREATE USER testclient_login FOR LOGIN testclient_login;
GO

GRANT SELECT ON dbo.TBL_USER_MAS (USER_CODE, USER_NAME, USER_ROLE, USER_EMAIL, PASSWORD, AF, DF) TO testclient_login;
GO

PRINT N'$(TenantDb): testclient_login may read the sign-in columns of TBL_USER_MAS';
GO
