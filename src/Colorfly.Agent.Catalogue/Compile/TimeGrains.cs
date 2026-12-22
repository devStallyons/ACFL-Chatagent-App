using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Compile;

/// <summary>Days put together to weeks, months and so on. Every value is the first day.</summary>
internal static class TimeGrains
{
    /// <summary>Name of the column, for example <c>month</c>; null without a grain.</summary>
    public static string? ColumnOf(TimeGrain grain) => grain switch
    {
        TimeGrain.None => null,
        TimeGrain.Day => "day",
        TimeGrain.Week => "week",
        TimeGrain.Month => "month",
        TimeGrain.Quarter => "quarter",
        TimeGrain.FinancialYear => "fy",
        _ => throw new ArgumentOutOfRangeException(nameof(grain), grain, null),
    };

    public static LocalText LabelOf(TimeGrain grain) => grain switch
    {
        TimeGrain.Day => new() { En = "Day", Hi = "दिन" },
        TimeGrain.Week => new() { En = "Week from", Hi = "सप्ताह (से)" },
        TimeGrain.Month => new() { En = "Month", Hi = "महीना" },
        TimeGrain.Quarter => new() { En = "Quarter from", Hi = "तिमाही (से)" },
        _ => new() { En = "Financial year from", Hi = "वित्त वर्ष (से)" },
    };

    /// <summary>Not <c>DATEPART(weekday)</c>, which depends on the session. 1 January 1900 was a Monday.</summary>
    public static string Sql(TimeGrain grain, string column) => grain switch
    {
        TimeGrain.Day => $"CAST({column} AS date)",
        TimeGrain.Week => $"DATEADD(day, -(DATEDIFF(day, '19000101', {column}) % 7), CAST({column} AS date))",
        TimeGrain.Month => $"DATEFROMPARTS(YEAR({column}), MONTH({column}), 1)",
        TimeGrain.Quarter =>
            $"DATEADD(month, 3, DATEFROMPARTS(YEAR({Shifted(column)}), (MONTH({Shifted(column)}) - 1) / 3 * 3 + 1, 1))",
        TimeGrain.FinancialYear => $"DATEADD(month, 3, DATEFROMPARTS(YEAR({Shifted(column)}), 1, 1))",
        _ => throw new ArgumentOutOfRangeException(nameof(grain), grain, null),
    };

    /// <summary>April becomes January, so that the calendar year is the financial year.</summary>
    private static string Shifted(string column) => $"DATEADD(month, -3, {column})";
}
