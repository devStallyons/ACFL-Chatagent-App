using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Search;

namespace Colorfly.Agent.Catalogue;

/// <summary>
/// The catalogue as one role of one tenant sees it. Whatever the role may not use, or the tenant has switched off, does not
/// exist here (BR-CAT-E06-05, FR-CAT-008).
/// </summary>
/// <param name="snapshot">The version the run uses.</param>
/// <param name="role">Portal role of the user.</param>
/// <param name="overrides">Of the tenant; null for none.</param>
internal sealed class CatalogueView(CatalogueSnapshot snapshot, string role, TenantOverrides? overrides = null)
{
    private readonly TenantOverrides overrides = overrides ?? TenantOverrides.None;

    private const int MaxOptions = 20;

    /// <summary>A report has a longer id than a dimension, and is found by a search anyway (E06 §3.1 step 3a).</summary>
    private const int MaxReports = 10;

    public CatalogueSnapshot Snapshot => snapshot;

    public string Role => role;

    /// <summary>The search index with the synonyms of the tenant.</summary>
    public SearchIndex Index => overrides.IndexFor(snapshot);

    public ReportEntry? Report(string id) => Visible(snapshot.Content.Reports.GetValueOrDefault(id));

    public MetricEntry? Metric(string id) => Visible(snapshot.Content.Metrics.GetValueOrDefault(id));

    public DimensionEntry? Dimension(string id) => Visible(snapshot.Content.Dimensions.GetValueOrDefault(id)) is { } dimension ? overrides.WithValues(dimension) : null;

    public IEnumerable<ReportEntry> Reports => snapshot.Content.Reports.Values.Where(Listed);

    public IEnumerable<MetricEntry> Metrics => snapshot.Content.Metrics.Values.Where(Listed);

    public IEnumerable<DimensionEntry> Dimensions => snapshot.Content.Dimensions.Values.Where(Listed).Select(overrides.WithValues);

    /// <summary>The reports to offer for an id that does not exist.</summary>
    public IReadOnlyList<string> ClosestReports(string id) => [.. Closest(id, Reports.Select(report => report.Id)).Take(MaxReports)];

    /// <summary>The ids that look most like a wrong one (FR-CAT-006).</summary>
    public static IReadOnlyList<string> Closest(string id, IEnumerable<string> ids) =>
        [.. ids.Select(other => (Id: other, Score: Likeness(id, other))).OrderByDescending(pair => pair.Score).ThenBy(pair => pair.Id, StringComparer.Ordinal)
            .Take(MaxOptions).Select(pair => pair.Id)];

    /// <summary>A deprecated entry still answers old queries, but nobody is pointed to it.</summary>
    public bool Listed(CatalogueEntry entry) => entry.Status == EntryStatus.Active && Visible(entry) is not null;

    private T? Visible<T>(T? entry)
        where T : CatalogueEntry => entry?.AllowedFor(role) == true && !overrides.IsDisabled(entry.Id) ? entry : null;

    /// <summary>Share of the pairs of letters that both have, 0-1.</summary>
    private static double Likeness(string a, string b)
    {
        var (first, second) = (Pairs(a), Pairs(b));
        return first.Count + second.Count == 0 ? 0 : 2.0 * first.Intersect(second).Count() / (first.Count + second.Count);

        static HashSet<string> Pairs(string text) => [.. Enumerable.Range(0, Math.Max(0, text.Length - 1)).Select(i => text.Substring(i, 2))];
    }
}
