namespace Colorfly.Agent.Core.Audit;

/// <summary>How the audit tables are made tamper-evident (E13 BR-AUD-E13-05, setting <c>Audit:Mode</c>, DR-0085).</summary>
public enum AuditMode
{
    /// <summary>Ledger on SQL Server 2022 (16.x) or later, else hash chain.</summary>
    Auto,

    /// <summary>Append-only ledger tables; verified with <c>sys.sp_verify_database_ledger</c> and the stored digests.</summary>
    Ledger,

    /// <summary>Each row hashes the one before it: <c>row_hash = SHA-256(prev_hash ‖ canonical JSON of the row)</c>.</summary>
    HashChain,
}

/// <summary><c>audit verify</c> and the daily <c>ledger-digest-export</c> (E13 §3.6, §8, FR-AUD-002).</summary>
public interface IAuditIntegrity
{
    /// <summary>
    /// Verifies the ledger (ledger mode) and every hash chain, writes the event <c>audit_verify</c> and, when the
    /// trail does not verify, raises the alert <c>AuditIntegrity</c>.
    /// </summary>
    /// <exception cref="AuditWriteException">The agent database or the digest file cannot be read, or the result cannot be recorded.</exception>
    Task<AuditVerifyResult> VerifyAsync(AuditVerifyRequest request, CancellationToken ct);

    /// <summary>
    /// Writes the digest of today (the ledger digest and the last row of each chain) as <c>ledger-digest-&lt;yyyy-MM-dd&gt;.json</c>
    /// (date in India) into <paramref name="folder"/>, by default <c>Audit:DigestFolder</c> on the backup volume.
    /// </summary>
    /// <exception cref="AuditWriteException">The digest cannot be made or written.</exception>
    Task<LedgerDigestExport> ExportDigestAsync(string? folder, CancellationToken ct);
}

/// <param name="Actor">Who asks: the admin name for the CLI, <c>system</c> for the weekly job.</param>
public sealed record AuditVerifyRequest(string Actor)
{
    /// <summary>Only rows of the chains from this time on; the ledger is always verified as a whole.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only rows of the chains before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>A digest file of <see cref="IAuditIntegrity.ExportDigestAsync"/> to verify against, instead of a digest made now.</summary>
    public string? DigestPath { get; init; }
}

/// <summary>Result of <c>audit verify</c>.</summary>
/// <param name="Ok">Whether everything verified.</param>
/// <param name="Mode"><c>ledger</c> or <c>hashchain</c>.</param>
/// <param name="Detail">One line for the operator.</param>
/// <param name="ChainRows">Rows of the chains that were checked.</param>
public sealed record AuditVerifyResult(bool Ok, string Mode, string Detail, long ChainRows)
{
    /// <summary>The table of the first row that does not verify.</summary>
    public string? Table { get; init; }

    /// <summary>Its place in the chain (<c>chain_seq</c>).</summary>
    public long? FirstBadRow { get; init; }

    /// <summary>Its audit id.</summary>
    public string? FirstBadAuditId { get; init; }

    /// <summary>The last block of the ledger that verified, in ledger mode.</summary>
    public long? LedgerBlock { get; init; }
}

/// <summary>A digest file on the backup volume.</summary>
/// <param name="Path">Absolute path of the file.</param>
/// <param name="Mode"><c>ledger</c> or <c>hashchain</c>.</param>
/// <param name="BlockId">The block of the ledger digest; null in hash-chain mode.</param>
/// <param name="Chains">Chains whose last row is in the file.</param>
public sealed record LedgerDigestExport(string Path, string Mode, long? BlockId, int Chains);
