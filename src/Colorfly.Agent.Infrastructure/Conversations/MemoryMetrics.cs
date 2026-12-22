using System.Diagnostics.Metrics;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>Metrics of E04 §8.3, on the agent's own meter.</summary>
internal sealed class MemoryMetrics
{
    private readonly Histogram<int> contextTokens;
    private readonly Counter<long> summaries;
    private readonly Counter<long> storedBytes;

    public MemoryMetrics(IMeterFactory meters)
    {
        var meter = meters.Create(new MeterOptions("Colorfly.Agent"));
        contextTokens = meter.CreateHistogram<int>("colorfly.memory.context_tokens", description: "Estimated input tokens at the start of a run");
        summaries = meter.CreateCounter<long>("colorfly.memory.summaries", description: "Summaries written");
        storedBytes = meter.CreateCounter<long>("colorfly.results.stored_bytes", "By", "Compressed size of the stored results");
    }

    public void ContextBuilt(Guid tenantId, int tokens) => contextTokens.Record(tokens, Tag(tenantId));

    public void SummaryWritten(Guid tenantId) => summaries.Add(1, Tag(tenantId));

    public void ResultStored(Guid tenantId, long bytes) => storedBytes.Add(bytes, Tag(tenantId));

    private static KeyValuePair<string, object?> Tag(Guid tenantId) => new("tenant_id", tenantId.ToString("D"));
}
