-- Fake tenants colorfly_fake_a and colorfly_fake_b (dev and CI only; idempotent).
-- Design 7.6 and test plan 5.2.1 (DM-A / DM-B). Synthetic data only.
-- sqlcmd variables from run-init.sh: $(TenantPassword), $(InitDir).
--   ai_reader_fake_a / ai_reader_fake_b: member of the role ai_reader in their own
--       tenant only (GRANT SELECT ON SCHEMA::ai); no user in the other tenant.
--   colorfly_migrator: db_datareader on both fake tenants, the test-only admin path
--       of the integration tests and scripts/dev/check-stack.sh (dev/CI only).
-- Per tenant, through :r with :setvar (the same files for both databases):
--   02a_dbo_tables.sql     real portal table shapes (generated once)
--   02b_fixture_data.sql   plan fixture, inserted only while TBL_DEALER_MAPPING is empty
--   02c_tenant_access.sql  schema ai, role ai_reader, users, guest disabled
-- $(TenantMarker) (A or B) drives the per-tenant values and the LMU marker.
-- Re-running keeps objects and rows and resets the login passwords to .env.
SET NOCOUNT ON;
GO

IF DB_ID(N'colorfly_fake_a') IS NULL
    CREATE DATABASE colorfly_fake_a;
GO

IF DB_ID(N'colorfly_fake_b') IS NULL
    CREATE DATABASE colorfly_fake_b;
GO

IF SUSER_ID(N'ai_reader_fake_a') IS NULL
    CREATE LOGIN ai_reader_fake_a
        WITH PASSWORD = N'$(TenantPassword)', DEFAULT_DATABASE = colorfly_fake_a,
             CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
ELSE
    ALTER LOGIN ai_reader_fake_a WITH PASSWORD = N'$(TenantPassword)';
GO

IF SUSER_ID(N'ai_reader_fake_b') IS NULL
    CREATE LOGIN ai_reader_fake_b
        WITH PASSWORD = N'$(TenantPassword)', DEFAULT_DATABASE = colorfly_fake_b,
             CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;
ELSE
    ALTER LOGIN ai_reader_fake_b WITH PASSWORD = N'$(TenantPassword)';
GO

-- ---------------------------------------------------------------- tenant A
:setvar TenantDb colorfly_fake_a
:setvar TenantMarker A
:setvar ReaderLogin ai_reader_fake_a
USE colorfly_fake_a;
GO
:r $(InitDir)/02a_dbo_tables.sql
:r $(InitDir)/02b_fixture_data.sql
:r $(InitDir)/02c_tenant_access.sql
:r $(InitDir)/02d_testclient_login.sql

-- ---------------------------------------------------------------- tenant B
:setvar TenantDb colorfly_fake_b
:setvar TenantMarker B
:setvar ReaderLogin ai_reader_fake_b
USE colorfly_fake_b;
GO
:r $(InitDir)/02a_dbo_tables.sql
:r $(InitDir)/02b_fixture_data.sql
:r $(InitDir)/02c_tenant_access.sql
:r $(InitDir)/02d_testclient_login.sql

USE master;
GO

PRINT 'colorfly_fake_a, colorfly_fake_b: tables, fixture and reader logins ready';
GO
