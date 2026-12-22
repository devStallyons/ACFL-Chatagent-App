using System.Collections.Concurrent;
using System.Data;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Runs;

/// <summary>
/// Opens the connections of <see cref="IAgentDbConnectionFactory"/> (E15 §3.7). The system connection logs in as
/// <c>colorfly_ops</c> when <c>ConnectionStrings:AgentDbOps</c> is set. Without it, a connection of its own (never
/// pooled) logs in as <c>colorfly_app</c> and becomes the database user <c>colorfly_ops</c> for good
/// (<c>EXECUTE AS USER … WITH NO REVERT</c>): that user has no login, and the grant scripts let the app impersonate it
/// only while no login <c>colorfly_ops</c> exists.
/// </summary>
public sealed class AgentDbConnectionFactory : IAgentDbConnectionFactory
{
    /// <summary>Audit event of a use of the system connection.</summary>
    public const string SystemConnectionEvent = "security.system_connection";

    /// <summary>Key of the session context that row-level security compares with <c>tenant_id</c>.</summary>
    public const string TenantKey = "tenant_id";

    private const int TimeoutSeconds = 5;

    private readonly string? appConnectionString;
    private readonly string? systemConnectionString;
    private readonly bool systemImpersonates;
    private readonly Func<IAuditLog?> audit;
    private readonly TimeSpan auditInterval;
    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<string, long> lastAudit = new(StringComparer.Ordinal);

    /// <param name="appConnectionString">Connection string <c>AgentDb</c> (login <c>colorfly_app</c>); null or invalid fails every open.</param>
    /// <param name="opsConnectionString">Connection string <c>AgentDbOps</c> (login <c>colorfly_ops</c>), or null.</param>
    /// <param name="audit">The audit trail, asked for at the first system connection (it uses this factory itself).</param>
    /// <param name="auditInterval">
    /// A job that opens system connections again and again is audited once per this time; zero audits every use.
    /// </param>
    /// <param name="time">Clock of <paramref name="auditInterval"/>.</param>
    public AgentDbConnectionFactory(
        string? appConnectionString, string? opsConnectionString, Func<IAuditLog?> audit, TimeSpan auditInterval, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(auditInterval, TimeSpan.Zero);
        this.appConnectionString = Prepare(appConnectionString, pooled: true);
        var ops = string.IsNullOrWhiteSpace(opsConnectionString) ? null : Prepare(opsConnectionString, pooled: true);
        systemImpersonates = ops is null;
        systemConnectionString = ops ?? Prepare(appConnectionString, pooled: false);
        this.audit = audit;
        this.auditInterval = auditInterval;
        this.time = time;
    }

    /// <summary>A factory without audit trail, which therefore opens no system connection.</summary>
    public AgentDbConnectionFactory(string? appConnectionString)
        : this(appConnectionString, null, () => null, TimeSpan.Zero, TimeProvider.System)
    {
    }

    public async Task<SqlConnection> OpenForTenantAsync(Guid tenantId, CancellationToken ct)
    {
        TenantContextMissingException.Require(tenantId); // before anything is sent
        var connection = await OpenAsync(appConnectionString, ct);
        try
        {
            await using var command = new SqlCommand(
                "EXEC sys.sp_set_session_context @key = N'" + TenantKey + "', @value = @tenant, @read_only = 1;", connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            await command.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task<SqlConnection> OpenForSystemAsync(string jobName, CancellationToken ct)
    {
        if (!SystemJob.IsKnown(jobName))
        {
            throw new ArgumentException("Only the named jobs of SystemJob may open a system connection.", nameof(jobName));
        }

        var connection = await OpenAsync(systemConnectionString, ct);
        try
        {
            if (systemImpersonates)
            {
                // The connection is not pooled, so nobody gets it back with the rights of colorfly_ops.
                await using var command = new SqlCommand("EXECUTE AS USER = N'colorfly_ops' WITH NO REVERT;", connection);
                await command.ExecuteNonQueryAsync(ct);
            }

            await AuditAsync(jobName, ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public Task<SqlConnection> OpenWithoutTenantAsync(CancellationToken ct) => OpenAsync(appConnectionString, ct);

    private async Task AuditAsync(string jobName, CancellationToken ct)
    {
        // Unaudited use is not allowed (BR-SEC-E15-13).
        var log = audit() ?? throw new InvalidOperationException("A system connection needs the audit trail.");

        var now = time.GetTimestamp();
        if (auditInterval > TimeSpan.Zero && lastAudit.TryGetValue(jobName, out var last) && time.GetElapsedTime(last, now) < auditInterval)
        {
            return;
        }

        await log.WriteEventAsync(
            new AuditEvent(SystemConnectionEvent, "system", AuditOutcome.Succeeded)
            {
                Payload = new Dictionary<string, object?> { ["job"] = jobName, ["login"] = systemImpersonates ? "colorfly_app as colorfly_ops" : "colorfly_ops" },
            },
            ct);
        lastAudit[jobName] = now;
    }

    private static async Task<SqlConnection> OpenAsync(string? connectionString, CancellationToken ct)
    {
        if (connectionString is null)
        {
            throw new RunStoreException("ConnectionStrings:AgentDb is missing or not a valid connection string.");
        }

        SqlConnection? connection = null;
        try
        {
            connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            return connection;
        }
        catch (Exception ex)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }

            throw ex switch
            {
                // Settings that exclude each other are only found when the connection is created.
                ArgumentException => new RunStoreException("ConnectionStrings:AgentDb is not a valid connection string."),
                InvalidOperationException => new RunStoreException("The agent database is not available: no free connection."),
                _ => ex,
            };
        }
    }

    private static string? Prepare(string? connectionString, bool pooled)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                ConnectTimeout = TimeoutSeconds,
                CommandTimeout = TimeoutSeconds,
                PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock, // work again as soon as the database is back
            };
            if (!pooled)
            {
                builder.Pooling = false;
            }

            return builder.DataSource.Length > 0 ? builder.ConnectionString : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            return null; // the message can quote a value, so it is not kept
        }
    }
}
