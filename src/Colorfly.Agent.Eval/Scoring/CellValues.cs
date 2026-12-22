using System.Globalization;
using System.Text;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Eval.Scoring;

/// <summary>Brings a value of the answer to the type and precision of the expected column, so that both can be compared.</summary>
internal static class CellValues
{
    private const decimal SmallestDifference = 0.000001m;

    /// <summary>Stands for a value that does not fit the type. Equal to nothing, not even to itself.</summary>
    private static readonly object Unfit = new();

    public static bool IsNumber(ColumnType type) => type is ColumnType.WholeNumber or ColumnType.DecimalNumber;

    /// <summary>Whether values of the one type can be read as the other.</summary>
    public static bool Fit(ColumnType expected, ColumnType actual) => expected switch
    {
        ColumnType.WholeNumber or ColumnType.DecimalNumber => IsNumber(actual),
        ColumnType.Text => actual is ColumnType.Text or ColumnType.Month,
        ColumnType.Month => actual is ColumnType.Month or ColumnType.Text or ColumnType.Date or ColumnType.DateTime,
        ColumnType.Date => actual is ColumnType.Date or ColumnType.DateTime or ColumnType.Text,
        ColumnType.DateTime => actual is ColumnType.DateTime,
        ColumnType.Boolean => actual is ColumnType.Boolean or ColumnType.WholeNumber,
        _ => false,
    };

    public static object? Read(object? value, ColumnType type) => value switch
    {
        null => null,
        _ when IsNumber(type) => value switch
        {
            long number => (decimal)number,
            decimal number => number,
            _ => Unfit,
        },
        string text when type is ColumnType.Text or ColumnType.Month => TextOf(text),
        string text when type == ColumnType.Date =>
            DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : Unfit,
        DateOnly date => type switch
        {
            ColumnType.Date => date,
            ColumnType.Month => MonthOf(date),
            _ => Unfit,
        },
        DateTime time => type switch
        {
            ColumnType.DateTime => new DateTime(time.Ticks - (time.Ticks % TimeSpan.TicksPerSecond)),
            ColumnType.Date => DateOnly.FromDateTime(time),
            ColumnType.Month => MonthOf(DateOnly.FromDateTime(time)),
            _ => Unfit,
        },
        bool flag when type == ColumnType.Boolean => flag,
        long number when type == ColumnType.Boolean && number is 0 or 1 => number == 1,
        _ => Unfit,
    };

    /// <param name="expected">Read with <see cref="Read"/>.</param>
    /// <param name="actual">Read with <see cref="Read"/>.</param>
    /// <param name="tolerance">Relative, for numbers.</param>
    public static bool AreEqual(object? expected, object? actual, decimal tolerance)
    {
        if (ReferenceEquals(expected, Unfit) || ReferenceEquals(actual, Unfit))
        {
            return false;
        }

        return expected is decimal e && actual is decimal a ? IsClose(e, a, tolerance) : Equals(expected, actual);
    }

    /// <summary>For sorting numbers; everything else is equal.</summary>
    public static int CompareNumbers(object? left, object? right) => (left as decimal?, right as decimal?) switch
    {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        ({ } l, { } r) => l.CompareTo(r),
    };

    private static bool IsClose(decimal expected, decimal actual, decimal tolerance)
    {
        try
        {
            return Math.Abs(actual - expected) <= Math.Max(tolerance * Math.Abs(expected), SmallestDifference);
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static string TextOf(string text) => text.Trim().Normalize(NormalizationForm.FormC).ToUpperInvariant();

    private static string MonthOf(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
}
