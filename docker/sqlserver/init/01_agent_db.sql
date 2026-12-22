-- Agent database and its two logins (dev and CI only; idempotent).
-- sqlcmd variables from run-init.sh: $(MigratorPassword), $(AppPassword).
--   colorfly_migrator: db_owner on colorfly_agent, plus dbcreator (dev/CI) so
--                      db migrate --create-if-missing and scratch databases work,
--                      plus VIEW SERVER PERFORMANCE STATE (dev/CI TLS check).
--   colorfly_app:      user in colorfly_agent with no rights; the migrations'
--                      grants script gives it what the agent needs.
-- Re-running keeps objects and resets the passwords to the values in .env.
SET NOCOUNT ON;
GO

IF DB_ID(N'colorfly_agent') IS NULL
    CREATE DATABASE colorfly_agent;
GO

IF SUSER_ID(N'colorfly_migrator') IS NULL
    CREATE LOGIN colorfly_migrator
        WITH PASSWORD = N'$(MigratorPassword)', DEFAULT_DATABASE = colorfly_agent,
             CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
ELSE
    ALTER LOGIN colorfly_migrator WITH PASSWORD = N'$(MigratorPassword)';
GO

IF SUSER_ID(N'colorfly_app') IS NULL
    CREATE LOGIN colorfly_app
        WITH PASSWORD = N'$(AppPassword)', DEFAULT_DATABASE = colorfly_agent,
             CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
ELSE
    ALTER LOGIN colorfly_app WITH PASSWORD = N'$(AppPassword)';
GO

IF IS_SRVROLEMEMBER(N'dbcreator', N'colorfly_migrator') = 0
    ALTER SERVER ROLE dbcreator ADD MEMBER colorfly_migrator;
GO

-- Lets the migrator read its own row of sys.dm_exec_connections (encrypt_option)
-- for the strict-TLS check in scripts/dev/check-stack.sh. Re-granting is a no-op.
GRANT VIEW SERVER PERFORMANCE STATE TO colorfly_migrator;
GO

USE colorfly_agent;
GO

IF USER_ID(N'colorfly_migrator') IS NULL
    CREATE USER colorfly_migrator FOR LOGIN colorfly_migrator;
GO

IF IS_ROLEMEMBER(N'db_owner', N'colorfly_migrator') = 0
    ALTER ROLE db_owner ADD MEMBER colorfly_migrator;
GO

IF USER_ID(N'colorfly_app') IS NULL
    CREATE USER colorfly_app FOR LOGIN colorfly_app;
GO

PRINT 'colorfly_agent: database, logins and users ready';
GO
