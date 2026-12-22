using System.Globalization;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Catalogue.Running;

/// <summary>
/// Looks at the values of a query before it runs. The row scope already keeps foreign rows out; this tells the user about it
/// instead of showing zero (BR-SEC-E15-22), and it never says whether a code exists somewhere else.
/// </summary>
internal sealed class ScopeGuard(ITenantQueryExecutor executor)
{
    /// <summary>One row per dealer with all codes above the dealer, filtered by the dealer.</summary>
    private const string Mapping = "ai.v_dealer_mapping";

    private static readonly ScopeRule MappingScope = new() { Column = "dealer_code", KeyType = ScopeKeyType.Dealer, Mode = ScopeMode.Predicate };

    /// <exception cref="SpecException">A code is not in the own area.</exception>
    public async Task CheckAsync(RunContext run, JoinGraph graph, IReadOnlyList<PlannedFilter> filters, CancellationToken ct)
    {
        var scope = run.RequireScope();
        if (scope.All)
        {
            return;
        }

        foreach (var (filter, index) in filters.Select((filter, index) => (filter, index)))
        {
            if (filter.Prefix)
            {
                // A part of the dealers was named by the beginning of their codes.
                if (!filter.Values.OfType<string>().Any(start => scope.DealerCodes.Any(code => code.StartsWith(start, StringComparison.OrdinalIgnoreCase))))
                {
                    throw Outside(filter, index);
                }

                continue;
            }

            if (filter is not { Dimension.Hierarchy: true, Op: QueryOperator.Equal or QueryOperator.In })
            {
                continue;
            }

            var own = scope.DealerCodes.Concat(scope.MddCodes).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var codes = filter.Values.OfType<string>().Where(code => !own.Contains(code)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (codes.Count == 0)
            {
                continue;
            }

            var parameters = new SqlParameters();
            var writer = new SourceWriter(Mapping, graph, parameters);
            var select = $"SELECT COUNT(DISTINCT {writer.Dimension(filter.Dimension)}) AS [found]";
            var where = $"WHERE {writer.Filter(filter with { Op = QueryOperator.In, Values = codes })}";
            var rows = $"  AND {writer.Scope(MappingScope, scope)}";
            var sql = MetricCompiler.Join([select, .. writer.FromLines(), where, rows]) + ";";
            var found = await executor.LookupAsync(new(run, null, QueryPurpose.Lookup, sql, parameters.All), ct);
            if (Convert.ToInt32(found[0][0], CultureInfo.InvariantCulture) < codes.Count)
            {
                throw Outside(filter, index);
            }
        }
    }

    private static SpecException Outside(PlannedFilter filter, int index) => new(
        SpecCodes.OutsideScope,
        $"The {filter.Dimension.Title.En} is not in the area of the user. Say that only the own area can be shown, and do not say whether the code exists.",
        string.Create(CultureInfo.InvariantCulture, $"/filters/{index}/values"));
}
