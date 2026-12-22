-- Negative-test login (dev and CI only; idempotent). sqlcmd variable: $(TenantPassword).
--   ai_writer_fake_a: db_datawriter on colorfly_fake_a, so the FR-TEN-009 check
--   ("tenant test" refuses a login that can write) has a wrong login to reject.
-- Re-running keeps the user and resets the password to the value in .env.
SET NOCOUNT ON;
GO

IF SUSER_ID(N'ai_writer_fake_a') IS NULL
    CREATE LOGIN ai_writer_fake_a
        WITH PASSWORD = N'$(TenantPassword)', DEFAULT_DATABASE = colorfly_fake_a,
             CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
ELSE
    ALTER LOGIN ai_writer_fake_a WITH PASSWORD = N'$(TenantPassword)';
GO

USE colorfly_fake_a;
GO

IF USER_ID(N'ai_writer_fake_a') IS NULL
    CREATE USER ai_writer_fake_a FOR LOGIN ai_writer_fake_a;
GO

IF IS_ROLEMEMBER(N'db_datawriter', N'ai_writer_fake_a') = 0
    ALTER ROLE db_datawriter ADD MEMBER ai_writer_fake_a;
GO

USE master;
GO

PRINT 'ai_writer_fake_a: db_datawriter on colorfly_fake_a ready';
GO
