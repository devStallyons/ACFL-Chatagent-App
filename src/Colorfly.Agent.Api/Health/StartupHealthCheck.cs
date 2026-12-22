using Colorfly.Agent.Api.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Colorfly.Agent.Api.Health;

/// <summary>Readiness check: passes once the instance has left the state Starting (E01 §8.1).</summary>
internal sealed class StartupHealthCheck(InstanceStartup startup) : IHealthCheck
{
    public const string Name = "startup";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(startup.IsComplete ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("The start is not finished, or the agent DB migration failed."));
}
