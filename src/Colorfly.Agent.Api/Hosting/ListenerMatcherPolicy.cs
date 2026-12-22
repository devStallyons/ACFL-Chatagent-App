using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>
/// Serves an endpoint only on the listeners of its <see cref="ListenerMetadata"/>, decided by the local port of the
/// connection. <c>RequireHost</c> would decide by the Host header: a caller on the public port could reach admin
/// endpoints with <c>Host: x:8081</c>, and nobody could reach the public ones through a proxy or another published port.
/// </summary>
internal sealed class ListenerMatcherPolicy(IOptions<ListenerOptions> options) : MatcherPolicy, INodeBuilderPolicy
{
    private static readonly AgentListeners[] Branches = [AgentListeners.Public, AgentListeners.Admin, AgentListeners.None];

    /// <summary>
    /// Before the framework's policy for HTTP methods (-1000). That one answers 405 when a path exists for another
    /// method, so it may only see the endpoints of the listener the request came in on.
    /// </summary>
    public override int Order => -2000;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.Any(e => e.Metadata.GetMetadata<ListenerMetadata>() is not null);
    }

    public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return [.. Branches
            .Select(listener => new PolicyNodeEdge(listener, [.. endpoints.Where(e => IsServedOn(e, listener))]))
            .Where(edge => edge.Endpoints.Count > 0)];
    }

    /// <param name="exitDestination">Leads to 404: no endpoint of this path is served on the listener.</param>
    /// <param name="edges">One edge for each listener that serves the path.</param>
    public PolicyJumpTable BuildJumpTable(int exitDestination, IReadOnlyList<PolicyJumpTableEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(edges);
        var destinations = edges.ToDictionary(e => (AgentListeners)e.State, e => e.Destination);
        return new ListenerJumpTable(
            options.Value,
            destinations.GetValueOrDefault(AgentListeners.Public, exitDestination),
            destinations.GetValueOrDefault(AgentListeners.Admin, exitDestination),
            destinations.GetValueOrDefault(AgentListeners.None, exitDestination));
    }

    private static bool IsServedOn(Endpoint endpoint, AgentListeners listener) =>
        endpoint.Metadata.GetMetadata<ListenerMetadata>() is not { } metadata || (metadata.Listeners & listener) != AgentListeners.None;

    private sealed class ListenerJumpTable(ListenerOptions ports, int onPublic, int onAdmin, int elsewhere) : PolicyJumpTable
    {
        public override int GetDestination(HttpContext httpContext)
        {
            var port = httpContext.Connection.LocalPort;
            return port == ports.PublicPort ? onPublic : port == ports.AdminPort ? onAdmin : elsewhere;
        }
    }
}
