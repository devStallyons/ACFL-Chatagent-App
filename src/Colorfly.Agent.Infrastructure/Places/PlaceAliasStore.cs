using System.Data;
using Colorfly.Agent.Core.Places;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Places;

/// <summary>Reads and writes <c>app.place_alias</c>. Every statement filters on the tenant.</summary>
internal sealed class PlaceAliasStore(AgentDatabase database)
{
    private const string Columns = "alias_id, alias, language, target_type, target_code, label, updated_by, updated_at";

    public Task<IReadOnlyList<PlaceAlias>> ReadAllAsync(Guid tenantId, CancellationToken ct) =>
        database.UseAsync(tenantId, connection => ReadAllAsync(connection, null, tenantId, ct), ct);

    /// <summary>
    /// Changes the names of a tenant in one transaction that no other change of the same tenant can run beside.
    /// </summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="by">Who makes the change.</param>
    /// <param name="now">When.</param>
    /// <param name="change">
    /// Gets all names and a function that runs a statement with the parameters of an alias. An exception undoes everything.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    public Task<T> ChangeAsync<T>(
        Guid tenantId, string by, DateTimeOffset now, Func<IReadOnlyList<PlaceAlias>, Func<string, PlaceAlias, Task>, Task<T>> change, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await LockAsync(transaction, tenantId, ct);
                var result = await change(
                    await ReadAllAsync(connection, transaction, tenantId, ct),
                    (sql, alias) => ExecuteAsync(transaction, tenantId, by, now, sql, alias, ct));
                await transaction.CommitAsync(CancellationToken.None);
                return result;
            },
            ct);

    private static async Task<IReadOnlyList<PlaceAlias>> ReadAllAsync(SqlConnection connection, SqlTransaction? transaction, Guid tenantId, CancellationToken ct)
    {
        await using var command = new SqlCommand(
            $"SELECT {Columns} FROM app.place_alias WHERE tenant_id = @tenant ORDER BY alias_norm, target_type, target_code;", connection, transaction);
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        var aliases = new List<PlaceAlias>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            aliases.Add(new(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                await reader.IsDBNullAsync(5, ct) ? null : reader.GetString(5))
            {
                UpdatedBy = reader.GetString(6),
                UpdatedAt = new DateTimeOffset(reader.GetDateTime(7), TimeSpan.Zero),
            });
        }

        return aliases;
    }

    private static async Task LockAsync(SqlTransaction transaction, Guid tenantId, CancellationToken ct)
    {
        // Without the lock two changes could both find the last free place or the same free name.
        await using var command = new SqlCommand("sp_getapplock", transaction.Connection, transaction) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = $"place_alias:{tenantId:D}";
        command.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
        command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 4_000;
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(ct);
        if ((int)result.Value < 0)
        {
            throw new RunStoreException("The place names of the tenant are being changed by somebody else.");
        }
    }

    private static async Task ExecuteAsync(SqlTransaction transaction, Guid tenantId, string by, DateTimeOffset now, string sql, PlaceAlias alias, CancellationToken ct)
    {
        // Every caller passes a constant text.
#pragma warning disable CA2100
        await using var command = new SqlCommand(sql, transaction.Connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = alias.Id;
        AgentDatabase.AddText(command, "@alias", 100, alias.Alias);
        AgentDatabase.AddText(command, "@norm", 100, PlaceAlias.Normalise(alias.Alias));
        AgentDatabase.AddAnsi(command, "@language", 10, alias.Language);
        AgentDatabase.AddAnsi(command, "@type", 20, alias.TargetType);
        AgentDatabase.AddText(command, "@code", 40, alias.TargetCode);
        AgentDatabase.AddText(command, "@label", 100, alias.Label);
        AgentDatabase.AddText(command, "@by", 100, by.Length <= 100 ? by : by[..100]);
        AgentDatabase.AddTime(command, "@now", now);
        await command.ExecuteNonQueryAsync(ct);
    }
}
