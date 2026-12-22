using System.Globalization;
using Colorfly.Agent.Core.Language;

namespace Colorfly.Agent.Core.Cost;

/// <summary>A calendar month in India, which is what a budget counts for (BR-AUD-E13-14).</summary>
/// <param name="FirstDay">The first of the month.</param>
public readonly record struct BillingMonth(DateOnly FirstDay)
{
    private const string Format = "yyyy-MM";

    public DateOnly NextMonth => FirstDay.AddMonths(1);

    public static BillingMonth Of(DateTimeOffset time)
    {
        var day = IndiaTime.DateOf(time);
        return new(new DateOnly(day.Year, day.Month, 1));
    }

    /// <param name="text">For example <c>2026-12</c>.</param>
    /// <param name="month">The month, when the text is one.</param>
    public static bool TryParse(string? text, out BillingMonth month)
    {
        var valid = DateOnly.TryParseExact(text, Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.Year is >= 2000 and <= 2100;
        month = new(day);
        return valid;
    }

    public override string ToString() => FirstDay.ToString(Format, CultureInfo.InvariantCulture);
}
