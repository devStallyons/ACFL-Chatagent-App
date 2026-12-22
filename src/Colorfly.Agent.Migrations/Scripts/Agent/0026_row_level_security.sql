-- Row-level security on the tenant tables of the agent database (FR-SEC-009, DATA-003, DR-0053; E15 §3.7, §6.2).
--
-- A connection sees and writes only the rows whose tenant_id equals SESSION_CONTEXT(N'tenant_id'), which the
-- service sets read-only when it opens a tenant connection (IAgentDbConnectionFactory.OpenForTenantAsync). Without
-- the context a query returns no tenant row and an insert fails (error 33504). The database role colorfly_ops_role
-- (the named jobs of the system connection) and db_owner (the migrator, which can drop the policy anyway) see every
-- tenant.
--
-- Every step checks first, so the script can run again on a database in any state.
--
-- ADDING A TENANT TABLE: a later script that creates a table with tenant_id ends with
--     EXEC sec.protect_tenant_table N'app.<table>';
-- which adds the FILTER and the BLOCK predicates once. The RLS coverage test (TC-SEC-068) fails, naming the table,
-- for any table with a tenant_id column that the policy does not cover. Only the audit schema is exempt (see the
-- list in the test): append-only ledger tables that colorfly_app cannot change and no tenant request reads.

-- The role of the system connection, and its database user. The user maps to the login colorfly_ops when that login
-- exists (production); otherwise it has no login and the service impersonates it (grant script 0001).
IF DATABASE_PRINCIPAL_ID(N'colorfly_ops_role') IS NULL
    CREATE ROLE colorfly_ops_role AUTHORIZATION dbo;
GO

IF DATABASE_PRINCIPAL_ID(N'colorfly_ops') IS NULL
BEGIN
    IF SUSER_ID(N'colorfly_ops') IS NOT NULL
        EXEC(N'CREATE USER colorfly_ops FOR LOGIN colorfly_ops');
    ELSE
        EXEC(N'CREATE USER colorfly_ops WITHOUT LOGIN');
END
GO

IF IS_ROLEMEMBER(N'colorfly_ops_role', N'colorfly_ops') = 0
    ALTER ROLE colorfly_ops_role ADD MEMBER colorfly_ops;
GO

IF SCHEMA_ID(N'sec') IS NULL
    EXEC(N'CREATE SCHEMA sec AUTHORIZATION dbo');
GO

