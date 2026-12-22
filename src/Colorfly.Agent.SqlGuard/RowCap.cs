using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>Limits the rows of the outermost query (BR-SQL-E07-03).</summary>
internal static class RowCap
{
    private const string Wrapper = "q";

    /// <returns>False when the number of rows in the statement is no plain number, so it cannot be compared.</returns>
    public static bool Apply(SelectStatement statement, int cap)
    {
        var query = statement.QueryExpression;
        while (query is QueryParenthesisExpression { OrderByClause: null, OffsetClause: null } parentheses)
        {
            query = parentheses.QueryExpression;
        }

        var main = query as QuerySpecification ?? Wrap(query);
        statement.QueryExpression = main;
        var limit = (cap + 1).ToString(CultureInfo.InvariantCulture);
        if (main.OffsetClause is { } offset) // TOP is not allowed beside OFFSET
        {
            return main.TopRowFilter is null && LowerTo(offset.FetchExpression, cap, limit, fetch => offset.FetchExpression = fetch);
        }

        main.TopRowFilter ??= new TopRowFilter();
        return LowerTo(main.TopRowFilter.Expression, cap, limit, top => main.TopRowFilter.Expression = new ParenthesisExpression { Expression = top });
    }

    private static bool LowerTo(ScalarExpression? expression, int cap, string limit, Action<IntegerLiteral> replace)
    {
        while (expression is ParenthesisExpression { Collation: null } parentheses)
        {
            expression = parentheses.Expression;
        }

        if (expression is not null and not IntegerLiteral)
        {
            return false;
        }

        if (expression is not IntegerLiteral number || !long.TryParse(number.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var rows) || rows > cap)
        {
            replace(new IntegerLiteral { Value = limit });
        }

        return true;
    }

    /// <summary>TOP cannot be put on a UNION itself, so the UNION becomes a table. Its ORDER BY moves out with it.</summary>
    private static QuerySpecification Wrap(QueryExpression query)
    {
        var wrapped = new QuerySpecification
        {
            SelectElements = { new SelectStarExpression() },
            FromClause = new FromClause
            {
                TableReferences = { new QueryDerivedTable { QueryExpression = query, Alias = new Identifier { Value = Wrapper } } },
            },
            OrderByClause = query.OrderByClause,
            OffsetClause = query.OffsetClause,
        };
        query.OrderByClause = null;
        query.OffsetClause = null;

        // ORDER BY of a UNION names its result columns, perhaps with the table of the first part, which is now out of reach.
        var columns = new Collector<ColumnReferenceExpression>();
        wrapped.OrderByClause?.Accept(columns);
        foreach (var name in columns.Found.Select(column => column.MultiPartIdentifier).OfType<MultiPartIdentifier>())
        {
            while (name.Identifiers.Count > 1)
            {
                name.Identifiers.RemoveAt(0);
            }
        }

        return wrapped;
    }
}
