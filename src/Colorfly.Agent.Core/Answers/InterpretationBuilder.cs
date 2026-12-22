using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Answers;

/// <summary>Builds the line that says how the question was understood, from the stored query only (FR-AGT-012). A pure function.</summary>
public static class InterpretationBuilder
{
    private const int MaxLength = 700;
    private const int MaxSqlPurpose = 80;
    private const int MaxFilterValues = 3;

    /// <param name="answer">The query, its result and its labels.</param>
    /// <param name="caller">For the scope of the user.</param>
    /// <param name="today">Today in India, for the age of the data.</param>
    /// <param name="staleAfterDays">Older data gives a warning (BR-AGT-E05-20).</param>
    /// <param name="words">Templates of the language of the answer.</param>
    /// <param name="language">Language of the answer, for the units.</param>
    public static InterpretationPart Build(
        DataAnswer answer, TenantUserContext caller, DateOnly today, int staleAfterDays, TextTemplates words, ReplyLanguage language)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(words);
        var (spec, labels) = (answer.Spec, answer.Labels);
        var stale = StaleWarningOf(answer.DataAsOf, today, staleAfterDays);

        // A long list of filters is shortened first; everything else has a limited length.
        var shownFilters = labels.Filters.Count;
        string text;
        while ((text = Write(answer, shownFilters, today, staleAfterDays, words, language)).Length > MaxLength && shownFilters > 0)
        {
            shownFilters--;
        }

