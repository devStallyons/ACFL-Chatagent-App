namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Opens limited, isolated, read-only connections to tenant databases (E02 §3.5 steps 7-12).</summary>
public interface ITenantDb
{
    /// <summary>Opens a connection. Dispose the lease as soon as the last result is read: a tenant has few connections.</summary>
    /// <exception cref="TenantDbUnavailableException">The connection could not be opened; the reason is not for the client.</exception>
    Task<TenantConnectionLease> OpenAsync(TenantContext tenant, CancellationToken ct);

    BreakerState GetBreakerState(Guid tenantId);
}

/// <summary>State of a tenant's circuit breaker (E02 §8.2). The values are those of the metric.</summary>
public enum BreakerState
{
    Closed = 0,
    HalfOpen = 1,
    Open = 2,
}
