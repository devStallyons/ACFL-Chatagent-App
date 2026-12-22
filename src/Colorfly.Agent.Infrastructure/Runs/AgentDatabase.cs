using System.Data;
using System.Globalization;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Runs;

/// <summary>
/// Connections and commands for the schema <c>app</c> of the agent database. Each piece of work says whose rows it
/// touches: one tenant (<see cref="UseAsync{T}(Guid, Func{SqlConnection, Task{T}}, CancellationToken)"/>), no tenant
/// (<see cref="UseWithoutTenantAsync{T}"/>, for the tables without <c>tenant_id</c>) or every tenant for a named job
/// (<see cref="UseForJobAsync{T}"/>). Row-level security holds each connection to that (FR-SEC-009).
/// </summary>
/// <param name="connections">Opens the connections.</param>
internal sealed class AgentDatabase(IAgentDbConnectionFactory connections)
{
    private const int Attempts = 4;

    private const int DuplicateKeyInIndex = 2601;
    private const int DuplicateKey = 2627;
    private const int DeadlockVictim = 1205;

    /// <summary>A database whose system connections are refused, as there is no audit trail to note them.</summary>
    /// <param name="connectionString">Connection string <c>AgentDb</c>; null or empty fails every call.</param>
    public AgentDatabase(string? connectionString)
        : this(new AgentDbConnectionFactory(connectionString))
    {
    }

    /// <summary>
    /// Runs the work on a connection that sees only the rows of <paramref name="tenantId"/>, and once more when another
    /// request was faster or a deadlock was resolved. So the work must be one statement or one transaction.
    /// </summary>
    /// <exception cref="TenantContextMissingException"><paramref name="tenantId"/> is empty; nothing is sent.</exception>
    /// <exception cref="RunStoreException">The database cannot be used.</exception>
    public Task<T> UseAsync<T>(Guid tenantId, Func<SqlConnection, Task<T>> action, CancellationToken ct)
    {
        TenantContextMissingException.Require(tenantId);
        return RunAsync(token => connections.OpenForTenantAsync(tenantId, token), action, ct);
    }

    /// <summary>As <see cref="UseAsync{T}(Guid, Func{SqlConnection, Task{T}}, CancellationToken)"/> for the tenant of <paramref name="caller"/>.</summary>
    /// <exception cref="TenantContextMissingException"><paramref name="caller"/> has no tenant; nothing is sent.</exception>
    /// <exception cref="RunStoreException">The database cannot be used.</exception>
    public Task<T> UseAsync<T>(TenantUserContext? caller, Func<SqlConnection, Task<T>> action, CancellationToken ct) =>
        UseAsync(TenantContextMissingException.Require(caller), action, ct);

    /// <summary>As <see cref="UseAsync{T}(Guid, Func{SqlConnection, Task{T}}, CancellationToken)"/> for the tables without <c>tenant_id</c>; tenant rows stay hidden.</summary>
    /// <exception cref="RunStoreException">The database cannot be used.</exception>
    public Task<T> UseWithoutTenantAsync<T>(Func<SqlConnection, Task<T>> action, CancellationToken ct) =>
        RunAsync(connections.OpenWithoutTenantAsync, action, ct);

    /// <summary>As <see cref="UseAsync{T}(Guid, Func{SqlConnection, Task{T}}, CancellationToken)"/> on the audited system connection of <paramref name="job"/>, which sees every tenant.</summary>
    /// <exception cref="RunStoreException">The database cannot be used.</exception>
    public Task<T> UseForJobAsync<T>(SystemJob job, Func<SqlConnection, Task<T>> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        return RunAsync(token => SystemConnections.OpenAsync(connections, job, token), action, ct);
    }

    /// <summary>On the connection that <paramref name="scope"/> names: the tenant's, or the system connection of a job.</summary>
    /// <exception cref="TenantContextMissingException">The scope names neither; nothing is sent.</exception>
    /// <exception cref="RunStoreException">The database cannot be used.</exception>
    public Task<T> UseAsync<T>(AgentDbScope scope, Func<SqlConnection, Task<T>> action, CancellationToken ct) => scope.Job is { } job
        ? UseForJobAsync(job, action, ct)
        : UseAsync(scope.TenantId, action, ct);

    private static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<SqlConnection>> open, Func<SqlConnection, Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await open(ct);
                return await action(connection);
            }
            catch (SqlException ex) when (ex.Number is DuplicateKey or DuplicateKeyInIndex or DeadlockVictim && attempt < Attempts)
            {
                // Another request was faster. Its transaction has ended, so the next attempt sees the result.
            }
            catch (SqlException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct); // SqlClient reports a cancelled command as a SQL error
            }
            catch (SqlException ex)
            {
                throw new RunStoreException(string.Create(CultureInfo.InvariantCulture, $"The agent database is not available: SQL error {ex.Number}."));
            }
        }
    }

    /// <summary>A command with the parameters <c>@tenant</c> and <c>@user</c> (BR-CONV-E04-01).</summary>
    public static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, TenantUserContext caller, string sql)
    {
        // Every caller passes a constant text.
#pragma warning disable CA2100
        var command = new SqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = caller.TenantId;
        AddText(command, "@user", 128, caller.UserId);
        return command;
    }

    public static void AddText(SqlCommand command, string name, int size, string? value) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;

    public static void AddAnsi(SqlCommand command, string name, int size, string? value) =>
        command.Parameters.Add(name, SqlDbType.VarChar, size).Value = (object?)value ?? DBNull.Value;

    public static void AddInt(SqlCommand command, string name, int? value) =>
        command.Parameters.Add(name, SqlDbType.Int).Value = (object?)value ?? DBNull.Value;

    public static void AddBit(SqlCommand command, string name, bool value) => command.Parameters.Add(name, SqlDbType.Bit).Value = value;

    public static void AddTime(SqlCommand command, string name, DateTimeOffset value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.DateTime2) { Scale = 3, Value = value.UtcDateTime });
}

/// <summary>
/// Whose rows a store method that serves requests and jobs alike may touch: those of one tenant, or every tenant for a
/// named job (FR-SEC-009). The default names neither and fails with <see cref="TenantContextMissingException"/>.
/// </summary>
internal readonly record struct AgentDbScope
{
    private AgentDbScope(Guid tenantId, SystemJob? job) => (TenantId, Job) = (tenantId, job);

    public Guid TenantId { get; }

    public SystemJob? Job { get; }

    public static AgentDbScope Tenant(Guid tenantId) => new(tenantId, null);

    public static AgentDbScope ForJob(SystemJob job) => new(Guid.Empty, job ?? throw new ArgumentNullException(nameof(job)));

    public static implicit operator AgentDbScope(SystemJob job) => ForJob(job);
}
