using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>The listeners an endpoint is served on.</summary>
[Flags]
public enum AgentListeners
{
    None = 0,
    Public = 1,
    Admin = 2,
}

/// <summary>Endpoint metadata: the listeners this endpoint is served on.</summary>
public sealed record ListenerMetadata(AgentListeners Listeners);

/// <summary>Two Kestrel listeners, public and admin (E01 §5.1).</summary>
public static class ListenerExtensions
{
    /// <summary>
    /// Arguments for the host builder that blank <c>ASPNETCORE_URLS</c> and <c>ASPNETCORE_HTTP_PORTS</c>, which compose and
    /// the base images set: only <see cref="ListenerOptions"/> decides. Hosting reads them before any later setting applies.
    /// </summary>
    internal static readonly string[] NoOtherAddresses = ["--urls=", "--http_ports=", "--https_ports="];

    public static WebApplicationBuilder AddAgentListeners(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IValidateOptions<ListenerOptions>, ListenerOptionsValidator>();
        builder.Services.AddSingleton<MatcherPolicy, ListenerMatcherPolicy>();
        builder.Services.AddOptions<ListenerOptions>().BindConfiguration(ListenerOptions.Section).ValidateOnStart();
        builder.Services.AddOptions<KestrelServerOptions>().Configure<IOptions<ListenerOptions>>((kestrel, listeners) =>
        {
            kestrel.ListenAnyIP(listeners.Value.PublicPort);
            kestrel.ListenAnyIP(listeners.Value.AdminPort);
        });
        return builder;
    }

    /// <summary>A route group whose endpoints are served on the given listeners only.</summary>
    public static RouteGroupBuilder MapListeners(this IEndpointRouteBuilder endpoints, AgentListeners listeners)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapGroup(string.Empty).WithMetadata(new ListenerMetadata(listeners));
    }
}
