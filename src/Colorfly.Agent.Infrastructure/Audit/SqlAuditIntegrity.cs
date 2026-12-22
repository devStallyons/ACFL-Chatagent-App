using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>
/// <c>audit verify</c> and <c>ledger-digest-export</c> (E13 §3.6, BR-AUD-E13-05/06, FR-AUD-002) on the system connection
/// of the agent DB, which may read the ledger (script 0030). Ledger mode verifies the database ledger with
/// <c>sys.sp_verify_database_ledger</c> against a stored digest, or one made now; every mode checks the hash chains, so
/// that rows written in hash-chain mode stay verified after a change of the mode.
/// </summary>
internal sealed partial class SqlAuditIntegrity(
    AgentDatabase database, IAuditLog audit, IOptions<AuditOptions> options, TimeProvider time, ILogger<SqlAuditIntegrity> logger) : IAuditIntegrity
{
    public const string AlertRule = "AuditIntegrity";

    private const string FilePrefix = "ledger-digest-";
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateFolder = PrivateFile | UnixFileMode.UserExecute;

    private static readonly (string Table, string TimeColumn)[] Chains = [(AuditChain.Run, "started_at_utc"), (AuditChain.Event, "time_utc")];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<AuditVerifyResult> VerifyAsync(AuditVerifyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var digest = request.DigestPath is { } path ? await ReadDigestAsync(path, ct) : null;
        AuditVerifyResult result;
        try
        {
            result = await database.UseForJobAsync(SystemJob.AuditVerify, connection => VerifyOnAsync(connection, request, digest, ct), ct);
        }
        catch (RunStoreException ex)
        {
            throw new AuditWriteException(ex.Message);
        }

        var payload = new Dictionary<string, object?>
        {
            ["ok"] = result.Ok,
            ["mode"] = result.Mode,
            ["chainRows"] = result.ChainRows,
            ["ledgerBlock"] = result.LedgerBlock,
            ["table"] = result.Table,
            ["firstBadRow"] = result.FirstBadRow,
            ["auditId"] = result.FirstBadAuditId,
            ["from"] = request.From,
            ["to"] = request.To,
            ["digest"] = request.DigestPath is null ? null : Path.GetFileName(request.DigestPath),
        };
        await audit.WriteEventAsync(
            new("audit_verify", request.Actor, result.Ok ? AuditOutcome.Succeeded : AuditOutcome.Failed)
            {
                Payload = payload.Where(field => field.Value is not null).ToDictionary(),
            },
            ct);
        if (!result.Ok)
        {
            // The alert is a log line and an audit row; mail to the admins comes with the alert channel of E13 (log-only mode).
            LogIntegrityAlert(AlertRule, result.Detail);
            await audit.WriteEventAsync(
                new("alert.raised", "system", AuditOutcome.Failed) { Payload = new Dictionary<string, object?> { ["rule"] = AlertRule, ["detail"] = result.Detail } },
                ct);
        }

        return result;
    }

    public async Task<LedgerDigestExport> ExportDigestAsync(string? folder, CancellationToken ct)
    {
        var target = Path.GetFullPath(string.IsNullOrWhiteSpace(folder) ? options.Value.DigestFolder : folder);
        DigestFile digest;
        try
        {
            digest = await database.UseForJobAsync(
                SystemJob.LedgerDigestExport,
                async connection =>
                {
                    var ledger = await ModeAsync(connection, ct) == AuditMode.Ledger;
                    var ledgerDigest = ledger ? JsonNode.Parse(await GenerateDigestAsync(connection, ct)) : null;
                    return new DigestFile(await ScalarAsync<string>(connection, "SELECT DB_NAME();", ct), ledger ? "ledger" : "hashchain", time.GetUtcNow(), ledgerDigest, await TipsAsync(connection, ct));
                },
                ct);
        }
        catch (RunStoreException ex)
        {
            throw new AuditWriteException(ex.Message);
        }

        var day = IndiaTime.DateOf(digest.ExportedAtUtc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var path = Path.Combine(target, FilePrefix + day + ".json");
        try
        {
            Write(target, path, JsonSerializer.SerializeToUtf8Bytes(digest, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AuditWriteException($"The ledger digest cannot be written to {target} ({ex.GetType().Name}).");
        }

        var blockId = digest.LedgerDigest?["block_id"]?.GetValue<long>();
        await audit.WriteEventAsync(
            new("audit.ledger_digest_exported", "system", AuditOutcome.Succeeded)
            {
                Payload = new Dictionary<string, object?> { ["path"] = path, ["mode"] = digest.Mode, ["blockId"] = blockId, ["chains"] = digest.Chains.Count },
            },
            ct);
        LogExported(path, digest.Mode);
        return new(path, digest.Mode, blockId, digest.Chains.Count);
    }

    private static async Task<DigestFile> ReadDigestAsync(string path, CancellationToken ct)
    {
        try
        {
            var digest = JsonSerializer.Deserialize<DigestFile>(await File.ReadAllBytesAsync(path, ct), Json);
            return digest is { Database.Length: > 0, Chains: not null }
                ? digest
                : throw new AuditWriteException($"{Path.GetFileName(path)} is not a digest file of ledger-digest-export.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AuditWriteException($"The digest file cannot be read ({ex.GetType().Name}).");
        }
        catch (JsonException)
        {
            throw new AuditWriteException($"{Path.GetFileName(path)} is not a digest file of ledger-digest-export.");
        }
    }

    private async Task<AuditVerifyResult> VerifyOnAsync(SqlConnection connection, AuditVerifyRequest request, DigestFile? digest, CancellationToken ct)
    {
        var ledger = await ModeAsync(connection, ct) == AuditMode.Ledger;
        var mode = ledger ? "ledger" : "hashchain";
        var name = await ScalarAsync<string>(connection, "SELECT DB_NAME();", ct);
        if (digest is not null && !string.Equals(digest.Database, name, StringComparison.Ordinal))
        {
            return new(false, mode, $"FAILED: the digest is of database {digest.Database}, not of {name}.", 0);
        }

        long? block = null;
        if (ledger)
        {
            var digestJson = digest?.LedgerDigest?.ToJsonString() ?? await GenerateDigestAsync(connection, ct);
            block = JsonNode.Parse(digestJson)?["block_id"]?.GetValue<long>();
            try
            {
                await using var verify = new SqlCommand("EXEC sys.sp_verify_database_ledger @digests = @digests;", connection) { CommandTimeout = 600 };
                verify.Parameters.Add("@digests", SqlDbType.NVarChar, -1).Value = digestJson;
                await using var reader = await verify.ExecuteReaderAsync(ct);
                while (await reader.NextResultAsync(ct))
                {
                    // the procedure ends with the last block it verified
                }
            }
            catch (SqlException ex) when (ex.Number != 0 && !ct.IsCancellationRequested)
            {
                return new(false, mode, string.Create(
                    CultureInfo.InvariantCulture,
                    $"FAILED: the ledger does not verify against the digest of block {block}: SQL error {ex.Number}: {Cut(ex.Message)}"), 0)
                {
                    LedgerBlock = block,
                };
            }
        }

        long rows = 0;
        foreach (var (table, timeColumn) in Chains)
        {
#pragma warning disable CA2100 // the text is built from the constants of AuditChain
            await using var command = new SqlCommand(AuditChain.Verify(table, timeColumn), connection) { CommandTimeout = 600 };
#pragma warning restore CA2100
            command.Parameters.Add(new SqlParameter("@from", SqlDbType.DateTime2) { Scale = 3, Value = (object?)request.From?.UtcDateTime ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter("@to", SqlDbType.DateTime2) { Scale = 3, Value = (object?)request.To?.UtcDateTime ?? DBNull.Value });
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            rows += reader.GetInt64(0);
            if (!reader.IsDBNull(1))
            {
                var seq = reader.GetInt64(1);
                var id = reader.GetString(2);
                return new(false, mode, string.Create(
                    CultureInfo.InvariantCulture,
                    $"FAILED: {table} row {seq} ({id}) does not verify: its hash, or its link to the row before it, does not match."), rows)
                {
                    Table = table,
                    FirstBadRow = seq,
                    FirstBadAuditId = id,
                    LedgerBlock = block,
                };
            }
        }

        // The last row of each chain when the digest was made must still be there, with the same hash.
        foreach (var tip in digest?.Chains ?? [])
        {
            if (Chains.All(chain => chain.Table != tip.Table))
            {
                continue;
            }

#pragma warning disable CA2100 // the table is one of Chains
            await using var command = new SqlCommand($"SELECT row_hash FROM {tip.Table} WHERE chain_seq = @seq;", connection);
#pragma warning restore CA2100
            command.Parameters.Add("@seq", SqlDbType.BigInt).Value = tip.ChainSeq;
            if (await command.ExecuteScalarAsync(ct) is not byte[] hash || !Convert.ToHexStringLower(hash).Equals(tip.RowHash, StringComparison.OrdinalIgnoreCase))
            {
                return new(false, mode, string.Create(
                    CultureInfo.InvariantCulture,
                    $"FAILED: {tip.Table} row {tip.ChainSeq}, the last one of the digest, is missing or was changed."), rows)
                {
                    Table = tip.Table,
                    FirstBadRow = tip.ChainSeq,
                    LedgerBlock = block,
                };
            }
        }

        var ledgerPart = ledger ? string.Create(CultureInfo.InvariantCulture, $"ledger verified up to block {block}; ") : "";
        return new(true, mode, string.Create(CultureInfo.InvariantCulture, $"ok: {mode}; {ledgerPart}{rows} rows of the hash chains verified."), rows)
        {
            LedgerBlock = block,
        };
    }

    /// <summary>The setting, or for auto the ledger on SQL Server 2022 (16.x) and later.</summary>
    private async Task<AuditMode> ModeAsync(SqlConnection connection, CancellationToken ct) => options.Value.Mode switch
    {
        AuditMode.Auto => await ScalarAsync<int>(connection, "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int);", ct) >= 16 ? AuditMode.Ledger : AuditMode.HashChain,
        var mode => mode,
    };

    private static Task<string> GenerateDigestAsync(SqlConnection connection, CancellationToken ct) =>
        ScalarAsync<string>(connection, "EXEC sys.sp_generate_database_ledger_digest;", ct);

    private static async Task<List<ChainTip>> TipsAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var command = new SqlCommand(AuditChain.Tips, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var tips = new List<ChainTip>();
        while (await reader.ReadAsync(ct))
        {
            tips.Add(new(reader.GetString(0), reader.GetInt64(1), Convert.ToHexStringLower((byte[])reader.GetValue(2))));
        }

        return tips;
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection connection, string sql, CancellationToken ct)
    {
#pragma warning disable CA2100 // constants of this class
        await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>A new file of mode 0600 that replaces the one of the same day; the folder is made with mode 0700.</summary>
    private static void Write(string folder, string path, byte[] content)
    {
        var temporary = path + ".tmp";
        var create = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, PrivateFolder);
            create.UnixCreateMode = PrivateFile;
        }

        using (var file = new FileStream(temporary, create))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static string Cut(string text) => text.Length <= 300 ? text : text[..300];

    [LoggerMessage(EventId = 13060, EventName = "alert.raised", Level = LogLevel.Warning, Message = "Alert {rule}: {detail}")]
    private partial void LogIntegrityAlert(string rule, string detail);

    [LoggerMessage(EventId = 13061, EventName = "audit.ledger_digest_exported", Level = LogLevel.Information, Message = "Ledger digest ({mode}) written to {path}")]
    private partial void LogExported(string path, string mode);

    /// <summary>The file on the backup volume: the ledger digest of SQL Server as it gave it, and the last row of each chain.</summary>
    private sealed record DigestFile(string Database, string Mode, DateTimeOffset ExportedAtUtc, JsonNode? LedgerDigest, List<ChainTip> Chains);

    private sealed record ChainTip(string Table, long ChainSeq, string RowHash);
}
