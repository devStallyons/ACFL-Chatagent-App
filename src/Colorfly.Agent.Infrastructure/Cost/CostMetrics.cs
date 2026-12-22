using System.Diagnostics.Metrics;
using Colorfly.Agent.Core.Llm;

namespace Colorfly.Agent.Infrastructure.Cost;

/// <summary>Metrics for model calls and budget (E13 §5.4), on the agent's own meter.</summary>
internal sealed class CostMetrics
{
    private readonly Counter<long> calls;
    private readonly Counter<long> tokens;
    private readonly Counter<double> cost;
    private readonly Gauge<double> usedRatio;

    public CostMetrics(IMeterFactory meters)
    {
        var meter = meters.Create(new MeterOptions("Colorfly.Agent"));
        calls = meter.CreateCounter<long>("colorfly.llm.calls", "{call}", "Model calls");
        tokens = meter.CreateCounter<long>("colorfly.llm.tokens", "{token}", "Tokens of the model calls; the input is without the cache");
        cost = meter.CreateCounter<double>("colorfly.llm.cost", "USD", "Cost of the model calls");
        usedRatio = meter.CreateGauge<double>("colorfly.budget.used_ratio", "1", "Cost of the month in India as a part of the budget");
    }

    /// <param name="record">The call.</param>
    /// <param name="costUsd">Null when there is no price for it.</param>
    public void CallRecorded(LlmCallRecord record, decimal? costUsd)
    {
        var tenant = Tag(record.Call.Run.Caller.TenantId);
        calls.Add(1, tenant, new("purpose", record.Call.Purpose.ToString()), new("status", record.ErrorType ?? "ok"));
        if (record.Call.Usage is { } usage)
        {
            tokens.Add(usage.Input, tenant, new("kind", "input"));
            tokens.Add(usage.CacheRead, tenant, new("kind", "cache_read"));
            tokens.Add(usage.CacheWrite, tenant, new("kind", "cache_write"));
            tokens.Add(usage.Output, tenant, new("kind", "output"));
        }

        if (costUsd is { } usd)
        {
            cost.Add((double)usd, tenant);
        }
    }

    public void BudgetUsed(Guid tenantId, decimal ratio) => usedRatio.Record((double)ratio, Tag(tenantId));

    private static KeyValuePair<string, object?> Tag(Guid tenantId) => new("tenant_id", tenantId.ToString("D"));
}
