using System.Diagnostics;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// Opens a connection and starts a command on it. All queries of the agent on a tenant database come through here
/// (BR-SQL-E07-01): those of the tools, the dry runs and the read of the row scope. There is no transaction, because the
/// login can only read (DR-0056).
/// </summary>
internal sealed partial class TenantQueryRunner(ITenantDb databases, IAuditLog audit, ILogger<TenantQueryRunner> logger)
{
    public async Task<TenantQuery> StartAsync(
        TenantContext tenant, string sql, IReadOnlyList<QueryParameter> parameters, int costLimit, TimeSpan timeout, CancellationToken ct)
    {
        TenantConnectionLease lease;
        try
        {
            lease = await databases.OpenAsync(tenant, ct);
        }
        catch (TenantDbUnavailableException ex) when (ex.Failure == TenantDbFailure.LoginFailed)
        {
            await AlertAsync("tenant.login_failed", tenant, null, new() { ["sqlError"] = ex.SqlErrorNumber });
            throw;
        }

        return await TenantQuery.StartAsync(lease, sql, parameters, costLimit, timeout, ct);
    }

    /// <summary>All rows of a small query.</summary>
    public async Task<List<object?[]>> ReadAsync(
        TenantContext tenant, string sql, IReadOnlyList<QueryParameter> parameters, int maxRows, TimeSpan timeout, CancellationToken ct)
    {
        await using var query = await StartAsync(tenant, sql, parameters, 0, timeout, ct);
        var rows = new List<object?[]>();
        while (rows.Count < maxRows && await query.NextAsync() is { } row)
        {
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>Something an administrator has to look at. A failure to write it is logged, the run goes on.</summary>
    public async Task AlertAsync(string type, TenantContext tenant, string? runId, Dictionary<string, object?> payload)
    {
        payload["actorType"] = ActorType.System;
        try
        {
            await audit.WriteEventAsync(
                new(type, "system", AuditOutcome.Failed) { TenantId = tenant.TenantId, RunId = runId, Payload = payload }, CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            LogAuditFailed(type, tenant.TenantId, ex.Message);
        }
    }

    /// <summary>A span without the SQL text (FR-AUD-005).</summary>
    public static Activity? StartSpan(TenantContext tenant, int? tier, QueryPurpose purpose)
    {
        var span = AgentTelemetry.Source.StartActivity("db.query", ActivityKind.Client);
        span?.SetTag("db.system", "mssql");
        span?.SetTag("tenant_id", tenant.TenantId.ToString("D"));
        span?.SetTag("colorfly.tier", tier);
        span?.SetTag("colorfly.purpose", QueryNames.Of(purpose));
        return span;
    }

    [LoggerMessage(EventId = 6002, EventName = "sql.audit_failed", Level = LogLevel.Error, Message = "Audit event {Type} of tenant {TenantId} not written: {Error}")]
    private partial void LogAuditFailed(string type, Guid tenantId, string error);
}
