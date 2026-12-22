-- ai.v_dynamic_report_columns: the columns of every dynamic-report table dbo.DTBL_*; metadata only, no report rows.
-- Read by the catalogue harvest (FSD E06 section 3.8) and required by the connection test (FSD E02 check 12).
-- Source: sys.tables, sys.columns, sys.types.
--   ordinal_position counts 1..n without gaps, also when a column was dropped. sql_type is the full type text.
-- Needs the role ai_reader. SQL Server shows metadata only to logins with a right on the table itself, so this script
-- also grants VIEW DEFINITION (no SELECT) on each DTBL_* table to ai_reader.
-- RUN THIS SCRIPT AGAIN when the portal creates or re-creates a DTBL_* table: until then its columns are missing here.
CREATE OR ALTER VIEW ai.v_dynamic_report_columns
AS
SELECT
    t.name AS table_name,
    c.name AS column_name,
    CAST(ROW_NUMBER() OVER (PARTITION BY c.object_id ORDER BY c.column_id) AS int) AS ordinal_position,
    CAST(
        CASE
            WHEN ty.name IN (N'nvarchar', N'nchar', N'varchar', N'char', N'varbinary', N'binary') AND c.max_length = -1
                THEN ty.name + N'(max)'
            WHEN ty.name IN (N'nvarchar', N'nchar') THEN CONCAT(ty.name, N'(', c.max_length / 2, N')')
            WHEN ty.name IN (N'varchar', N'char', N'varbinary', N'binary') THEN CONCAT(ty.name, N'(', c.max_length, N')')
            WHEN ty.name IN (N'decimal', N'numeric') THEN CONCAT(ty.name, N'(', c.precision, N',', c.scale, N')')
            WHEN ty.name IN (N'datetime2', N'datetimeoffset', N'time') THEN CONCAT(ty.name, N'(', c.scale, N')')
            ELSE ty.name
        END AS nvarchar(160)) AS sql_type
FROM sys.tables AS t
JOIN sys.columns AS c ON c.object_id = t.object_id
JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
WHERE t.schema_id = SCHEMA_ID(N'dbo')
  AND t.name LIKE N'DTBL[_]%';
GO

DECLARE @grants nvarchar(max) =
(
    SELECT STRING_AGG(CAST(N'GRANT VIEW DEFINITION ON OBJECT::dbo.' + QUOTENAME(t.name) + N' TO ai_reader;' AS nvarchar(max)), N' ')
    FROM sys.tables AS t
    WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name LIKE N'DTBL[_]%'
);
IF @grants IS NOT NULL
    EXEC sys.sp_executesql @grants;
GO
