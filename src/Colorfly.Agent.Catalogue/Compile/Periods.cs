using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;

namespace Colorfly.Agent.Catalogue.Compile;

internal enum PeriodKind
{
    /// <summary>The period of the question.</summary>
    Current,

    /// <summary>The same days a month earlier.</summary>
    Lmtd,

    /// <summary>The same days a year earlier.</summary>
    Lymtd,

    /// <summary>The year to date a year earlier.</summary>
    Lytd,

    /// <summary>The 30 days up to the end of the period, for the average sale per day.</summary>
    Last30Days,
}

/// <summary>
/// The days each figure of a query stands for. "Today" and "month to date" end on the newest day of the own dataset of a
/// metric, and a comparison never takes more days than there is data for (BR-AGT-E05-21, DR-0235).
/// </summary>
/// <param name="range">The period of the question.</param>
/// <param name="frozen">For a follow-up that keeps its period: the days from then. They win over <paramref name="range"/>.</param>
/// <param name="today">Today in India.</param>
/// <param name="dataDates">Newest day by dataset.</param>
/// <param name="anchor">
/// The metric whose dataset gives the days that are shown for the query. Monthly figures such as targets follow it too:
/// their own date says nothing about the month of the question.
/// </param>
internal sealed class Periods(
    TimeRange range, ResolvedTimeRange? frozen, DateOnly today, IReadOnlyDictionary<string, DateOnly?> dataDates, PeriodAnchor anchor)
{
    public const int CoverDays = 30;

    /// <exception cref="TimeRangeException">The period does not go with the metric.</exception>
    public ResolvedTimeRange Of(MetricEntry metric, PeriodKind kind)
    {
        var current = frozen ?? DateResolver.Resolve(range, today, DataDate(metric));
        if (kind == PeriodKind.Current)
        {
            return current;
        }

        // Without this, 18 days of sales would be compared with 25 days.
        var end = Earlier(current.To, DataDate(metric) ?? today);
        var known = current with { To = end < current.From ? current.From : end };
        if (kind == PeriodKind.Last30Days)
        {
            return new(TimePreset.Custom, null, end.AddDays(1 - CoverDays), end);
        }

        Require(
            kind != PeriodKind.Lytd || current.From == IndiaTime.FinancialYearStart(current.From),
            "Year-to-date growth needs a period that starts on 1 April. Use the preset ytd.");
        Require(kind != PeriodKind.Lmtd || current.To < current.From.AddMonths(1), "Growth against last month needs a period of at most one month. Use the preset mtd.");
        Require(current.To < current.From.AddYears(1), "Growth against last year needs a period of at most one year.");
        return kind == PeriodKind.Lmtd ? DateResolver.SameDaysLastMonth(known) : DateResolver.SameDaysLastYear(known);
    }

    /// <summary>For a projection: days of the month that have data, and days of the month.</summary>
    /// <exception cref="TimeRangeException">The period is not the beginning of a month.</exception>
    public (int Elapsed, int InMonth) MonthOf(MetricEntry metric)
    {
        var current = Of(metric, PeriodKind.Current);
        Require(
            current.From.Day == 1 && current.To.Year == current.From.Year && current.To.Month == current.From.Month,
            "A month-end projection needs a period from the 1st of a month within that month. Use the preset mtd.");
        var end = Earlier(current.To, DataDate(metric) ?? today);
        return (Math.Max(0, end.DayNumber - current.From.DayNumber + 1), DateTime.DaysInMonth(current.From.Year, current.From.Month));
    }

    /// <summary>
    /// The period to store with the query. A snapshot has one day, not a period, so the days are what the figures really
    /// stand for.
    /// </summary>
    public ResolvedTimeRange Shown()
    {
        var current = Of(anchor.Metric, PeriodKind.Current);
        return anchor.Mode switch
        {
            TimeMode.Snapshot when DataDate(anchor.Metric) is { } day && day <= current.To => new(TimePreset.Custom, null, day, day),

            // A target is one of the whole month.
            TimeMode.MonthText => new(
                TimePreset.Custom, null, current.From.AddDays(1 - current.From.Day), current.To.AddDays(DateTime.DaysInMonth(current.To.Year, current.To.Month) - current.To.Day)),
            _ => current,
        };
    }

    /// <summary>For a snapshot: its newest day, when that is known and lies before the end of the period.</summary>
    public DateOnly? SnapshotDay(MetricEntry metric) => DataDate(metric) is { } day && day <= Of(metric, PeriodKind.Current).To ? day : null;

    /// <summary>
    /// Says when a metric has no data at all in its period, so that nobody takes the missing rows for a 0. An unknown data
    /// date says nothing, and a snapshot always shows the newest day there is.
    /// </summary>
    public NotLoaded? FindNotLoaded(MetricEntry metric, PeriodKind kind, TimeMode mode, string column)
    {
        var dataset = metric.FreshnessDataset[0];
        if (!dataDates.TryGetValue(dataset, out var date))
        {
            return null;
        }

        var days = Of(metric, kind);
        var last = mode == TimeMode.MonthText && date is { } month ? month.AddDays(DateTime.DaysInMonth(month.Year, month.Month) - month.Day) : date;
        return last is null || (mode != TimeMode.Snapshot && last < days.From) ? new(column, dataset, new(days.From, days.To)) { NewestDay = date } : null;
    }

    /// <summary>For a header, for example <c>01-Nov-2026 to 10-Nov-2026</c> (BR-ANS-E08-50).</summary>
    public static LocalText Text(ResolvedTimeRange range)
    {
        var (from, to) = (IndianFormatter.Date(range.From), IndianFormatter.Date(range.To));
        return from == to ? new() { En = to, Hi = to } : new() { En = $"{from} to {to}", Hi = $"{from} से {to}" };
    }

    /// <summary>The first dataset of a metric is the one its own figures come from.</summary>
    public DateOnly? DataDate(MetricEntry metric) =>
        dataDates.GetValueOrDefault((anchor.MonthlyDatasets.Contains(metric.FreshnessDataset[0]) ? anchor.Metric : metric).FreshnessDataset[0]);

    private static DateOnly Earlier(DateOnly a, DateOnly b) => a < b ? a : b;

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new TimeRangeException("preset", message);
        }
    }
}

