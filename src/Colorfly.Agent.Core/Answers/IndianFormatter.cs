using System.Globalization;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// Writes figures and dates the way they are read in India (E08 §4.3): 1,23,456, lakh and crore, days as 05-Nov-2026. The
/// only place where code turns a figure into text. It never asks the operating system or ICU, digits are always 0-9, and
/// halves are rounded away from zero, which is also what <see cref="NarrativeChecker"/> accepts.
/// </summary>
public static class IndianFormatter
{
    private const decimal Crore = 10_000_000;
    private const decimal Lakh = 100_000;
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromMinutes(330);

    private static readonly NumberFormatInfo Format = new()
    {
        NumberGroupSizes = [3, 2],
        NumberGroupSeparator = ",",
        NumberDecimalSeparator = ".",
        NegativeSign = "-",
    };

    /// <summary>
    /// The one scale of a column (FR-ANS-010). It is chosen after rounding to what is shown (DR-0237): 99,99,999 is
    /// 1.00 Cr and not 100.00 lakh.
    /// </summary>
    /// <param name="largest">The figure furthest from zero, in rupees.</param>
    public static DisplayScale ScaleOf(decimal largest)
    {
        var size = Math.Abs(largest);
        return Round(size / Lakh, 2) >= Crore / Lakh ? DisplayScale.Cr : Round(size, 0) >= Lakh ? DisplayScale.Lakh : DisplayScale.INR;
    }

    /// <summary>For example <c>₹ 2.35 Cr</c>, in the scale that suits the figure.</summary>
    public static string Money(decimal rupees, ReplyLanguage language) => Money(rupees, ScaleOf(rupees), language);

    public static string Money(decimal rupees, DisplayScale scale, ReplyLanguage language)
    {
        var size = Math.Abs(rupees);
        var text = scale switch
        {
            DisplayScale.Cr => $"{Number(size / Crore, 2)} {WordOf(scale, language)}",
            DisplayScale.Lakh => $"{Number(size / Lakh, 2)} {WordOf(scale, language)}",
            _ => Number(size),
        };
        return (rupees < 0 && text.AsSpan().IndexOfAnyInRange('1', '9') >= 0 ? "-₹ " : "₹ ") + text;
    }

    public static string Number(decimal value, int decimals = 0)
    {
        var rounded = Round(value, decimals);
        return (rounded == 0 ? 0 : rounded).ToString("N" + decimals.ToString(CultureInfo.InvariantCulture), Format); // never "-0"
    }

    /// <param name="percent">12.5 for 12.5 %.</param>
    /// <param name="decimals">Digits behind the point.</param>
    public static string Percent(decimal percent, int decimals = 1) => Number(percent, decimals) + "%";

    /// <summary>For example <c>05-Nov-2026</c>; the months are English in every language (DR-0122).</summary>
    public static string Date(DateOnly day) => day.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture);

    /// <param name="time">In UTC.</param>
    public static string Time(DateTime time) => time.Add(IndiaOffset).ToString("dd-MMM-yyyy HH:mm", CultureInfo.InvariantCulture) + " IST";

    /// <summary>For example <c>Nov 2026</c>.</summary>
    public static string Month(DateOnly day) => day.ToString("MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>For example <c>Q1 FY 2026-27</c> for April to June.</summary>
    public static string Quarter(DateOnly day) =>
        $"Q{Number((((day.Month + 8) % 12) / 3) + 1)} {IndiaTime.FinancialYearName(day)}";

    /// <summary>How a unit stands in a header or in the interpretation line, for example <c>₹ lakh</c>.</summary>
    public static string UnitOf(string unit, DisplayScale? scale, ReplyLanguage language) => unit switch
    {
        "INR" when scale is DisplayScale.Cr or DisplayScale.Lakh => "₹ " + WordOf(scale.Value, language),
        "INR" => "₹",
        "units" when language == ReplyLanguage.Hindi => "यूनिट",
        "days" when language == ReplyLanguage.Hindi => "दिन",
        _ => unit,
    };

    private static string WordOf(DisplayScale scale, ReplyLanguage language) => (scale, language) switch
    {
        (DisplayScale.Cr, ReplyLanguage.Hindi) => "करोड़",
        (DisplayScale.Cr, _) => "Cr",
        (_, ReplyLanguage.Hindi) => "लाख",
        _ => "lakh",
    };

    private static decimal Round(decimal value, int decimals) => decimal.Round(value, decimals, MidpointRounding.AwayFromZero);
}
