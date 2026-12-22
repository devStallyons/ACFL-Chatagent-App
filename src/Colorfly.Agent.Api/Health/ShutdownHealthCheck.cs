using Colorfly.Agent.Core.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Colorfly.Agent.Api.Health;

/// <summary>Readiness check: fails from the stop signal on (E01 §5.1).</summary>
public sealed class ShutdownHealthCheck(IShutdownCoordinator coordinator) : IHealthCheck
{
    public const string Name = "shutdown";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(coordinator.IsStopping ? HealthCheckResult.Unhealthy("The instance is stopping.") : HealthCheckResult.Healthy());
}
