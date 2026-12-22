using System.Runtime.CompilerServices;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Search;
using Colorfly.Agent.Core.Catalogues;

namespace Colorfly.Agent.Catalogue;

/// <summary>Gives the overrides of a tenant (FR-CAT-008), at most <c>Catalogue:OverrideRefreshSeconds</c> old.</summary>
public interface ICatalogueOverrides
{
    ValueTask<TenantOverrides> ForTenantAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>
/// The overrides of one tenant at one moment (E06 §3.5). Immutable: a change gives a new object. They are laid over a snapshot
/// at run time and never change it, so the shared prompt prefix stays the same for every tenant.
/// </summary>
public sealed class TenantOverrides
{
    private readonly Dictionary<string, CatalogueOverride> byEntry;
    private readonly ConditionalWeakTable<CatalogueSnapshot, SearchIndex> indexes = [];
    private readonly ConditionalWeakTable<DimensionEntry, DimensionEntry> dimensions = [];

    public TenantOverrides(IEnumerable<CatalogueOverride> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        byEntry = overrides.ToDictionary(item => item.EntryId, StringComparer.Ordinal);
        Disabled = [.. byEntry.Values.Where(item => item.Enabled == false).Select(item => item.EntryId).Order(StringComparer.Ordinal)];
    }

    public static TenantOverrides None { get; } = new([]);

    /// <summary>Ids the tenant has switched off, sorted.</summary>
    public IReadOnlyList<string> Disabled { get; }

    public IReadOnlyCollection<CatalogueOverride> All => byEntry.Values;

    internal bool IsDisabled(string id) => byEntry.TryGetValue(id, out var item) && item.Enabled == false;

    /// <summary>The search index with the synonyms of the tenant added; the shared one when it has none.</summary>
    internal SearchIndex IndexFor(CatalogueSnapshot snapshot)
    {
        if (!byEntry.Values.Any(item => item.Synonyms is { IsEmpty: false }))
        {
            return snapshot.Index;
        }

        return indexes.GetValue(snapshot, own =>
        {
            var content = own.Content with
            {
                Reports = own.Content.Reports.ToDictionary(pair => pair.Key, pair => pair.Value with { Synonyms = Merge(pair.Value) }, StringComparer.Ordinal),
                Metrics = own.Content.Metrics.ToDictionary(pair => pair.Key, pair => pair.Value with { Synonyms = Merge(pair.Value) }, StringComparer.Ordinal),
            };
            return new SearchIndex(content, own.Index.Words);
        });
    }

    /// <summary>The dimension with the value synonyms of the tenant added.</summary>
    internal DimensionEntry WithValues(DimensionEntry dimension) =>
        byEntry.TryGetValue(dimension.Id, out var item) && item.ValueSynonyms is { Count: > 0 } extra
            ? dimensions.GetValue(dimension, own =>
            {
                var values = own.ValueSynonyms.ToDictionary(StringComparer.Ordinal);
                foreach (var (word, value) in extra)
                {
                    values.TryAdd(word, value); // the global ones are never removed (E06 §3.5)
                }

                return own with { ValueSynonyms = values };
            })
            : dimension;

    private Synonyms Merge(CatalogueEntry entry) => byEntry.TryGetValue(entry.Id, out var item) && item.Synonyms is { IsEmpty: false } extra
        ? new()
        {
            En = [.. entry.Synonyms.En.Concat(extra.En).Distinct(StringComparer.Ordinal)],
            Hi = [.. entry.Synonyms.Hi.Concat(extra.Hi).Distinct(StringComparer.Ordinal)],
            Hinglish = [.. entry.Synonyms.Hinglish.Concat(extra.Hinglish).Distinct(StringComparer.Ordinal)],
        }
        : entry.Synonyms;
}
