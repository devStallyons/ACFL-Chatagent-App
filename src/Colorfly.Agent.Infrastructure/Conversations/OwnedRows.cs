using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>What happens when a query for the rows of a caller finds nothing (BR-CONV-E04-02, FR-CONV-008).</summary>
internal static class OwnedRows
{
    /// <summary>
    /// The exception to throw. When the id belongs to someone else, that is noted in the audit trail. The same query runs
    /// for an unknown id, so the answer takes as long.
    /// </summary>
    public static async Task<NotFoundException> NotFoundAsync(
        SqlConnection connection, TenantUserContext caller, IForeignReferenceLog log, string refType, string id, CancellationToken ct)
    {
        if (await IsForeignAsync(connection, null, caller, refType, id, ct))
        {
            log.ForeignReference(caller, refType, id);
        }

        return new NotFoundException(refType);
    }

    /// <summary>
    /// Whether <paramref name="id"/> belongs to another user or another tenant. Row-level security hides the rows of other
    /// tenants from a tenant connection, so the question goes to <c>sec.count_foreign_reference</c>: the only query that
    /// looks beyond the caller, and all it gives is a yes or no (FR-SEC-009, E15 §8 <c>security.foreign_id_access</c>).
    /// </summary>
    public static async Task<bool> IsForeignAsync(
        SqlConnection connection, SqlTransaction? transaction, TenantUserContext caller, string refType, string id, CancellationToken ct)
    {
        if (refType is not (RefTypes.Thread or RefTypes.Run or RefTypes.Result or RefTypes.File))
        {
            throw new ArgumentOutOfRangeException(nameof(refType), refType, null);
        }

        await using var command = Command(connection, transaction, caller, "EXEC sec.count_foreign_reference @ref_type = @type, @id = @id, @tenant = @tenant, @user = @user;");
        AddAnsi(command, "@type", 10, refType);
        AddText(command, "@id", 64, id);
        return (int)(await command.ExecuteScalarAsync(ct))! > 0;
    }
}
