using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Health;

/// <summary>
/// Readiness check: the tenant registry is loaded and was read recently (E01 §5.1). An empty registry is fine. The
/// databases of the tenants are never part of readiness.
/// </summary>
public sealed class RegistryHealthCheck(ITenantRegistry registry, IOptions<RegistryOptions> options, TimeProvider time) : IHealthCheck
{
    public const string Name = "registry";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(
            registry.Generation == 0 ? new(context.Registration.FailureStatus, "The registry is not loaded.")
            : time.GetUtcNow() - registry.LastRefreshUtc > TimeSpan.FromSeconds(options.Value.StaleAfterSeconds)
                ? new(context.Registration.FailureStatus, "The registry could not be read for too long.")
                : HealthCheckResult.Healthy());
    }
}
