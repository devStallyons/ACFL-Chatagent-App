using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>Finds what each table name of a statement stands for.</summary>
internal static class TableNames
{
    /// <summary>
    /// The names without schema that mean a common table expression. Such a name counts only after its declaration or in it:
    /// before that the server would take the view with that name from the default schema of the login. Names must be written
    /// exactly as declared, because only the server knows its collation.
    /// </summary>
    public static HashSet<NamedTableReference> CteReferences(SelectStatement statement)
    {
        var found = new HashSet<NamedTableReference>(ReferenceEqualityComparer.Instance);
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cte in statement.WithCtesAndXmlNamespaces?.CommonTableExpressions ?? [])
        {
            declared.Add(cte.ExpressionName.Value);
            Collect(cte.QueryExpression);
        }

        Collect(statement.QueryExpression);
        return found;

        void Collect(QueryExpression query) => found.UnionWith(
            In(query).Where(table => table.SchemaObject is { Identifiers.Count: 1 } name && declared.Contains(name.BaseIdentifier.Value)));
    }

    public static IReadOnlyList<NamedTableReference> In(TSqlFragment fragment)
    {
        var visitor = new Collector<NamedTableReference>();
        fragment.Accept(visitor);
        return visitor.Found;
    }

    /// <summary>The name of a view as the catalogue writes it, or null when the name has no schema or another number of parts.</summary>
    public static string? ViewName(SchemaObjectName name) => name is { Identifiers.Count: 2, SchemaIdentifier: { } schema }
        ? $"{schema.Value}.{name.BaseIdentifier.Value}"
        : null;
}

/// <summary>Collects all nodes of one type, in the order of the text.</summary>
internal sealed class Collector<T> : TSqlFragmentVisitor
    where T : TSqlFragment
{
    public List<T> Found { get; } = [];

    public override void Visit(TSqlFragment fragment)
    {
        if (fragment is T node)
        {
            Found.Add(node);
        }
    }
}
