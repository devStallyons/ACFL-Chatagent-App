using System.Globalization;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// Compares the numbers in a text of the model with the stored result (FR-AGT-008). Numbers written as words are not
/// found; the system prompt asks for digits.
/// </summary>
public static class NarrativeChecker
{
    private const decimal MaxStatedCount = 10;

    /// <summary>
    /// The numbers of the text that no result supports, and those with commas in the wrong place, which a reader takes
    /// for another figure; empty when all are right.
    /// </summary>
    /// <param name="text">The text of the model.</param>
    /// <param name="results">All figures of the results of the run.</param>
    /// <param name="spec">A count it states, such as "top 5", needs no figure.</param>
    /// <param name="interpretation">The line built by code; its numbers may be repeated.</param>
    public static IReadOnlyList<string> FindUnsupported(string text, IReadOnlyList<ResultNumbers> results, QuerySpec spec, string interpretation)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(spec);
        var repeated = Values(interpretation);
        var stated = CountsOf(spec);
        var days = NumberTokens.DayCountsOf(text + "\n" + interpretation);
        var plain = NumberTokens.HideNames(text, results.SelectMany(numbers => numbers.NamesWithDigits));
        return [.. NumberTokens.Find(plain)
            .Where(token => token.IsMisgrouped
                || (!(token.IsPlainInteger && stated.Contains(token.Value))
                    && !(token.IsPlainInteger && token.IsDays && days.Contains(token.Value))
                    && !repeated.Contains((token.Value, token.IsPercent))
                    && !results.Any(numbers => numbers.Contains(token))))
            .Select(token => token.Text)
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// For a text without a result behind it: the numbers that look like figures of a report and that nobody has
    /// mentioned before. Without data the model can only have made them up.
    /// </summary>
    /// <param name="text">The text of the model.</param>
    /// <param name="known">What was said before: question, history and summary.</param>
    public static IReadOnlyList<string> FindInvented(string text, IEnumerable<string> known)
    {
        ArgumentNullException.ThrowIfNull(known);
        var mentioned = known.SelectMany(Values).ToHashSet();
        return [.. NumberTokens.Find(text)
            .Where(token => token.IsMisgrouped
                || ((token.IsMoney || token.IsPercent || token.IsGrouped || token.Scale > 1 || token.Unit < 1 || token.Value >= 100)
                    && !mentioned.Contains((token.Value, token.IsPercent))))
            .Select(token => token.Text)
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Whether a number that a check found has commas in the wrong place, such as ₹1,00.66 crore.</summary>
    public static bool IsMisgrouped(string number) => NumberTokens.Find(number).Any(token => token.IsMisgrouped);

    private static HashSet<(decimal Value, bool IsPercent)> Values(string text) =>
        [.. NumberTokens.Find(text).Select(token => (token.Value, token.IsPercent))];

    private static HashSet<decimal> CountsOf(QuerySpec spec)
    {
        var counts = new HashSet<decimal> { spec.Metrics.Count, spec.Dimensions.Count, spec.Filters.Count };
        counts.UnionWith(spec.Filters.Select(filter => (decimal)filter.Values.Count));
        if (spec.Limit is { } limit)
        {
            counts.Add(limit);
        }

        // Counts of a report are parameters, for example "top".
        counts.UnionWith(spec.Params.Values
            .Select(value => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0)
            .Select(number => (decimal)number));
        counts.RemoveWhere(count => count is <= 0 or > MaxStatedCount);
        if (spec.TimeRange?.N is { } days)
        {
            counts.Add(days); // "in the last 30 days"; the line shows dates instead
        }

        return counts;
    }
}
