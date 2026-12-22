using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Runs;

/// <summary>
/// The only way to the agent DB for the tables of the app (E15 §5.1, FR-SEC-009). Row-level security
/// (<c>sec.tenant_isolation</c>) shows a connection only the rows of the tenant in its session context.
/// </summary>
public interface IAgentDbConnectionFactory
{
    /// <summary>
    /// A connection as <c>colorfly_app</c> whose session context holds <paramref name="tenantId"/> under the read-only key
    /// <c>tenant_id</c>. A pooled connection is reset before reuse, which clears the context.
    /// </summary>
    /// <exception cref="Core.Tenancy.TenantContextMissingException"><paramref name="tenantId"/> is empty; nothing is sent.</exception>
    Task<SqlConnection> OpenForTenantAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// A connection in the database role <c>colorfly_ops_role</c>, which sees every tenant. Only for the named jobs of
    /// <see cref="Core.Jobs.SystemJob"/>; each use is audited with the name. Called only from the namespace <c>Jobs</c>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="jobName"/> is not a known job.</exception>
    Task<SqlConnection> OpenForSystemAsync(string jobName, CancellationToken ct);

    /// <summary>
    /// A connection as <c>colorfly_app</c> without a tenant, for the tables that have no <c>tenant_id</c> (catalogue
    /// versions, templates, instances and the like). Row-level security shows it no tenant row at all.
    /// </summary>
    Task<SqlConnection> OpenWithoutTenantAsync(CancellationToken ct);
}