/// <param name="Metric">A metric with an expression.</param>
/// <param name="Mode">How its view keeps time.</param>
/// <param name="MonthlyDatasets">Datasets with a month instead of days.</param>
internal sealed record PeriodAnchor(MetricEntry Metric, TimeMode Mode, IReadOnlySet<string> MonthlyDatasets)
{
    /// <param name="metrics">The metrics of a query.</param>
    /// <param name="content">The catalogue.</param>
    public static PeriodAnchor Of(IReadOnlyList<MetricEntry> metrics, CatalogueContent content)
    {
        // The sales of a stock cover are those of the last 30 days, whatever the period.
        var inputs = metrics.SelectMany(metric => metric.Derived is { } derived
                ? derived.Inputs.Select((input, i) => (Metric: content.Metrics[input.Metric], IsPeriod: derived.Op != DerivedOp.StockCover || i == 0))
                : [(Metric: metric, IsPeriod: true)])
            .Where(input => input.IsPeriod)
            .Select(input => (input.Metric, content.TimeDimensions[input.Metric.TimeDimension].Mode)).ToList();
        var monthly = inputs.Where(input => input.Mode == TimeMode.MonthText).Select(input => input.Metric.FreshnessDataset[0]).ToHashSet(StringComparer.Ordinal);

        // Sales need their period more than a stock needs its day: that is shown with the data dates as well.
        var first = inputs.Find(input => input.Mode == TimeMode.Range);
        first = first.Metric is null ? inputs.Find(input => input.Mode == TimeMode.Snapshot) : first;
        return first.Metric is null ? new(inputs[0].Metric, inputs[0].Mode, new HashSet<string>()) : new(first.Metric, first.Mode, monthly);
    }
}
