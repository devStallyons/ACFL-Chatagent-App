using System.Collections.Concurrent;
using Colorfly.Agent.Core.Places;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Places;

/// <summary>Finds place names in memory. The names of a tenant are read again when they are older than 60 s.</summary>
internal sealed partial class PlaceAliasResolver(
    PlaceAliasStore store, TimeProvider time, IOptions<PlaceAliasOptions> options, ILogger<PlaceAliasResolver> logger) : IPlaceAliasResolver
{
    private readonly ConcurrentDictionary<Guid, Entry> byTenant = new();
    private readonly TimeSpan maxAge = TimeSpan.FromSeconds(options.Value.RefreshSeconds);

    public async Task<IReadOnlyList<PlaceAlias>> ResolveAsync(Guid tenantId, string name, CancellationToken ct)
    {
        var known = byTenant.GetValueOrDefault(tenantId);
        if (known is null || time.GetElapsedTime(known.ReadAt) >= maxAge)
        {
            known = await ReadAsync(tenantId, known, ct);
        }

        return [.. known.Names[PlaceAlias.Normalise(name)]];
    }

    private async Task<Entry> ReadAsync(Guid tenantId, Entry? old, CancellationToken ct)
    {
        try
        {
            var readAt = time.GetTimestamp();
            var names = await store.ReadAllAsync(tenantId, ct);
            return byTenant[tenantId] = new(names.ToLookup(alias => PlaceAlias.Normalise(alias.Alias), StringComparer.Ordinal), readAt);
        }
        catch (RunStoreException ex) when (old is not null)
        {
            LogNotRefreshed(tenantId, ex.Message);
            return old;
        }
    }

    private sealed record Entry(ILookup<string, PlaceAlias> Names, long ReadAt);

    [LoggerMessage(EventId = 6201, EventName = "catalogue.aliases_not_refreshed", Level = LogLevel.Warning, Message = "The place names of tenant {TenantId} stay as they were: {Error}")]
    private partial void LogNotRefreshed(Guid tenantId, string error);
}
