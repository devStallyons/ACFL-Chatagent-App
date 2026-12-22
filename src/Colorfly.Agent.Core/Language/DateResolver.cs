using System.Globalization;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Core.Language;

/// <summary>Today in India, which is what every relative date means (BR-AGT-004).</summary>
public static class IndiaTime
{
    // India has one zone without daylight saving time, so no time zone database is needed.
    private static readonly TimeSpan Offset = new(5, 30, 0);

    public static DateOnly DateOf(DateTimeOffset time) => DateOnly.FromDateTime(time.ToOffset(Offset).DateTime);

    /// <summary>Midnight in India at which the day begins.</summary>
    public static DateTimeOffset StartOf(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), Offset);

    /// <summary>First day of the financial year, 1 April.</summary>
    public static DateOnly FinancialYearStart(DateOnly day) => new(day.Month >= 4 ? day.Year : day.Year - 1, 4, 1);

    /// <summary>For example <c>FY 2026-27</c>.</summary>
    public static string FinancialYearName(DateOnly day)
    {
        var year = FinancialYearStart(day).Year;
        return string.Create(CultureInfo.InvariantCulture, $"FY {year}-{(year + 1) % 100:00}");
    }
}

/// <summary>The period cannot be resolved. In a tool it is the error <c>INVALID_TIME_RANGE</c>.</summary>
/// <param name="field">Field of the time range: <c>n</c>, <c>from</c>, <c>to</c> or <c>preset</c>.</param>
/// <param name="message">Plain English for the model.</param>
public sealed class TimeRangeException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>Turns a period as the model states it into days (BR-AGT-E05-10). Pure functions.</summary>
public static class DateResolver
{
    /// <param name="range">The period.</param>
    /// <param name="today">Today in India.</param>
    /// <param name="dataDate">
    /// Latest day the dataset has data for. "Today", "month to date" and "year to date" then end on that day (BR-AGT-E05-21); every other
    /// period is unchanged, and so are explicit dates. Null when it is not known.
    /// </param>
    /// <exception cref="TimeRangeException">A field is missing, not allowed or out of range.</exception>
    public static ResolvedTimeRange Resolve(TimeRange range, DateOnly today, DateOnly? dataDate = null)
    {
        ArgumentNullException.ThrowIfNull(range);
        CheckFields(range);
        var dataDay = dataDate is { } day && day < today ? day : today;
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7)); // Monday
        var quarterStart = new DateOnly(today.Year, today.Month - ((today.Month - 1) % 3), 1); // the same for both calendars
        var yearStart = IndiaTime.FinancialYearStart(today);

        var (from, to) = range.Preset switch
        {
            TimePreset.Today => (dataDay, dataDay),
            TimePreset.Yesterday => (today.AddDays(-1), today.AddDays(-1)),
            TimePreset.ThisWeek => (weekStart, today),
            TimePreset.LastWeek => (weekStart.AddDays(-7), weekStart.AddDays(-1)),
            TimePreset.ThisMonth => (monthStart, today),
            TimePreset.LastMonth => (monthStart.AddMonths(-1), monthStart.AddDays(-1)),
            TimePreset.ThisQuarter => (quarterStart, today),
            TimePreset.LastQuarter => (quarterStart.AddMonths(-3), quarterStart.AddDays(-1)),
            TimePreset.ThisFinancialYear => (yearStart, today),
            TimePreset.LastFinancialYear => (yearStart.AddYears(-1), yearStart.AddDays(-1)),
            TimePreset.YearToDate => (IndiaTime.FinancialYearStart(dataDay), dataDay),
            TimePreset.MonthToDate => (new DateOnly(dataDay.Year, dataDay.Month, 1), dataDay),
            TimePreset.LastNDays => (today.AddDays(1 - range.N!.Value), today),
            TimePreset.Custom => (range.From!.Value, range.To!.Value),
            _ => throw new TimeRangeException("preset", "The preset is not known."),
        };
        return new(range.Preset, range.N, from, to);
    }

    /// <summary>First day after the period, for half-open conditions in SQL.</summary>
    public static DateOnly EndExclusive(ResolvedTimeRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        return range.To.AddDays(1);
    }

    /// <summary>
    /// The same day numbers of the month before (LMTD); a shorter month ends on its last day (DR-0235). A whole month is
    /// compared with the whole month before: November with all 31 days of October, not with 1 to 30 October.
    /// </summary>
    public static ResolvedTimeRange SameDaysLastMonth(ResolvedTimeRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        var from = range.From.AddMonths(-1);
        var wholeMonth = range.From.Day == 1 && range.To == range.From.AddMonths(1).AddDays(-1);
        return new(TimePreset.Custom, null, from, wholeMonth ? range.From.AddDays(-1) : range.To.AddMonths(-1));
    }

    /// <summary>The same days one year earlier (LYMTD).</summary>
    public static ResolvedTimeRange SameDaysLastYear(ResolvedTimeRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        return new(TimePreset.Custom, null, range.From.AddYears(-1), range.To.AddYears(-1));
    }

    private static void CheckFields(TimeRange range)
    {
        var custom = range.Preset == TimePreset.Custom;
        if (range.Preset == TimePreset.LastNDays ? range.N is not (>= 1 and <= 366) : range.N is not null)
        {
            throw new TimeRangeException("n", "n must be between 1 and 366 for last_n_days, and must be left out for every other preset.");
        }

        if (custom != range.From is not null)
        {
            throw new TimeRangeException("from", "from is needed for custom, and must be left out for every other preset.");
        }

        if (custom != range.To is not null)
        {
            throw new TimeRangeException("to", "to is needed for custom, and must be left out for every other preset.");
        }

        if (custom && range.From > range.To)
        {
            throw new TimeRangeException("to", "to must not be before from.");
        }

        // Keeps every later calculation with these dates inside the calendar.
        if (custom && (range.From!.Value.Year < 2000 || range.To!.Value.Year > 2100))
        {
            throw new TimeRangeException("from", "The dates must be between 2000 and 2100.");
        }
    }
}
