-- Optional restore of the anonymised dev snapshot colorfly_dev_tenant (dev only;
-- AC-E01-03). The file comes from .local/backups/colorfly_dev.bak (git-ignored),
-- mounted read-only at /var/opt/mssql/backup in the sqlserver container.
--   no file          -> prints "... skipped", nothing else happens
--   restore works    -> colorfly_dev_tenant replaced from the file
--   restore fails    -> prints the error and "colorfly_dev_tenant restore failed, skipped".
--       Failure before the SINGLE_USER/RESTORE DATABASE step (unreadable file,
--       no file list): an existing colorfly_dev_tenant is left exactly as it was.
--       Failure at or after that step, or a database that is not ONLINE: it is
--       dropped, so nothing is left RESTORING or stuck in SINGLE_USER.
-- run-init.sh treats a non-zero exit of this script as non-fatal and repeats the
-- cleanup (only for a database not ONLINE, or put into SINGLE_USER here), for RESTORE
-- errors that reach the client despite TRY/CATCH.
SET NOCOUNT ON;
GO

DECLARE @bak nvarchar(260) = N'/var/opt/mssql/backup/colorfly_dev.bak';
DECLARE @dataDir nvarchar(260) = N'/var/opt/mssql/data/';

IF NOT EXISTS (SELECT 1 FROM sys.dm_os_file_exists(@bak) WHERE file_exists = 1)
BEGIN
    PRINT N'colorfly_dev_tenant: no backup at ' + @bak + N', skipped';
    RETURN;
END;

-- RESTORE FILELISTONLY result set (SQL Server 2016 and later, 22 columns).
DECLARE @files TABLE (
    LogicalName nvarchar(128), PhysicalName nvarchar(260), Type char(1), FileGroupName nvarchar(128),
    Size numeric(20, 0), MaxSize numeric(20, 0), FileId bigint, CreateLSN numeric(25, 0), DropLSN numeric(25, 0),
    UniqueId uniqueidentifier, ReadOnlyLSN numeric(25, 0), ReadWriteLSN numeric(25, 0), BackupSizeInBytes bigint,
    SourceBlockSize int, FileGroupId int, LogGroupGUID uniqueidentifier, DifferentialBaseLSN numeric(25, 0),
    DifferentialBaseGUID uniqueidentifier, IsReadOnly bit, IsPresent bit, TDEThumbprint varbinary(32),
    SnapshotUrl nvarchar(360));

-- 1 once this run starts changing colorfly_dev_tenant (SINGLE_USER, then RESTORE).
DECLARE @touched bit = 0;

BEGIN TRY
    INSERT INTO @files
    EXEC sys.sp_executesql N'RESTORE FILELISTONLY FROM DISK = @bak;', N'@bak nvarchar(260)', @bak = @bak;

    -- Every file moves under the data directory: colorfly_dev_tenant_<FileId>.mdf/.ndf/.ldf
    DECLARE @moves nvarchar(max) = (
        SELECT STRING_AGG(CONVERT(nvarchar(max),
                   N'MOVE N''' + REPLACE(LogicalName, N'''', N'''''') + N''' TO N''' + @dataDir
                   + N'colorfly_dev_tenant_' + CAST(FileId AS nvarchar(20))
                   + CASE WHEN Type = 'L' THEN N'.ldf' WHEN FileId = 1 THEN N'.mdf' ELSE N'.ndf' END + N''''), N', ')
        FROM @files);
    IF @moves IS NULL
        THROW 50000, N'the backup lists no database files', 1;

    IF DB_ID(N'colorfly_dev_tenant') IS NOT NULL
       AND DATABASEPROPERTYEX(N'colorfly_dev_tenant', 'Status') = 'ONLINE'
        ALTER DATABASE colorfly_dev_tenant SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    SET @touched = 1; -- after SINGLE_USER succeeded: a failure up to here changed nothing

    DECLARE @restore nvarchar(max) =
        N'RESTORE DATABASE colorfly_dev_tenant FROM DISK = @bak WITH ' + @moves + N', REPLACE, RECOVERY;';
    EXEC sys.sp_executesql @restore, N'@bak nvarchar(260)', @bak = @bak;

    ALTER DATABASE colorfly_dev_tenant SET MULTI_USER;
    PRINT N'colorfly_dev_tenant restored from ' + @bak;
END TRY
BEGIN CATCH
    PRINT CONCAT(N'colorfly_dev_tenant: restore error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE());
    BEGIN TRY
        IF DB_ID(N'colorfly_dev_tenant') IS NULL
            PRINT N'colorfly_dev_tenant: no database present';
        ELSE IF @touched = 0 AND DATABASEPROPERTYEX(N'colorfly_dev_tenant', 'Status') = 'ONLINE'
            PRINT N'colorfly_dev_tenant: restore did not start, existing database left unchanged';
        ELSE
        BEGIN
            IF DATABASEPROPERTYEX(N'colorfly_dev_tenant', 'Status') = 'ONLINE'
                ALTER DATABASE colorfly_dev_tenant SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DROP DATABASE colorfly_dev_tenant;
            PRINT N'colorfly_dev_tenant: incomplete database dropped';
        END;
    END TRY
    BEGIN CATCH
        PRINT CONCAT(N'colorfly_dev_tenant: cleanup error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE());
    END CATCH;
    PRINT N'colorfly_dev_tenant restore failed, skipped';
END CATCH;
GO
