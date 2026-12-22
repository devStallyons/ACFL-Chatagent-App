using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Jobs;

/// <summary>
/// The one place that asks for a system connection (E15 §3.7 step 5, TC-SEC-070). It takes a <see cref="SystemJob"/>,
/// so only a named job gets one; an architecture test keeps <c>OpenForSystemAsync</c> in this namespace.
/// </summary>
internal static class SystemConnections
{
    public static Task<SqlConnection> OpenAsync(IAgentDbConnectionFactory connections, SystemJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(job);
        return connections.OpenForSystemAsync(job.Name, ct);
    }
}
