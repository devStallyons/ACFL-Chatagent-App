using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>
/// Checks every node of one SELECT against the allow-list and the deny rules of E07 §5.1 and collects all violations. Some
/// syntax is a plain property and no node of its own; those properties are checked here by hand.
/// </summary>
internal sealed partial class PolicyVisitor(
    GuardPolicy policy, GuardProfile profile, IReadOnlyCollection<string> parameters, IReadOnlySet<NamedTableReference> cteReferences,
    Core.Queries.IAiViews views)
    : TSqlFragmentVisitor
{
    private const int MaxViolations = 20;

    private const int MaxBinaryBytes = 64;

    private readonly List<GuardViolation> violations = [];

    private readonly HashSet<string> viewNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>First and last tokens of the queries around the current node.</summary>
    private readonly Stack<(int First, int Last)> openQueries = new();

    /// <summary>The first argument of the last date function, for example <c>day</c>: a word that is no column.</summary>
    private TSqlFragment? datePart;

    /// <summary>Up to this token the text belongs to a node that is already rejected, so "unsupported" parts of it say nothing new.</summary>
    private int rejectedUntil = -1;

    private int nodes;

    private int depth;

    private int joins;

    private int longestList;

    private int ctes;

    public IReadOnlyList<GuardViolation> Violations => violations;

    public IReadOnlyCollection<string> ViewNames => viewNames;

    public GuardMetrics Metrics => new(nodes, depth, joins, longestList, ctes);

    public override void Visit(TSqlFragment fragment)
    {
        nodes++;
        if (AllowedSyntax.ReasonFor(fragment) is { } reason && !IsAllowedForCompiler(fragment))
        {
            Reject(reason, fragment);
            rejectedUntil = Math.Max(rejectedUntil, fragment.LastTokenIndex);
        }
        else if (fragment is SchemaObjectFunctionTableReference or GlobalFunctionTableReference)
        {
            RejectTableFunction(fragment);
            rejectedUntil = Math.Max(rejectedUntil, fragment.LastTokenIndex);
        }
        else if (!AllowedSyntax.Nodes.Contains(fragment.GetType()) && !IsAllowedForCompiler(fragment) && fragment != datePart)
        {
            Unsupported(fragment.GetType().Name, fragment);
            rejectedUntil = Math.Max(rejectedUntil, fragment.LastTokenIndex);
        }

        if (fragment is AdHocTableReference { Object.SchemaObjectName: { Identifiers.Count: > 2 } remote })
        {
            Reject(SqlRules.MultipartName, remote);
        }

        CheckProperties(fragment);
    }

    /// <summary>Checks that need the whole statement. Call it after the visit.</summary>
    public void Finish(SelectStatement statement)
    {
        CheckCtes(statement);
        Limit("nodes", nodes, policy.Limits.Nodes, statement);
        Limit("depth", depth, policy.Limits.Depth, statement);
        Limit("joins", joins, policy.Limits.Joins, statement);
        Limit("inList", longestList, policy.Limits.ListItems, statement);
        Limit("ctes", ctes, policy.Limits.CommonTableExpressions, statement);
    }

    private void CheckProperties(TSqlFragment fragment)
    {
        switch (fragment)
        {
            case SelectStatement select:
                CheckStatement(select);
                break;
            case WithCtesAndXmlNamespaces with:
                ctes += with.CommonTableExpressions.Count;
                UnsupportedIf(with.XmlNamespaces is not null || with.ChangeTrackingContext is not null, "XmlNamespaces", with);
                break;
            case CommonTableExpression cte:
                UnsupportedIf(cte.WithCtesAndXmlNamespaces is not null, "NestedCommonTableExpression", cte);
                break;
            case QueryDerivedTable derived:
                UnsupportedIf(derived.ForPath, "ForPath", derived);
                break;
            case QueryExpression query:
                EnterQuery(query);
                break;
            case NamedTableReference table:
                CheckTable(table);
                break;
            case FromClause from:
                joins += Math.Max(0, from.TableReferences.Count - 1);
                break;
            case QualifiedJoin join:
                joins++;
                Check(join.JoinHint == JoinHint.None && join.JoinHintColumnsCount is null, SqlRules.TableHint, join);
                break;
            case UnqualifiedJoin join:
                joins++;
                UnsupportedIf(join.UnqualifiedJoinType != UnqualifiedJoinType.CrossJoin && join.SecondTableReference is not QueryDerivedTable, "ApplyWithoutDerivedTable", join);
                break;
            case InPredicate list:
                longestList = Math.Max(longestList, list.Values.Count);
                break;
            case TopRowFilter top:
                Check(!top.Percent && !top.WithTies && !top.WithApproximate, SqlRules.TopPercentOrTies, top);
                break;
            case OffsetClause offset:
                UnsupportedIf(offset.WithApproximate, "Approximate", offset);
                break;
            case GroupByClause group:
                UnsupportedIf(group.All, "GroupByAll", group);
                break;
            case ExpressionGroupingSpecification group:
                UnsupportedIf(group.DistributedAggregation, "DistributedAggregation", group);
                break;
            case OrderByClause order:
                UnsupportedIf(order.All, "OrderByAll", order);
                break;
            default:
                CheckExpression(fragment);
                break;
        }
    }

    private void CheckStatement(SelectStatement select)
    {
        if (select.Into is { } into)
        {
            Reject(SqlRules.SelectInto, into);
            if (IsTemporary(into.BaseIdentifier))
            {
                Reject(SqlRules.TempOrTableVariable, into);
            }
            else
            {
                Check("ai".Equals(into.SchemaIdentifier?.Value, StringComparison.OrdinalIgnoreCase), SqlRules.SchemaNotAllowed, into);
            }
        }

        UnsupportedIf(select.On is not null, "On", select);
        UnsupportedIf(select.ComputeClauses.Count > 0, "ComputeClause", select);
    }

    private void EnterQuery(QueryExpression query)
    {
        // Parentheses and the parts of a UNION are no deeper level.
        if (query is QuerySpecification)
        {
            while (openQueries.TryPeek(out var outer) && (query.FirstTokenIndex > outer.Last || query.LastTokenIndex < outer.First))
            {
                openQueries.Pop();
            }

            openQueries.Push((query.FirstTokenIndex, query.LastTokenIndex));
            depth = Math.Max(depth, openQueries.Count - 1);
        }
    }

    private void CheckCtes(SelectStatement statement)
    {
        foreach (var name in statement.WithCtesAndXmlNamespaces?.CommonTableExpressions.Select(cte => cte.ExpressionName) ?? [])
        {
            Check(views.Find($"ai.{name.Value.Trim()}") is null, SqlRules.CteNameIsView, name);
            Check(!IsTemporary(name), SqlRules.TempOrTableVariable, name);
        }
    }

    /// <summary>The compiler may use the parameters it declared, and the codes of a JSON parameter as a list (BR-SEC-E15-20).</summary>
    private bool IsAllowedForCompiler(TSqlFragment fragment) => profile == GuardProfile.Compiled && fragment switch
    {
        VariableReference variable => parameters.Contains(variable.Name),
        OpenJsonTableReference { Variable: VariableReference variable, RowPattern: null, SchemaDeclarationItems.Count: 0, ForPath: false }
            => parameters.Contains(variable.Name),
        _ => false,
    };

    private void Limit(string metric, int value, int limit, SelectStatement statement) =>
        Check(value <= limit, SqlRules.TooComplex(metric), statement);

    private void Check(bool condition, string rule, TSqlFragment node)
    {
        if (!condition)
        {
            Reject(rule, node);
        }
    }

    private void UnsupportedIf(bool condition, string what, TSqlFragment node)
    {
        if (condition)
        {
            Unsupported(what, node);
        }
    }

    private void Unsupported(string what, TSqlFragment node)
    {
        if (node.FirstTokenIndex < 0 || node.LastTokenIndex > rejectedUntil || violations.Count == 0)
        {
            Reject(SqlRules.Unsupported(what), node);
        }
    }

    private void Reject(string rule, TSqlFragment node)
    {
        var violation = new GuardViolation(rule, Math.Max(1, node.StartLine), Math.Max(1, node.StartColumn), SqlTree.TextOf(node, 60));
        if (violations.Count < MaxViolations && !violations.Contains(violation))
        {
            violations.Add(violation);
        }
    }
}