-- The predicate (E15 §6.2), extended by db_owner. A function bound to a policy cannot be altered, so it is only created.
IF OBJECT_ID(N'sec.fn_tenant_access', N'IF') IS NULL
    EXEC(N'
CREATE FUNCTION sec.fn_tenant_access(@tenant_id uniqueidentifier)
RETURNS TABLE
WITH SCHEMABINDING
AS RETURN
    SELECT 1 AS allowed
    WHERE @tenant_id = CAST(SESSION_CONTEXT(N''tenant_id'') AS uniqueidentifier)
       OR IS_MEMBER(N''colorfly_ops_role'') = 1
       OR IS_MEMBER(N''db_owner'') = 1;');
GO

-- Adds a table to the policy: the FILTER predicate and the BLOCK predicates AFTER INSERT, AFTER UPDATE and BEFORE
-- DELETE (E15 §3.7 step 2). Each one only when it is missing.
CREATE OR ALTER PROCEDURE sec.protect_tenant_table @table nvarchar(256)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int = OBJECT_ID(@table, N'U');
    IF @id IS NULL
        THROW 50260, N'sec.protect_tenant_table: no such table.', 1;
    IF COL_LENGTH(@table, N'tenant_id') IS NULL
        THROW 50261, N'sec.protect_tenant_table: the table has no tenant_id column.', 1;

    DECLARE @name nvarchar(300) = QUOTENAME(OBJECT_SCHEMA_NAME(@id)) + N'.' + QUOTENAME(OBJECT_NAME(@id));
    DECLARE @policy int = OBJECT_ID(N'sec.tenant_isolation', N'SP');
    DECLARE @sql nvarchar(max);

    IF @policy IS NULL
    BEGIN
        SET @sql = N'CREATE SECURITY POLICY sec.tenant_isolation ADD FILTER PREDICATE sec.fn_tenant_access(tenant_id) ON ' + @name
            + N' WITH (STATE = ON, SCHEMABINDING = ON);';
        EXEC(@sql);
        SET @policy = OBJECT_ID(N'sec.tenant_isolation', N'SP');
    END

    DECLARE @wanted TABLE (predicate_type int NOT NULL, operation int NULL, clause nvarchar(60) NOT NULL);
    INSERT INTO @wanted VALUES
        (0, NULL, N'FILTER PREDICATE'),
        (1, 1, N'BLOCK PREDICATE'),
        (1, 2, N'BLOCK PREDICATE'),
        (1, 4, N'BLOCK PREDICATE');

    DECLARE @type int, @operation int, @clause nvarchar(60);
    DECLARE wanted CURSOR LOCAL FAST_FORWARD FOR
        SELECT w.predicate_type, w.operation, w.clause FROM @wanted AS w
        WHERE NOT EXISTS (SELECT 1 FROM sys.security_predicates AS p
                          WHERE p.object_id = @policy AND p.target_object_id = @id
                            AND p.predicate_type = w.predicate_type AND ISNULL(p.operation, 0) = ISNULL(w.operation, 0));
    OPEN wanted;
    FETCH NEXT FROM wanted INTO @type, @operation, @clause;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @sql = N'ALTER SECURITY POLICY sec.tenant_isolation ADD ' + @clause + N' sec.fn_tenant_access(tenant_id) ON ' + @name
            + CASE @operation WHEN 1 THEN N' AFTER INSERT' WHEN 2 THEN N' AFTER UPDATE' WHEN 4 THEN N' BEFORE DELETE' ELSE N'' END + N';';
        EXEC(@sql);
        FETCH NEXT FROM wanted INTO @type, @operation, @clause;
    END
    CLOSE wanted;
    DEALLOCATE wanted;
END
GO

-- Every tenant table of 0003 to 0025 (DATA-003). Keep the list in table order of the scripts. Tables of later
-- scripts are added by those scripts (0028 for 0027).
EXEC sec.protect_tenant_table N'app.thread';
EXEC sec.protect_tenant_table N'app.run';
EXEC sec.protect_tenant_table N'app.message';
EXEC sec.protect_tenant_table N'app.message_part';
EXEC sec.protect_tenant_table N'app.conversation_summary';
EXEC sec.protect_tenant_table N'app.last_query_spec';
EXEC sec.protect_tenant_table N'app.result_set';
EXEC sec.protect_tenant_table N'app.result_chunk';
EXEC sec.protect_tenant_table N'app.llm_call';
EXEC sec.protect_tenant_table N'app.query_execution';
EXEC sec.protect_tenant_table N'app.place_alias';
EXEC sec.protect_tenant_table N'app.feedback';
EXEC sec.protect_tenant_table N'app.file';
EXEC sec.protect_tenant_table N'app.usage_daily';
EXEC sec.protect_tenant_table N'app.budget_state';
EXEC sec.protect_tenant_table N'app.tenant_user';
EXEC sec.protect_tenant_table N'app.eval_run';
EXEC sec.protect_tenant_table N'app.contact';
EXEC sec.protect_tenant_table N'app.confirmation';
EXEC sec.protect_tenant_table N'app.delivery';
EXEC sec.protect_tenant_table N'app.delivery_event';
EXEC sec.protect_tenant_table N'app.alert_state';
EXEC sec.protect_tenant_table N'app.schedule';
EXEC sec.protect_tenant_table N'app.schedule_run';
EXEC sec.protect_tenant_table N'app.voice_transcription';
EXEC sec.protect_tenant_table N'app.voice_vocabulary';
EXEC sec.protect_tenant_table N'app.catalogue_tenant_override';
EXEC sec.protect_tenant_table N'app.catalogue_draft';
EXEC sec.protect_tenant_table N'app.pii_token_map';
GO

-- The one question a tenant connection may ask beyond its tenant: whether an id it was sent belongs to someone else,
-- so that the reach is audited (security.foreign_id_access, E15 §8). It answers with a count and nothing else.
CREATE OR ALTER PROCEDURE sec.count_foreign_reference
    @ref_type varchar(10), @id nvarchar(64), @tenant uniqueidentifier, @user nvarchar(128)
WITH EXECUTE AS N'colorfly_ops'
AS
BEGIN
    SET NOCOUNT ON;
    IF @ref_type = 'thread'
        SELECT COUNT(*) FROM app.thread WHERE thread_id = @id AND NOT (tenant_id = @tenant AND user_id = @user);
    ELSE IF @ref_type = 'run'
        SELECT COUNT(*) FROM app.run WHERE run_id = @id AND NOT (tenant_id = @tenant AND user_id = @user);
    ELSE IF @ref_type = 'result'
        SELECT COUNT(*) FROM app.result_set WHERE handle = CAST(@id AS varchar(30)) AND NOT (tenant_id = @tenant AND user_id = @user);
    ELSE IF @ref_type = 'file'
        SELECT COUNT(*) FROM app.[file] WHERE file_id = CAST(@id AS varchar(30)) AND NOT (tenant_id = @tenant AND user_id = @user);
    ELSE
        THROW 50262, N'sec.count_foreign_reference: unknown reference type.', 1;
END
GO
