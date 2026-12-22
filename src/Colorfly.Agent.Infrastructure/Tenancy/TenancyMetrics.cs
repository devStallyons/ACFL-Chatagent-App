using System.Diagnostics.Metrics;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Metrics of E02 §8.3, on the agent's own meter.</summary>
internal sealed class TenancyMetrics
{
    private const string TenantTag = "tenant_id";

    private readonly Meter meter;
    private readonly Histogram<double> resolveDuration;
    private readonly Counter<long> refreshFailures;
    private readonly Histogram<double> openDuration;
    private readonly Counter<long> openFailures;
    private readonly Counter<long> waitTimeouts;

    public TenancyMetrics(IMeterFactory meters)
    {
        meter = meters.Create(new MeterOptions("Colorfly.Agent"));
        resolveDuration = meter.CreateHistogram<double>("colorfly.tenant.resolve.duration", "ms", "Lookup of a tenant in the registry snapshot");
        refreshFailures = meter.CreateCounter<long>("colorfly.registry.refresh.failures", description: "Failed reads of the registry file");
        openDuration = meter.CreateHistogram<double>("colorfly.tenantdb.open.duration", "ms", "Opening a tenant database connection, without the wait for a slot");
        openFailures = meter.CreateCounter<long>("colorfly.tenantdb.open.failures", description: "Refused or failed opens of a tenant database connection");
        waitTimeouts = meter.CreateCounter<long>("colorfly.tenantdb.pool.wait_timeouts", description: "Opens that found no free connection slot in time");
    }

    public void Resolved(TimeSpan duration) => resolveDuration.Record(duration.TotalMilliseconds);

    public void RefreshFailed() => refreshFailures.Add(1);

    public void Opened(Guid tenantId, TimeSpan duration) => openDuration.Record(duration.TotalMilliseconds, Tag(tenantId));

    public void OpenFailed(Guid tenantId, TenantDbFailure failure)
    {
        openFailures.Add(1, Tag(tenantId), new("reason", TenantDbUnavailableException.CodeOf(failure)));
        if (failure == TenantDbFailure.PoolExhausted)
        {
            waitTimeouts.Add(1, Tag(tenantId));
        }
    }

    public void ObserveGeneration(Func<long> generation) =>
        meter.CreateObservableGauge("colorfly.registry.generation", generation, description: "Generation of the registry snapshot");

    public void ObservePools(Func<IEnumerable<(Guid TenantId, BreakerState Breaker, int InUse)>> pools)
    {
        meter.CreateObservableGauge(
            "colorfly.tenantdb.breaker.state",
            () => pools().Select(p => new Measurement<int>((int)p.Breaker, Tag(p.TenantId))),
            description: "0 closed, 1 half-open, 2 open");
        meter.CreateObservableGauge(
            "colorfly.tenantdb.pool.in_use",
            () => pools().Select(p => new Measurement<int>(p.InUse, Tag(p.TenantId))),
            description: "Connection slots in use");
    }

    private static KeyValuePair<string, object?> Tag(Guid tenantId) => new(TenantTag, tenantId.ToString("D"));
}