        return new(
            SafeText.Cut(text, MaxLength),
            spec.Tier,
            TierLabelOf(spec.Tier),
            new(
                spec.Kind,
                spec.Kind switch { SpecKind.Report => spec.ReportId, SpecKind.Metric => string.Join('+', spec.Metrics), _ => null },
                TitleOf(answer, words),
                labels.Measures,
                labels.Grouping,
                [.. labels.Filters.Select(ToWire).OfType<SpecFilter>()],
                answer.Patched?.Changes ?? []),
            answer.ShownPeriod is { } period ? new(period.From, period.To) : null,
            spec.CatalogueVersion,
            answer.Kpi,
            answer.Scope ?? new(caller.Role, caller.UserId, words.Get("scope_unresolved")),
            answer.Units,
            answer.DataAsOf,
            stale);
    }

    /// <summary>The label on the wire is English in every language; the line itself has the translated one.</summary>
    private static string TierLabelOf(int tier) => tier switch
    {
        1 => "Report",
        2 => "Defined metric",
        _ => "Generated, not verified",
    };

    private static string Write(DataAnswer answer, int shownFilters, DateOnly today, int staleAfterDays, TextTemplates words, ReplyLanguage language)
    {
        var (spec, labels) = (answer.Spec, answer.Labels);
        var head = new List<string> { TitleOf(answer, words) };
        if (labels.Filters.Count > 0)
        {
            var filters = labels.Filters.Take(shownFilters).Select(FilterText).ToList();
            if (shownFilters < labels.Filters.Count)
            {
                filters.Add(words.Fill("more", ("count", IndianFormatter.Number(labels.Filters.Count - shownFilters))));
            }

            head.Add(words.Fill("filters", ("filters", string.Join(", ", filters))));
        }

        if (answer.ShownPeriod is { } period)
        {
            head.Add(words.Fill("period", ("from", IndianFormatter.Date(period.From)), ("to", IndianFormatter.Date(period.To))));
        }

        if (answer.ComparedWith.Count > 0)
        {
            head.Add(words.Fill("compared", ("periods", string.Join(words.Get("and"), answer.ComparedWith.Select(days => RangeText(days, words))))));
        }

        if (labels.Grouping.Count > 0)
        {
            head.Add(words.Fill("grouping", ("dims", string.Join(", ", labels.Grouping))));
        }

        var segments = new List<string> { string.Join(' ', head) };
        if (answer.Kpi is { Reason: KpiReason.RoleDefault } kpi)
        {
            // "Top 10 dealers" does not have to contain a word for sales.
            segments.Add(words.Fill(spec is { Kind: SpecKind.Metric, Limit: not null } ? "kpi_ranking" : "kpi", ("kpi", kpi.Label)));
        }

        if (spec.TimeRange is { Preset: TimePreset.YearToDate })
        {
            segments.Add(words.Get("year_basis"));
        }

        segments.Add(words.Fill("scope", ("scope", ScopeText(answer.Scope, words))));
        if (answer.Units.Count > 0)
        {
            var units = answer.Units.Select(unit => IndianFormatter.UnitOf(unit.Unit, unit.DisplayScale, language)).Distinct(StringComparer.Ordinal);
            segments.Add(words.Fill("unit", ("unit", string.Join(words.Get("and"), units))));
        }

        if (answer.DatesUnreadable)
        {
            segments.Add(words.Get("data_unreadable"));
        }
        else if (answer.DataAsOf.Count > 0)
        {
            segments.Add(words.Fill("data", ("datasets", string.Join("; ", answer.DataAsOf.Select(d => DatasetText(d, answer.OwnPeriods, words))))));
            segments.AddRange(answer.DataAsOf
                .Where(d => d.AsOf is { } asOf && Age(asOf, today) > staleAfterDays)
                .Select(d => words.Fill("stale", ("dataset", NameOf(d.Dataset, words)), ("days", IndianFormatter.Number(Age(d.AsOf!.Value, today))))));
        }

        segments.Add(words.Get(spec.Tier switch { 1 => "tier1", 2 => "tier2", _ => "tier3" }));
        return string.Join(" · ", segments);
    }

    /// <summary>In the language of the line. The node in the event is always English.</summary>
    private static string ScopeText(ScopeLabel? scope, TextTemplates words) => scope?.Role switch
    {
        null => words.Get("scope_unresolved"),
        "ADMIN" => words.Get("scope_all"),
        "DEALER" => words.Fill("scope_dealer", ("user", scope.UserCode)),
        var role => words.Fill("scope_area", ("role", role), ("user", scope.UserCode)),
    };

    private static string DatasetText(DatasetDate data, IReadOnlyDictionary<string, DateRange> ownPeriods, TextTemplates words)
    {
        var name = NameOf(data.Dataset, words);
        if (data.AsOf is not { } asOf)
        {
            return words.Fill("dataset_unknown", ("dataset", name));
        }

        return ownPeriods.TryGetValue(data.Dataset, out var days)
            ? words.Fill("dataset_own_period", ("dataset", name), ("date", IndianFormatter.Date(asOf)), ("period", RangeText(days, words)))
            : words.Fill("dataset", ("dataset", name), ("date", IndianFormatter.Date(asOf)));
    }

    private static string RangeText(DateRange days, TextTemplates words) =>
        days.From == days.To ? IndianFormatter.Date(days.From) : words.Fill("range", ("from", IndianFormatter.Date(days.From)), ("to", IndianFormatter.Date(days.To)));

    /// <summary>The English line has the id of the dataset (AC-E05-37); Hindi readers get its name.</summary>
    private static string NameOf(string dataset, TextTemplates words) =>
        words.Has(NoticeTexts.DatasetPrefix + dataset) ? words.Get(NoticeTexts.DatasetPrefix + dataset) : dataset;

    internal static string TitleOf(DataAnswer answer, TextTemplates words)
    {
        var title = answer.Labels.Title.Trim();
        return answer.Spec.Kind == SpecKind.Sql
            ? words.Fill("generated", ("purpose", SafeText.Cut(title, MaxSqlPurpose)))
            : title;
    }

    private static StaleWarning? StaleWarningOf(IReadOnlyList<DatasetDate> datasets, DateOnly today, int staleAfterDays)
    {
        // A dataset without a date counts as stale: its age is unknown.
        var stale = datasets.Where(d => d.AsOf is not { } asOf || Age(asOf, today) > staleAfterDays).ToList();
        return stale.Count == 0
            ? null
            : new([.. stale.Select(d => d.Dataset)], stale.Max(d => d.AsOf is { } asOf ? Age(asOf, today) : 0));
    }

    private static int Age(DateOnly asOf, DateOnly today) => Math.Max(0, today.DayNumber - asOf.DayNumber);

    /// <summary>One filter as the line and "how was this calculated?" write it, for example <c>Branch = Mumbai</c>.</summary>
    public static string FilterText(FilterLabel filter)
    {
        var values = filter.Values.Count <= MaxFilterValues
            ? string.Join(", ", filter.Values)
            : $"{string.Join(", ", filter.Values.Take(MaxFilterValues))} +{IndianFormatter.Number(filter.Values.Count - MaxFilterValues)}";
        return filter.Op switch
        {
            QueryOperator.Equal or QueryOperator.In => $"{filter.Label} = {values}",
            QueryOperator.NotEqual or QueryOperator.NotIn => $"{filter.Label} ≠ {values}",
            QueryOperator.AtLeast => $"{filter.Label} ≥ {values}",
            QueryOperator.AtMost => $"{filter.Label} ≤ {values}",
            QueryOperator.Between => $"{filter.Label} = {string.Join(" – ", filter.Values)}",
            _ => $"{filter.Label} ~ {values}",
        };
    }

    /// <summary>Null for the comparisons the event does not know; the line has them all.</summary>
    private static SpecFilter? ToWire(FilterLabel filter)
    {
        FilterOperator? op = filter.Op switch
        {
            QueryOperator.Equal => FilterOperator.Equal,
            QueryOperator.In => FilterOperator.In,
            QueryOperator.Between => FilterOperator.Between,
            QueryOperator.AtLeast => FilterOperator.AtLeast,
            QueryOperator.AtMost => FilterOperator.AtMost,
            _ => null,
        };
        return op is { } known ? new(filter.Field, filter.Label, known, [.. filter.Values]) : null;
    }
}
