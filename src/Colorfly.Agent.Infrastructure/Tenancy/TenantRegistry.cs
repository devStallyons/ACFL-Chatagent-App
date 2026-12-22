using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Holds the current, immutable snapshot of the registry. <see cref="RegistryCacheService"/> replaces it.</summary>
internal sealed class TenantRegistry : ITenantRegistry
{
    private readonly TimeProvider time;
    private readonly TenancyMetrics metrics;
    private volatile Snapshot snapshot = new(0, [], DateTimeOffset.MinValue);

    public TenantRegistry(TimeProvider time, TenancyMetrics metrics)
    {
        this.time = time;
        this.metrics = metrics;
        metrics.ObserveGeneration(() => Generation);
    }

    public long Generation => snapshot.Generation;

    public DateTimeOffset LastRefreshUtc => snapshot.RefreshedAt;

    public IReadOnlyCollection<TenantEntry> Entries => snapshot.ById.Values;

    public bool TryResolve(string identifier, [NotNullWhen(true)] out TenantEntry? entry)
    {
        var started = time.GetTimestamp();
        entry = null;
        var found = identifier is not null && snapshot.ByIdentifier.TryGetValue(identifier, out entry);
        metrics.Resolved(time.GetElapsedTime(started));
        return found;
    }

    public bool TryGetById(Guid tenantId, [NotNullWhen(true)] out TenantEntry? entry) => snapshot.ById.TryGetValue(tenantId, out entry);

    public void Replace(long generation, IEnumerable<TenantEntry> entries) => snapshot = new(generation, entries.ToList(), time.GetUtcNow());

    /// <summary>The registry file still has the generation of the snapshot.</summary>
    public void Confirm() => snapshot = snapshot with { RefreshedAt = time.GetUtcNow() };

    private sealed record Snapshot(
        long Generation, FrozenDictionary<string, TenantEntry> ByIdentifier, FrozenDictionary<Guid, TenantEntry> ById, DateTimeOffset RefreshedAt)
    {
        public Snapshot(long generation, List<TenantEntry> entries, DateTimeOffset refreshedAt)
            : this(
                generation,
                entries.ToFrozenDictionary(e => e.Identifier, StringComparer.Ordinal),
                entries.ToFrozenDictionary(e => e.TenantId),
                refreshedAt)
        {
        }
    }
}
