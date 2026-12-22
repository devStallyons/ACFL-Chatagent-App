using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Queries;

namespace Colorfly.Agent.Catalogue.Running;

/// <summary>
/// Whether a compiled query may be run with loop joins forbidden. The views of a client database add up unindexed dump
/// tables. With a loop join SQL Server built such a view again for every dealer of the user: the top 5 dealers of an ASM
/// took 400 s instead of 4.5 s (RKA_DB live, 2026-12-21), so the query timed out. A view whose own SQL needs a loop join (a
/// cross join or an apply) would make the hint fail with error 8622, so every view of the query must be marked
/// <c>no_loop_joins</c> in <c>schema/ai-views.yaml</c>.
/// </summary>
internal static partial class LoopJoins
{
    /// <summary>
    /// "Query processor could not produce a query plan because of the hints": the plan of the query itself needs a loop
    /// join, for example to put two distinct counts without a grouping side by side. The query is then run again with them.
    /// </summary>
    public const int NoPlanError = 8622;

    /// <param name="sql">A statement of the compiler, which names every view as <c>[ai].[name]</c>.</param>
    /// <param name="views">The views of schema ai.</param>
    public static bool MayForbid(string sql, IAiViews views)
    {
        var names = ViewName().Matches(sql).Select(match => "ai." + match.Groups["name"].Value).ToList();
        return names.Count > 0 && names.TrueForAll(name => views.Find(name) is { NoLoopJoins: true });
    }

    [GeneratedRegex(@"\[ai\]\.\[(?<name>[A-Za-z0-9_]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex ViewName();
}
