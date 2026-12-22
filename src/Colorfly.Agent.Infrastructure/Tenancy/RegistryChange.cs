using System.Globalization;
using Colorfly.Agent.Core.Audit;
using Microsoft.Data.Sqlite;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// An open write transaction on the registry. It can only be committed together with an audit event (BR-TEN-E02-19);
/// disposing it without a commit changes nothing.
/// </summary>
internal sealed class RegistryChange(SqliteConnection connection, SqliteTransaction transaction, IAuditLog audit) : IDisposable
{
    public IReadOnlyList<TenantRow> ReadAll() =>
        RegistryStore.Guard(() => RegistryStore.Select(connection, transaction, null, null));

    public void Insert(TenantRow row)
    {
        var parameters = string.Join(", ", TenantRow.Columns.Split(", ").Select(c => "@" + c));
        Execute($"INSERT INTO tenant ({TenantRow.Columns}) VALUES ({parameters});", row.Bind);
    }

    public void Update(TenantRow row)
    {
        var assignments = string.Join(", ", TenantRow.Columns.Split(", ").Skip(1).Select(c => $"{c} = @{c}"));
        Execute($"UPDATE tenant SET {assignments} WHERE tenant_id = @tenant_id;", row.Bind);
    }

    /// <summary>Raises the generation, writes the audit event and commits, in this order.</summary>
    /// <exception cref="AuditWriteException">The event was not written; the registry is unchanged.</exception>
    /// <exception cref="RegistryException">The commit failed; the registry is unchanged and a second event says so.</exception>
    public async Task CommitAsync(AuditEvent auditEvent, DateTimeOffset now, CancellationToken ct)
    {
        // Housekeeping (UC-TEN-02 step 6): hashes whose grace period is over are of no use any more.
        Execute(
            "UPDATE tenant SET secret_hash_previous = NULL, previous_valid_until = NULL WHERE previous_valid_until <= @now;",
            command => command.Parameters.AddWithValue("@now", TenantRow.Format(now)));
        var generation = RegistryStore.Guard(() => RegistryStore.ReadGeneration(connection, transaction)) + 1;
        Execute(
            "UPDATE registry_meta SET value = @value WHERE key = 'generation';",
            command => command.Parameters.AddWithValue("@value", generation.ToString(CultureInfo.InvariantCulture)));

        // From here on not cancelled: the event would stay in the audit trail without its change.
        ct.ThrowIfCancellationRequested();
        await audit.WriteEventAsync(auditEvent, CancellationToken.None);
        try
        {
            RegistryStore.Guard(transaction.Commit);
        }
        catch (RegistryException)
        {
            await audit.WriteEventAsync(auditEvent with { Outcome = AuditOutcome.Failed }, CancellationToken.None);
            throw;
        }
    }

    public void Dispose()
    {
        transaction.Dispose();
        connection.Dispose();
    }

    private void Execute(string sql, Action<SqliteCommand> bind) => RegistryStore.Guard(() =>
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        bind(command);
        return command.ExecuteNonQuery();
    });
}
