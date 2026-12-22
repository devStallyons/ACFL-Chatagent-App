using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.Catalogue.Compile;

/// <summary>
/// Writes the query of a report that shows the rows of a view as they are (E06 §3.1 step 6), or counts them per group of the
/// other columns when the report names a count column.
/// </summary>
internal static class ViewCompiler
{
    public static CompiledQuery Compile(ReportEntry report, IReadOnlyList<PlannedFilter> filters, int maxRows, HierarchyScope scope, JoinGraph graph)
    {
        var parameters = new SqlParameters();
        var writer = new SourceWriter(report.Backing.Object!, graph, parameters);
        var where = filters.Select(writer.Filter).Concat(writer.Scope(report.ScopeColumn, scope) is { } rows ? [rows] : [])
            .Select((row, i) => (i == 0 ? "WHERE " : "  AND ") + row).ToList();
        var backing = report.Backing;
        var groups = report.Output.Where(column => backing.IsViewColumn(column.Name)).Select(column => SourceWriter.Column(column.Name)).ToList();
        var order = backing.DefaultOrder.Select(item =>
            $"{(backing.IsViewColumn(item.Column) ? SourceWriter.Column(item.Column) : $"[{item.Column}]")} {(item.Direction == SortDirection.Descending ? "DESC" : "ASC")}");
        var sql = MetricCompiler.Join([
            .. MetricCompiler.Select(
                $"SELECT TOP ({MetricCompiler.Number(maxRows + 1)})",
                [.. report.Output.Select(column => backing.IsViewColumn(column.Name)
                    ? $"{SourceWriter.Column(column.Name)} AS [{column.Name}]"
                    : $"COUNT_BIG(*) AS [{column.Name}]")]),
            .. writer.FromLines(),
            .. where,
            .. backing.Count is null ? [] : new[] { $"GROUP BY {string.Join(", ", groups)}" },
            $"ORDER BY {string.Join(", ", order)}",
        ]) + ";";
        return new(sql, parameters.All, [.. report.Output.Select(column => new OutputColumn(column.Name, column.Label, column.Type)
        {
            Unit = column.Unit,
            IsMeasure = column.Unit is not null,
            PiiKind = column.Pii.KindOf(),
            Factor = column.Unit == "INR" ? FactorOf(report.UnitScale) : 1, // to rupees, as for metrics (BR-ANS-E08-45)
        })]);
    }

    private static decimal FactorOf(UnitScale scale) => scale switch { UnitScale.InrLakh => 100_000, UnitScale.InrCrore => 10_000_000, _ => 1 };
}
