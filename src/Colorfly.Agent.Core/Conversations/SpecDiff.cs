using System.Globalization;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>
/// The differences between two versions of a query as text for the interpretation line (BR-CONV-E04-12), for example
/// <c>period: Nov 2026 → Oct 2026</c>, <c>filter: null → city = Pune</c>. Null stands for "was not there" or "is gone".
/// </summary>
internal static class SpecDiff
{
    public static IReadOnlyList<SpecChange> Between(QuerySpec before, QuerySpec after)
    {
        var changes = new List<SpecChange>();
        Compare("period", TextOf(before.TimeRange), TextOf(after.TimeRange));
        ComparePairs("filter", [.. before.Filters.Select(f => (f.Dimension, TextOf(f)))], [.. after.Filters.Select(f => (f.Dimension, TextOf(f)))]);
        ComparePairs("parameter", TextsOf(before.Params), TextsOf(after.Params));
        Compare("metrics", TextOf(before.Metrics), TextOf(after.Metrics));
        Compare("dimensions", TextOf(before.Dimensions), TextOf(after.Dimensions));
        Compare("timeGrain", TextOf(before.TimeGrain), TextOf(after.TimeGrain));
        Compare("sort", TextOf(before.Sort), TextOf(after.Sort));
        Compare("limit", before.Limit?.ToString(CultureInfo.InvariantCulture), after.Limit?.ToString(CultureInfo.InvariantCulture));
        return changes;

        void Compare(string what, string? from, string? to)
        {
            if (from != to)
            {
                changes.Add(new(what, from, to));
            }
        }

        // What has the same name on both sides is one change, not a removal and an addition.
        void ComparePairs(string what, List<(string Name, string Text)> old, List<(string Name, string Text)> now)
        {
            var same = old.Select(o => o.Text).Intersect(now.Select(n => n.Text), StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            var added = now.Where(n => !same.Contains(n.Text)).ToList();
            foreach (var removed in old.Where(o => !same.Contains(o.Text)))
            {
                var index = added.FindIndex(a => a.Name == removed.Name);
                changes.Add(new(what, removed.Text, index < 0 ? null : added[index].Text));
                if (index >= 0)
                {
                    added.RemoveAt(index);
                }
            }

            changes.AddRange(added.Select(a => new SpecChange(what, null, a.Text)));
        }
    }

    private static string? TextOf(ResolvedTimeRange? range)
    {
        if (range is null)
        {
            return null;
        }

        var (from, to) = (range.From, range.To);
        if (from.Day == 1 && to == from.AddMonths(1).AddDays(-1))
        {
            return from.ToString("MMM yyyy", CultureInfo.InvariantCulture);
        }

        var first = from.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture);
        return from == to ? first : $"{first} to {to.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)}";
    }

    private static string TextOf(QueryFilter filter) => filter.Dimension + " " + filter.Op switch
    {
        QueryOperator.Equal => "= " + filter.Values[0],
        QueryOperator.NotEqual => "is not " + filter.Values[0],
        QueryOperator.In => "in " + string.Join(", ", filter.Values),
        QueryOperator.NotIn => "not in " + string.Join(", ", filter.Values),
        QueryOperator.AtLeast => "≥ " + filter.Values[0],
        QueryOperator.AtMost => "≤ " + filter.Values[0],
        QueryOperator.Between => "between " + string.Join(" and ", filter.Values),
        _ => "contains " + filter.Values[0],
    };

    private static List<(string Name, string Text)> TextsOf(IReadOnlyDictionary<string, string> parameters) =>
        [.. parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, $"{p.Key} = {p.Value}"))];

    private static string? TextOf(IReadOnlyList<string> ids) => ids.Count == 0 ? null : string.Join(", ", ids);

    private static string? TextOf(TimeGrain grain) => grain switch
    {
        TimeGrain.None => null,
        TimeGrain.Day => "day",
        TimeGrain.Week => "week",
        TimeGrain.Month => "month",
        TimeGrain.Quarter => "quarter",
        _ => "financial year",
    };

    private static string? TextOf(IReadOnlyList<QuerySort> sort) =>
        sort.Count == 0 ? null : string.Join(", ", sort.Select(s => s.Field + (s.Direction == SortDirection.Ascending ? " ascending" : " descending")));
}
