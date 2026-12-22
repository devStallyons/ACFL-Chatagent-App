using System.Data;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Users;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Users;

/// <summary>Reads and writes <c>app.tenant_user</c>. The rows come from the runs: see <see cref="SeenSql"/>.</summary>
internal sealed class TenantUserStore(AgentDatabase database) : IUserGate
{
    /// <summary>For the transaction that ends a run. Needs @tenant, @user, @role and @started.</summary>
    public const string SeenSql =
        """
        UPDATE app.tenant_user SET
            last_role = IIF(@started >= last_seen_at, @role, last_role), last_seen_at = IIF(@started > last_seen_at, @started, last_seen_at)
        WHERE tenant_id = @tenant AND user_id = @user;
        IF @@ROWCOUNT = 0
            INSERT INTO app.tenant_user (tenant_id, user_id, last_role, first_seen_at, last_seen_at) VALUES (@tenant, @user, @role, @started, @started);
        """;

    public Task<bool> IsBlockedAsync(TenantUserContext caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return database.UseAsync(
            caller,
            async connection =>
            {
                await using var command = Command(connection, null, caller,
                    "SELECT 1 FROM app.tenant_user WHERE tenant_id = @tenant AND user_id = @user AND status = 'Blocked';");
                return await command.ExecuteScalarAsync(ct) is not null;
            },
            ct);
    }

    /// <param name="tenantId">The tenant.</param>
    /// <param name="userId">Only this user; null for all.</param>
    /// <param name="since">Runs are counted from here.</param>
    /// <param name="ct">Cancels the call.</param>
    public Task<IReadOnlyList<TenantUser>> ReadAsync(Guid tenantId, string? userId, DateTimeOffset since, CancellationToken ct) =>
        database.UseAsync<IReadOnlyList<TenantUser>>(
            tenantId,
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    SELECT u.user_id, u.last_role, u.first_seen_at, u.last_seen_at, u.status, ISNULL(r.runs, 0), r.clients,
                        u.blocked_reason, u.blocked_by, u.blocked_at
                    FROM app.tenant_user u
                    LEFT JOIN (
                        SELECT user_id, SUM(runs) AS runs, STRING_AGG(client, ', ') WITHIN GROUP (ORDER BY client) AS clients
                        FROM (
                            SELECT user_id, LEFT(client, CHARINDEX('/', client + '/') - 1) AS client, COUNT(*) AS runs
                            FROM app.run WHERE tenant_id = @tenant AND started_at >= @since AND is_eval = 0
                            GROUP BY user_id, LEFT(client, CHARINDEX('/', client + '/') - 1)) c
                        GROUP BY user_id) r ON r.user_id = u.user_id
                    WHERE u.tenant_id = @tenant AND (@user IS NULL OR u.user_id = @user)
                    ORDER BY u.user_id;
                    """,
                    connection);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AddText(command, "@user", 128, userId);
                AddTime(command, "@since", since);
                await using var reader = await command.ExecuteReaderAsync(ct);
                var users = new List<TenantUser>();
                while (await reader.ReadAsync(ct))
                {
                    users.Add(new(
                        reader.GetString(0), reader.GetString(1), Time(2), Time(3), Enum.Parse<TenantUserStatus>(reader.GetString(4)), reader.GetInt32(5), Text(6))
                    {
                        BlockedReason = Text(7),
                        BlockedBy = Text(8),
                        BlockedAt = reader.IsDBNull(9) ? null : Time(9),
                    });
                }

                return users;

                DateTimeOffset Time(int column) => new(reader.GetDateTime(column), TimeSpan.Zero);
                string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            },
            ct);

    /// <summary>Changes the status together with the audit event: none without the other.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="userId">The user.</param>
    /// <param name="block">Reason, who and when; null to unblock.</param>
    /// <param name="audit">Writes the audit event.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The status before, or null when the user is not known. The event is written only for a change.</returns>
    public Task<TenantUserStatus?> SetAsync(
        Guid tenantId, string userId, (string Reason, string By, DateTimeOffset At)? block, Func<Task> audit, CancellationToken ct) =>
        database.UseAsync<TenantUserStatus?>(
            tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await using var command = new SqlCommand(
                    """
                    UPDATE app.tenant_user SET
                        status = IIF(@reason IS NULL, 'Active', 'Blocked'), blocked_reason = @reason, blocked_by = @by, blocked_at = @at
                    OUTPUT deleted.status
                    WHERE tenant_id = @tenant AND user_id = @user;
                    """,
                    connection,
                    transaction);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AddText(command, "@user", 128, userId);
                AddText(command, "@reason", 500, block?.Reason);
                AddText(command, "@by", 128, block?.By);
                command.Parameters.Add(new SqlParameter("@at", SqlDbType.DateTime2) { Scale = 3, Value = (object?)block?.At.UtcDateTime ?? DBNull.Value });
                if (await command.ExecuteScalarAsync(ct) is not string before)
                {
                    return null;
                }

                var status = Enum.Parse<TenantUserStatus>(before);
                if (block is not null || status == TenantUserStatus.Blocked)
                {
                    await audit();
                    await transaction.CommitAsync(CancellationToken.None);
                }

                return status;
            },
            ct);
}
