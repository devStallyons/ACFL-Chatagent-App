using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Infrastructure.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Colorfly.Agent.Api.Health;

/// <summary><c>/health/live</c> and <c>/health/ready</c> (E01 §5.1). Tenant databases are never part of readiness.</summary>
public static class HealthEndpoints
{
    /// <summary>Tag of the checks that decide readiness.</summary>
    public const string ReadyTag = "ready";

    private static readonly StatusBody Live = new("live");

    public static IServiceCollection AddAgentHealth(this IServiceCollection services)
    {
        services.AddSingleton(sp => new AgentDbHealthCheck(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("AgentDb") ?? string.Empty));

        // agentDb and keyRing keep their limits themselves; a second one here would race with them.
        services.AddHealthChecks()
            .AddCheck<AgentDbHealthCheck>(AgentDbHealthCheck.Name, HealthStatus.Unhealthy, [ReadyTag])
            .AddCheck<RegistryHealthCheck>(RegistryHealthCheck.Name, HealthStatus.Unhealthy, [ReadyTag])
            .AddCheck<KeyRingHealthCheck>(KeyRingHealthCheck.Name, HealthStatus.Unhealthy, [ReadyTag])
            .AddCheck<StartupHealthCheck>(StartupHealthCheck.Name, HealthStatus.Unhealthy, [ReadyTag])
            .AddCheck<ShutdownHealthCheck>(ShutdownHealthCheck.Name, HealthStatus.Unhealthy, [ReadyTag]);
        services.AddHostedService<InstanceReadiness>();
        return services;
    }

    public static void MapAgentHealth(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapListeners(AgentListeners.Public | AgentListeners.Admin).MapGet("/health/live", () => Live);

        endpoints.MapListeners(AgentListeners.Public).MapGet("/health/ready", async (HealthCheckService health, HttpContext http) =>
        {
            var report = await CheckAsync(health, http);
            return Results.Json(new StatusBody(StatusOf(report)), statusCode: StatusCodeOf(report));
        });

        endpoints.MapListeners(AgentListeners.Admin).MapGet("/health/ready", async (HealthCheckService health, HttpContext http) =>
        {
            var report = await CheckAsync(health, http);
            var checks = report.Entries.ToDictionary(
                e => e.Key, e => new CheckBody(e.Value.Status.ToString(), (long)e.Value.Duration.TotalMilliseconds), StringComparer.Ordinal);
            return Results.Json(new ReadinessBody(StatusOf(report), checks), statusCode: StatusCodeOf(report));
        });
    }

    private static Task<HealthReport> CheckAsync(HealthCheckService health, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return health.CheckHealthAsync(IsReadyCheck, http.RequestAborted);
    }

    internal static bool IsReadyCheck(HealthCheckRegistration check) => check.Tags.Contains(ReadyTag);

    // Every check must pass, so Degraded is not ready either.
    private static string StatusOf(HealthReport report) => report.Status == HealthStatus.Healthy ? "ready" : "not_ready";

    private static int StatusCodeOf(HealthReport report) =>
        report.Status == HealthStatus.Healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;

    private sealed record StatusBody(string Status);

    private sealed record CheckBody(string Status, long DurationMs);

    private sealed record ReadinessBody(string Status, IReadOnlyDictionary<string, CheckBody> Checks);
}
