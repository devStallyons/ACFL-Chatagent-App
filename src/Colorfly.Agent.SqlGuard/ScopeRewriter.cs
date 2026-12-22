using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Scope;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>
/// Puts every scoped view into a derived table that shows only the rows of the user (BR-SEC-E15-21), then reads the finished
/// text once more to make sure that no view stands outside such a table. Any doubt is an exception: no query runs.
/// </summary>
internal sealed class ScopeRewriter(IAiViews views, HierarchyScope scope)
{
    private readonly HashSet<ScopeKey> keys = [];

    private int filtered;

    public ScopedSql Rewrite(SelectStatement statement)
    {
        if (!scope.All)
        {
            var ctes = TableNames.CteReferences(statement);
            var from = new Collector<FromClause>();
            statement.Accept(from);
            foreach (var tables in from.Found.Select(clause => clause.TableReferences))
            {
                for (var i = 0; i < tables.Count; i++)
                {
                    tables[i] = Filter(tables[i], ctes);
                }
            }

            ShortenColumnNames(statement);
        }

        DateLiterals.Type(statement);
        var text = SqlTree.Write(statement);
        Verify(SqlTree.ParseOwn(text));
        return new(text, [.. keys.Order()], filtered);
    }

    private TableReference Filter(TableReference table, HashSet<NamedTableReference> ctes)
    {
        switch (table)
        {
            case JoinTableReference join:
                join.FirstTableReference = Filter(join.FirstTableReference, ctes);
                join.SecondTableReference = Filter(join.SecondTableReference, ctes);
                return join;
            case JoinParenthesisTableReference parentheses:
                parentheses.Join = Filter(parentheses.Join, ctes);
                return parentheses;
            case NamedTableReference named when !ctes.Contains(named):
                var view = ViewOf(named);
                if (view.ScopeNeutral)
                {
                    return named;
                }

                keys.Add(view.Scope[0].Key);
                filtered++;
                return new QueryDerivedTable
                {
                    QueryExpression = FilterQuery(view),
                    Alias = named.Alias ?? new Identifier { Value = named.SchemaObject.BaseIdentifier.Value, QuoteType = QuoteType.SquareBracket },
                };
            default:
                return table;
        }
    }

    /// <summary><c>SELECT * FROM ai.view WHERE column IN (SELECT [value] FROM OPENJSON(@parameter))</c></summary>
    private static QuerySpecification FilterQuery(AiView view) => (QuerySpecification)SqlTree.ParseOwn(
        $"SELECT * FROM {view.Name} WHERE {view.Scope[0].Column} IN (SELECT [value] FROM OPENJSON({ScopeParameters.NameOf(view.Scope[0].Key)}))").QueryExpression;

    private AiView ViewOf(NamedTableReference table) =>
        TableNames.ViewName(table.SchemaObject) is { } name && views.Find(name) is { } view && (view.ScopeNeutral || view.Scope.Count == 1)
            ? view
            : throw new InvalidOperationException("A table without a known row scope reached the scope rewrite.");

    /// <summary>The derived table has the name of the view but no schema, so <c>ai.view.column</c> becomes <c>view.column</c>.</summary>
    private static void ShortenColumnNames(SelectStatement statement)
    {
        var columns = new Collector<ColumnReferenceExpression>();
        var stars = new Collector<SelectStarExpression>();
        statement.Accept(columns);
        statement.Accept(stars);
        foreach (var name in columns.Found.Select(column => column.MultiPartIdentifier).Where(name => name is { Identifiers.Count: 3 }))
        {
            name.Identifiers.RemoveAt(0);
        }

        foreach (var name in stars.Found.Select(star => star.Qualifier).Where(name => name is { Identifiers.Count: 2 }))
        {
            name.Identifiers.RemoveAt(0);
        }
    }

    private void Verify(SelectStatement final)
    {
        var (open, inside) = CountViews(final);
        if (scope.All ? inside > 0 : open > 0 || inside != filtered)
        {
            throw new InvalidOperationException("The scope rewrite left a view without its filter.");
        }
    }

    /// <summary>How many scoped views of a finished statement stand outside and inside a derived table that is exactly our filter.</summary>
    internal (int Open, int Inside) CountViews(SelectStatement final)
    {
        var ctes = TableNames.CteReferences(final);
        var derived = new Collector<QueryDerivedTable>();
        final.Accept(derived);
        var insideFilter = new HashSet<NamedTableReference>(ReferenceEqualityComparer.Instance);
        foreach (var query in derived.Found.Select(table => table.QueryExpression))
        {
            if (TableNames.In(query) is [var only] && !ctes.Contains(only) && ViewOf(only) is { ScopeNeutral: false } view
                && SqlTree.Write(query) == SqlTree.Write(FilterQuery(view)))
            {
                insideFilter.Add(only);
            }
        }

        return (TableNames.In(final).Count(table => !ctes.Contains(table) && !ViewOf(table).ScopeNeutral && !insideFilter.Contains(table)), insideFilter.Count);
    }
}
