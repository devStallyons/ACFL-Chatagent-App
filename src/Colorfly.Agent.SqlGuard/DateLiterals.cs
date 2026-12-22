using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>
/// Turns a day that model SQL writes as text, such as <c>'2026-11-01'</c>, into <c>CAST('2026-11-01' AS DATE)</c> wherever it
/// is compared. In client databases the date columns of the dumps are often text in several formats; compared with text,
/// <c>'9/30/2026 12:00:00 AM' &gt;= '2026-11-01'</c> holds and the rows of the wrong days are counted. Compared with a date,
/// SQL Server converts the column, as it does for the typed parameters of the catalogue queries.
/// </summary>
internal static partial class DateLiterals
{
    /// <returns>How many days were typed.</returns>
    public static int Type(TSqlFragment statement)
    {
        var typed = 0;
        var comparisons = new Collector<BooleanComparisonExpression>();
        var ranges = new Collector<BooleanTernaryExpression>();
        var lists = new Collector<InPredicate>();
        statement.Accept(comparisons);
        statement.Accept(ranges);
        statement.Accept(lists);
        foreach (var comparison in comparisons.Found)
        {
            comparison.FirstExpression = Typed(comparison.FirstExpression, ref typed);
            comparison.SecondExpression = Typed(comparison.SecondExpression, ref typed);
        }

        foreach (var range in ranges.Found)
        {
            range.FirstExpression = Typed(range.FirstExpression, ref typed);
            range.SecondExpression = Typed(range.SecondExpression, ref typed);
            range.ThirdExpression = Typed(range.ThirdExpression, ref typed);
        }

        foreach (var values in lists.Found.Select(list => list.Values))
        {
            for (var i = 0; i < values.Count; i++)
            {
                values[i] = Typed(values[i], ref typed);
            }
        }

        return typed;
    }

    private static ScalarExpression Typed(ScalarExpression expression, ref int typed)
    {
        if (expression is not StringLiteral { Value: { } text } literal || !Day().IsMatch(text)
            || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return expression;
        }

        typed++;
        return new CastCall
        {
            DataType = new SqlDataTypeReference { SqlDataTypeOption = SqlDataTypeOption.Date },
            Parameter = new StringLiteral { Value = text, IsNational = literal.IsNational },
        };
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Day();
}
