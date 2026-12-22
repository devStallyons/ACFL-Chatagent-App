using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>Reads and writes <c>app.catalogue_tenant_override</c>. Every statement filters on the tenant.</summary>
internal sealed class CatalogueOverrideStore(AgentDatabase database)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<CatalogueOverride>> ReadAllAsync(Guid tenantId, CancellationToken ct) =>
        database.UseAsync(tenantId, connection => ReadAllAsync(connection, null, tenantId, ct), ct);

    /// <summary>
    /// Changes the override of one entry in a transaction that no other change of the tenant runs beside. The function gets the
    /// override as it is (or null) and returns the new one (or null to delete it); an exception undoes everything.
    /// </summary>
    public Task<T> ChangeAsync<T>(Guid tenantId, string entryId, Func<CatalogueOverride?, Task<(CatalogueOverride? After, T Result)>> change, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await LockAsync(transaction, tenantId, ct);
                var before = (await ReadAllAsync(connection, transaction, tenantId, ct)).FirstOrDefault(item => item.EntryId == entryId);
                var (after, result) = await change(before);
                await using var command = new SqlCommand(
                    after is null
                        ? "DELETE FROM app.catalogue_tenant_override WHERE tenant_id = @tenant AND entry_id = @entry;"
                        : """
                          MERGE app.catalogue_tenant_override WITH (HOLDLOCK) AS o
                          USING (SELECT @tenant AS tenant_id, @entry AS entry_id) AS n ON o.tenant_id = n.tenant_id AND o.entry_id = n.entry_id
                          WHEN MATCHED THEN UPDATE SET entry_kind = @kind, enabled = @enabled, synonyms_json = @synonyms, value_synonyms_json = @values,
                              updated_by = @by, updated_at = @at
                          WHEN NOT MATCHED THEN INSERT (tenant_id, entry_id, entry_kind, enabled, synonyms_json, value_synonyms_json, updated_by, updated_at)
                              VALUES (@tenant, @entry, @kind, @enabled, @synonyms, @values, @by, @at);
                          """,
                    connection,
                    transaction);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AgentDatabase.AddAnsi(command, "@entry", 64, entryId);
                if (after is not null)
                {
                    AgentDatabase.AddAnsi(command, "@kind", 16, after.EntryKind);
                    command.Parameters.Add("@enabled", SqlDbType.Bit).Value = (object?)after.Enabled ?? DBNull.Value;
                    AgentDatabase.AddText(command, "@synonyms", 4000, after.Synonyms is null ? null : JsonSerializer.Serialize(after.Synonyms, Json));
                    AgentDatabase.AddText(command, "@values", 4000, after.ValueSynonyms is null ? null : JsonSerializer.Serialize(after.ValueSynonyms, Json));
                    AgentDatabase.AddText(command, "@by", 100, after.UpdatedBy.Length <= 100 ? after.UpdatedBy : after.UpdatedBy[..100]);
                    AgentDatabase.AddTime(command, "@at", after.UpdatedAt);
                }

                await command.ExecuteNonQueryAsync(ct);
                await transaction.CommitAsync(CancellationToken.None);
                return result;
            },
            ct);

    private static async Task<IReadOnlyList<CatalogueOverride>> ReadAllAsync(SqlConnection connection, SqlTransaction? transaction, Guid tenantId, CancellationToken ct)
    {
        await using var command = new SqlCommand(
            """
            SELECT entry_id, entry_kind, enabled, synonyms_json, value_synonyms_json, updated_by, updated_at
            FROM app.catalogue_tenant_override WHERE tenant_id = @tenant ORDER BY entry_id;
            """,
            connection,
            transaction);
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        var items = new List<CatalogueOverride>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(new(
                reader.GetString(0),
                reader.GetString(1),
                await reader.IsDBNullAsync(2, ct) ? null : reader.GetBoolean(2),
                await reader.IsDBNullAsync(3, ct) ? null : JsonSerializer.Deserialize<OverrideSynonyms>(reader.GetString(3), Json),
                await reader.IsDBNullAsync(4, ct) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4), Json),
                reader.GetString(5),
                new(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc))));
        }

        return items;
    }

    private static async Task LockAsync(SqlTransaction transaction, Guid tenantId, CancellationToken ct)
    {
        await using var command = new SqlCommand("sp_getapplock", transaction.Connection, transaction) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = $"catalogue_override:{tenantId:D}";
        command.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
        command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 4_000;
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(ct);
        if ((int)result.Value < 0)
        {
            throw new RunStoreException("The overrides of the tenant are being changed by somebody else.");
        }
    }
}

/// <summary>
/// The overrides of every tenant in memory (E06 §3.5). Those of a tenant are read again when they are older than
/// <c>Catalogue:OverrideRefreshSeconds</c>, and at once after a change in this process.
/// </summary>
internal sealed partial class CatalogueOverrides(
    CatalogueOverrideStore? store, TimeProvider time, IOptions<CatalogueOptions> options, ILogger<CatalogueOverrides> logger)
    : ICatalogueOverrides, ITenantCatalogueNotes
{
    private readonly ConcurrentDictionary<Guid, Entry> byTenant = new();
    private readonly TimeSpan maxAge = TimeSpan.FromSeconds(options.Value.OverrideRefreshSeconds);

    public async ValueTask<TenantOverrides> ForTenantAsync(Guid tenantId, CancellationToken ct)
    {
        if (store is null)
        {
            return TenantOverrides.None;
        }

        var known = byTenant.GetValueOrDefault(tenantId);
        if (known is not null && time.GetElapsedTime(known.ReadAt) < maxAge)
        {
            return known.Overrides;
        }

        try
        {
            var readAt = time.GetTimestamp();
            var overrides = new TenantOverrides(await store.ReadAllAsync(tenantId, ct));
            byTenant[tenantId] = new(overrides, readAt);
            return overrides;
        }
        catch (RunStoreException ex)
        {
            // A run is not stopped by them: it works with what was read last, or with none.
            LogNotRefreshed(tenantId, ex.Message);
            return known?.Overrides ?? TenantOverrides.None;
        }
    }

    public async Task<IReadOnlyList<string>> DisabledEntriesAsync(Guid tenantId, CancellationToken ct) => (await ForTenantAsync(tenantId, ct)).Disabled;

    /// <summary>After a change in this process: the next run reads them again.</summary>
    public void Forget(Guid tenantId) => byTenant.TryRemove(tenantId, out _);

    private sealed record Entry(TenantOverrides Overrides, long ReadAt);

    [LoggerMessage(EventId = 6216, EventName = "catalogue.overrides_not_refreshed", Level = LogLevel.Warning, Message = "The catalogue overrides of tenant {TenantId} stay as they were: {Error}")]
    private partial void LogNotRefreshed(Guid tenantId, string error);
}
