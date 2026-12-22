using Colorfly.Agent.Catalogue.Model;

namespace Colorfly.Agent.Catalogue.Search;

internal enum EntryKind
{
    Any,
    Report,
    Metric,
}

/// <param name="Hits">At most 5 entries.</param>
/// <param name="Found">A report or metric fits well; otherwise SQL may be tried.</param>
/// <param name="DefaultKpis">The KPIs that the role stands for, when the question is about sales or a ranking and names none.</param>
/// <param name="Ambiguous">The entries that fit equally well but show different KPIs.</param>
internal sealed record SearchResult(
    IReadOnlyList<SearchHit> Hits, bool Found, IReadOnlyList<string> DefaultKpis, IReadOnlyList<SearchHit> Ambiguous);

/// <summary>The search of <c>search_catalogue</c> (E06 §3.6, BR-CAT-E06-09).</summary>
internal static class CatalogueSearch
{
    private const int MaxHits = 5;
    private const double LeastScore = 0.15;
    private const double GoodScore = 0.60;
    private const double Margin = 0.10;

    /// <param name="view">The catalogue of the user.</param>
    /// <param name="query">What the model searches for.</param>
    /// <param name="question">What the user wrote: it decides whether a KPI was named, whatever the model made of it.</param>
    /// <param name="kind">Reports, metrics or both.</param>
    public static SearchResult Search(CatalogueView view, string query, string question, EntryKind kind)
    {
        var index = view.Index;
        var words = index.Words.Expand(query).ToList();
        IReadOnlyList<string> defaults = index.Words.LeavesKpiOpen(question) && index.Words.KpisIn(query).Count == 0
            ? view.Snapshot.Content.Intents.RoleDefaults.GetValueOrDefault(view.Role) ?? []
            : [];
        words.AddRange(defaults.SelectMany(index.Words.WordsOf).Where(word => !words.Contains(word)).Distinct(StringComparer.Ordinal).ToList());

        var hits = index.Search(query, words, entry => view.Listed(entry) && kind switch
        {
            EntryKind.Report => entry is ReportEntry,
            EntryKind.Metric => entry is MetricEntry,
            _ => true,
        }).Where(hit => hit.Score >= LeastScore).Take(MaxHits).ToList();
        return new(hits, hits.Count > 0 && IsGood(hits[0].Score), defaults, defaults.Count > 0 ? [] : AmbiguousOf(hits, index.Words.KpisIn(question + " . " + query)));
    }

    /// <summary>
    /// Two good hits that show the same KPI, for example a report and its metric, are no choice for the user: the model takes
    /// one of them. Different KPIs give different figures (FR-AGT-010), unless the question names one.
    /// </summary>
    private static List<SearchHit> AmbiguousOf(List<SearchHit> hits, IReadOnlyList<string> named)
    {
        if (hits.Count < 2 || !IsCloseSecond(hits[0].Score, hits[1].Score))
        {
            return [];
        }

        var different = hits.Where(hit => IsCloseSecond(hits[0].Score, hit.Score))
            .Where(hit => KpiOf(hit.Entry) is not null).GroupBy(hit => KpiOf(hit.Entry)).Select(group => group.First()).ToList();
        return different.Count > 1 && !different.Exists(hit => named.Contains(KpiOf(hit.Entry)!)) ? different : [];
    }

    /// <summary>A report or metric with this score answers the question; below it, SQL may be tried (BR-AGT-E05-06).</summary>
    internal static bool IsGood(double score) => score >= GoodScore;

    /// <summary>
    /// A hit beside the best one makes a choice for the user when both are good and close (BR-AGT-E05-05 b): the score is
    /// at least 0.60 and at most 0.10 below the best.
    /// </summary>
    internal static bool IsCloseSecond(double best, double other) =>
        IsGood(other) && Math.Round(best - other, 4) <= Margin; // rounded like the scores: 0.8 - 0.7 is a little more than 0.1 otherwise

    private static string? KpiOf(CatalogueEntry entry) => (entry as MetricEntry)?.Kpi ?? (entry as ReportEntry)?.Kpi;
}
