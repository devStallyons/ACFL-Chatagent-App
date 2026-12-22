using System.Data;
using System.Text.Json;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>The newest revision of the draft of a registry row, to decide whether a harvest writes a new one.</summary>
internal sealed record LatestDraft(int Revision, DateTime? Lmd, string ColumnsHash);

/// <summary>A revision that the harvest writes.</summary>
internal sealed record NewDraft(CatalogueDraft Draft, string ColumnsHash);

/// <summary><c>app.catalogue_draft</c> (E06 §6). Every read and write names the tenant.</summary>
internal sealed class DraftStore(AgentDatabase database)
{
    private const string Columns =
        "draft_id, registry_table_name, report_name, report_in, registry_lmd, revision, status, excluded_area, entry_yaml, findings_json, "
        + "reviewed_by, reviewed_at, reason, export_path, created_at, updated_at";

    /// <summary>By table name (as the registry spells it, case ignored).</summary>
    public Task<Dictionary<string, LatestDraft>> LatestAsync(Guid tenantId, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    SELECT d.registry_table_name, d.revision, d.registry_lmd, d.columns_hash
                    FROM app.catalogue_draft AS d
                    WHERE d.tenant_id = @tenant
                      AND d.revision = (SELECT MAX(n.revision) FROM app.catalogue_draft AS n WHERE n.tenant_id = d.tenant_id AND n.registry_table_name = d.registry_table_name);
                    """,
                    connection);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                var latest = new Dictionary<string, LatestDraft>(StringComparer.OrdinalIgnoreCase);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    latest[reader.GetString(0)] = new(reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2), reader.GetString(3));
                }

                return latest;
            },
            ct);

    /// <summary>Writes the revisions of one harvest in one transaction.</summary>
    public Task<bool> InsertAsync(Guid tenantId, IReadOnlyList<NewDraft> drafts, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                foreach (var (draft, hash) in drafts)
                {
                    await using var command = new SqlCommand(
                        $"""
                        INSERT INTO app.catalogue_draft (tenant_id, columns_hash, {Columns})
                        VALUES (@tenant, @hash, @id, @table, @name, @in, @lmd, @revision, @status, @area, @entry, @findings, NULL, NULL, NULL, NULL, @at, @at);
                        """,
                        connection,
                        transaction);
                    command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                    AgentDatabase.AddAnsi(command, "@hash", 64, hash);
                    command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = draft.DraftId;
                    AgentDatabase.AddText(command, "@table", 128, draft.TableName);
                    AgentDatabase.AddText(command, "@name", 200, draft.ReportName);
                    AgentDatabase.AddText(command, "@in", 50, draft.ReportIn);
                    command.Parameters.Add(new SqlParameter("@lmd", SqlDbType.DateTime2) { Scale = 3, Value = (object?)draft.RegistryLmd ?? DBNull.Value });
                    AgentDatabase.AddInt(command, "@revision", draft.Revision);
                    AgentDatabase.AddAnsi(command, "@status", 10, draft.Status);
                    AgentDatabase.AddAnsi(command, "@area", 20, draft.ExcludedArea);
                    AgentDatabase.AddText(command, "@entry", -1, DraftBuilder.WriteEntry(draft.Entry));
                    AgentDatabase.AddText(command, "@findings", -1, JsonSerializer.Serialize(draft.Findings));
                    AgentDatabase.AddTime(command, "@at", draft.CreatedAt);
                    await command.ExecuteNonQueryAsync(ct);
                }

                await transaction.CommitAsync(CancellationToken.None);
                return true;
            },
            ct);

    /// <returns>One page, by table and the newest revision first, and the number of all.</returns>
    public Task<(IReadOnlyList<CatalogueDraft> Items, int Total)> ListAsync(Guid tenantId, string? status, int page, int pageSize, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var command = new SqlCommand(
                    $"""
                    SELECT COUNT(*) FROM app.catalogue_draft WHERE tenant_id = @tenant AND (@status IS NULL OR status = @status);
                    SELECT {Columns} FROM app.catalogue_draft WHERE tenant_id = @tenant AND (@status IS NULL OR status = @status)
                    ORDER BY registry_table_name, revision DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                    """,
                    connection);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AgentDatabase.AddAnsi(command, "@status", 10, status);
                AgentDatabase.AddInt(command, "@skip", (page - 1) * pageSize);
                AgentDatabase.AddInt(command, "@take", pageSize);
                await using var reader = await command.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                var total = reader.GetInt32(0);
                await reader.NextResultAsync(ct);
                var items = new List<CatalogueDraft>();
                while (await reader.ReadAsync(ct))
                {
                    items.Add(Read(reader));
                }

                return ((IReadOnlyList<CatalogueDraft>)items, total);
            },
            ct);

    public Task<CatalogueDraft?> GetAsync(Guid tenantId, Guid draftId, CancellationToken ct) =>
        database.UseAsync(tenantId, async connection => await GetAsync(connection, null, tenantId, draftId, lockRow: false, ct), ct);

    /// <summary>
    /// Changes one draft in one transaction. The change sees the draft as stored and whether it is the newest revision of its
    /// registry row; it returns the draft to store, or throws to change nothing.
    /// </summary>
    /// <returns>Null when the tenant has no such draft.</returns>
    public Task<T?> ChangeAsync<T>(Guid tenantId, Guid draftId, Func<CatalogueDraft, bool, Task<(CatalogueDraft After, T Result)>> change, CancellationToken ct)
        where T : class =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                if (await GetAsync(connection, transaction, tenantId, draftId, lockRow: true, ct) is not { } before)
                {
                    return null;
                }

                await using var newest = new SqlCommand(
                    "SELECT MAX(revision) FROM app.catalogue_draft WHERE tenant_id = @tenant AND registry_table_name = @table;", connection, transaction);
                newest.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AgentDatabase.AddText(newest, "@table", 128, before.TableName);
                var isLatest = await newest.ExecuteScalarAsync(ct) is int revision && revision == before.Revision;

                var (after, result) = await change(before, isLatest);
                await using var command = new SqlCommand(
                    """
                    UPDATE app.catalogue_draft
                    SET entry_yaml = @entry, status = @status, reviewed_by = @by, reviewed_at = @reviewedAt, reason = @reason, export_path = @path, updated_at = @at
                    WHERE tenant_id = @tenant AND draft_id = @id;
                    """,
                    connection,
                    transaction);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = draftId;
                AgentDatabase.AddText(command, "@entry", -1, DraftBuilder.WriteEntry(after.Entry));
                AgentDatabase.AddAnsi(command, "@status", 10, after.Status);
                AgentDatabase.AddText(command, "@by", 100, after.ReviewedBy);
                command.Parameters.Add(new SqlParameter("@reviewedAt", SqlDbType.DateTime2) { Scale = 3, Value = (object?)after.ReviewedAt?.UtcDateTime ?? DBNull.Value });
                AgentDatabase.AddText(command, "@reason", 500, after.Reason);
                AgentDatabase.AddText(command, "@path", 400, after.ExportPath);
                AgentDatabase.AddTime(command, "@at", after.UpdatedAt);
                await command.ExecuteNonQueryAsync(ct);
                await transaction.CommitAsync(CancellationToken.None);
                return result;
            },
            ct);

    private static async Task<CatalogueDraft?> GetAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid tenantId, Guid draftId, bool lockRow, CancellationToken ct)
    {
        await using var command = new SqlCommand(
            $"SELECT {Columns} FROM app.catalogue_draft {(lockRow ? "WITH (UPDLOCK, HOLDLOCK)" : "")} WHERE tenant_id = @tenant AND draft_id = @id;",
            connection,
            transaction);
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = draftId;
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    private static CatalogueDraft Read(SqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetDateTime(4),
        reader.GetInt32(5),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        DraftBuilder.ReadEntry(reader.GetString(8)),
        JsonSerializer.Deserialize<string[]>(reader.GetString(9)) ?? [],
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : Utc(reader.GetDateTime(11)),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetString(13),
        Utc(reader.GetDateTime(14)),
        Utc(reader.GetDateTime(15)));

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
