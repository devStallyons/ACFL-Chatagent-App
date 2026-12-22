using System.Globalization;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Exports;

/// <summary>
/// A cell of a docx or pdf table as text (BR-EXP-E09-22): figures pre-formatted with <see cref="IndianFormatter"/> in the
/// one scale of their column, whose header names the unit.
/// </summary>
public static class DocumentCells
{
    /// <summary>An empty cell without words for it (BR-ANS-E08-33).</summary>
    public const string Empty = " - ";

    /// <param name="value">A value of <see cref="ExportDocument.Rows"/>.</param>
    /// <param name="column">Its column.</param>
    public static string TextOf(object? value, ExportColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return value switch
        {
            null => Empty,
            string text => text,
            bool flag => flag ? "Yes" : "No",
            DateOnly month when column.Format == ColumnFormat.Month => IndianFormatter.Month(month),
            DateOnly day => IndianFormatter.Date(day),
            DateTime time => time.ToString("dd-MMM-yyyy HH:mm", CultureInfo.InvariantCulture),
            long or decimal => NumberOf(Convert.ToDecimal(value, CultureInfo.InvariantCulture), column),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };
    }

    /// <summary>True for figures, which stand on the right.</summary>
    public static bool IsFigure(object? value) => value is long or decimal;

    private static string NumberOf(decimal number, ExportColumn column) => column.Format switch
    {
        ColumnFormat.Percent => IndianFormatter.Percent(number),
        ColumnFormat.CurrencyInr => IndianFormatter.Number(number / column.Divisor, 2),
        _ => IndianFormatter.Number(number / column.Divisor, column.Decimals),
    };
}
