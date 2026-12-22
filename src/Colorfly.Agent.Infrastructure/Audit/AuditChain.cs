namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>
/// The SQL of hash-chain mode (E13 BR-AUD-E13-05, script 0030). A writer puts its row into <c>#row</c>, a copy of the
/// columns of the table, then takes <c>sp_getapplock('audit-chain')</c> for its transaction, gives the row the next
/// <c>chain_seq</c> and <c>prev_hash</c> = the <c>row_hash</c> of the last row (32 zero bytes for the first) and
/// <c>row_hash = SHA-256(prev_hash ‖ canonical JSON)</c>. The canonical JSON is <c>FOR JSON PATH</c> of all visible
/// columns in table order, without NULL values and without <c>prev_hash</c> and <c>row_hash</c>, as UTF-16LE bytes;
/// verification computes it the same way from the stored row. A NULL-able column added later is absent from both.
/// </summary>
internal static class AuditChain
{
    public const string Run = "audit.audit_run";
    public const string Event = "audit.audit_event";

    /// <summary>Begins the transaction and waits for the chain, at most 5 s.</summary>
    public const string Begin =
        """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @lock int;
        EXEC @lock = sys.sp_getapplock @Resource = N'audit-chain', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 5000;
        IF @lock < 0
            THROW 51300, N'The audit chain is busy.', 1;
        """;

    public const string LinkRun = $"""
        IF EXISTS (SELECT 1 FROM #row)
        BEGIN
            DECLARE @seq bigint, @prev binary(32), @json nvarchar(max);
            SELECT TOP (1) @seq = chain_seq, @prev = row_hash FROM {Run} WHERE chain_seq IS NOT NULL ORDER BY chain_seq DESC;
            SELECT @seq = ISNULL(@seq, 0) + 1, @prev = ISNULL(@prev, CONVERT(binary(32), 0x00));
            UPDATE #row SET chain_seq = @seq, prev_hash = @prev, row_hash = NULL;
            SET @json = (SELECT * FROM #row FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
            UPDATE #row SET row_hash = HASHBYTES('SHA2_256', @prev + CAST(JSON_MODIFY(JSON_MODIFY(@json, '$.prev_hash', NULL), '$.row_hash', NULL) AS varbinary(max)));
            INSERT INTO {Run} SELECT * FROM #row;
        END
        COMMIT;
        """;

    public const string LinkEvent = $"""
        DECLARE @seq bigint, @prev binary(32), @json nvarchar(max);
        SELECT TOP (1) @seq = chain_seq, @prev = row_hash FROM {Event} WHERE chain_seq IS NOT NULL ORDER BY chain_seq DESC;
        SELECT @seq = ISNULL(@seq, 0) + 1, @prev = ISNULL(@prev, CONVERT(binary(32), 0x00));
        UPDATE #row SET chain_seq = @seq, prev_hash = @prev, row_hash = NULL;
        SET @json = (SELECT * FROM #row FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
        UPDATE #row SET row_hash = HASHBYTES('SHA2_256', @prev + CAST(JSON_MODIFY(JSON_MODIFY(@json, '$.prev_hash', NULL), '$.row_hash', NULL) AS varbinary(max)));
        INSERT INTO {Event} SELECT * FROM #row;
        COMMIT;
        """;

    /// <summary>
    /// Checks the rows of one chain into <c>#checked</c>, then returns the rows checked and the first one that does not
    /// verify: its hash, its link to the row before, or a place missing before it. <c>@from</c> and <c>@to</c> limit the rows by time.
    /// </summary>
    public static string Verify(string table, string timeColumn) => $"""
        SELECT t.chain_seq, t.audit_id,
            IIF(t.row_hash IS NOT NULL AND t.prev_hash IS NOT NULL
                AND t.row_hash = HASHBYTES('SHA2_256', t.prev_hash + CAST(JSON_MODIFY(JSON_MODIFY(
                    (SELECT x.* FROM {table} x WHERE x.audit_id = t.audit_id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                    '$.prev_hash', NULL), '$.row_hash', NULL) AS varbinary(max)))
                AND ((t.chain_seq = 1 AND t.prev_hash = CONVERT(binary(32), 0x00)) OR (t.chain_seq > 1 AND p.row_hash = t.prev_hash)), 1, 0) AS ok
        INTO #checked
        FROM {table} t
        LEFT JOIN {table} p ON p.chain_seq = t.chain_seq - 1
        WHERE t.chain_seq IS NOT NULL
            AND (@from IS NULL OR t.{timeColumn} >= @from) AND (@to IS NULL OR t.{timeColumn} < @to);

        SELECT (SELECT COUNT_BIG(*) FROM #checked), b.chain_seq, b.audit_id
        FROM (SELECT 1 AS one) o
        OUTER APPLY (SELECT TOP (1) chain_seq, audit_id FROM #checked WHERE ok = 0 ORDER BY chain_seq) b;
        """;

    /// <summary>The last row of each chain: table, chain_seq, row_hash.</summary>
    public const string Tips = $"""
        SELECT N'{Run}', chain_seq, row_hash FROM (SELECT TOP (1) chain_seq, row_hash FROM {Run} WHERE chain_seq IS NOT NULL ORDER BY chain_seq DESC) r
        UNION ALL
        SELECT N'{Event}', chain_seq, row_hash FROM (SELECT TOP (1) chain_seq, row_hash FROM {Event} WHERE chain_seq IS NOT NULL ORDER BY chain_seq DESC) e;
        """;
}
