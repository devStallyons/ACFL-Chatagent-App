using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.AgentLoop;

/// <summary>Names for the output guard, from the registry snapshot and the connection string of the agent database.</summary>
/// <param name="registry">All tenants, the deleted ones included: their names are just as confidential.</param>
/// <param name="agentConnectionString">Connection string <c>AgentDb</c>, or null.</param>
internal sealed class ProtectedNames(TenantRegistry registry, string? agentConnectionString) : IProtectedNames
{
    private readonly string? agentHost = HostOf(agentConnectionString);
    private HostList hosts = new(-1, []);

    public IReadOnlyList<string> OtherTenants(Guid tenantId) =>
        [.. registry.Entries.Where(entry => entry.TenantId != tenantId).Select(entry => entry.DisplayName)];

    public IReadOnlyList<string> Hosts
    {
        get
        {
            var generation = registry.Generation;
            if (hosts.Generation != generation)
            {
                hosts = new(generation, [.. registry.Entries
                    .SelectMany(entry => new[] { entry.Database?.Host, entry.Database?.HostNameInCertificate })
                    .Append(agentHost)
                    .OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)]);
            }

            return hosts.Names;
        }
    }

    private static string? HostOf(string? connectionString)
    {
        try
        {
            var source = new SqlConnectionStringBuilder(connectionString).DataSource;
            var start = source.IndexOf(':', StringComparison.Ordinal) + 1; // tcp:
            var end = source.IndexOfAny([',', '\\'], start);
            return source[start..(end < 0 ? source.Length : end)].Trim() is { Length: > 0 } host ? host : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            return null; // every use of this connection string reports it
        }
    }

    private sealed record HostList(long Generation, IReadOnlyList<string> Names);
}
