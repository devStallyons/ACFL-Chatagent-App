using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.Catalogue.Compile;

/// <summary>A checked query with its catalogue entries, ready for <see cref="MetricCompiler"/>.</summary>
internal sealed record QueryPlan
{
    public required IReadOnlyList<MetricEntry> Metrics { get; init; }

    public required IReadOnlyList<DimensionEntry> Dimensions { get; init; }

    public required IReadOnlyList<PlannedFilter> Filters { get; init; }

    public TimeGrain Grain { get; init; }

    /// <summary>Empty for the order of the grouping columns.</summary>
    public required IReadOnlyList<QuerySort> Sort { get; init; }

    /// <summary>Rows to return at most; the query asks for one more.</summary>
    public required int MaxRows { get; init; }

    public required Periods Periods { get; init; }

    public required HierarchyScope Scope { get; init; }
}

/// <param name="Dimension">The dimension.</param>
/// <param name="Op">Comparison.</param>
/// <param name="Values">Values in the type of the column; null is a row without a value. For bands, the number of the band.</param>
internal sealed record PlannedFilter(DimensionEntry Dimension, QueryOperator Op, IReadOnlyList<object?> Values)
{
    /// <summary>The value is the beginning of a code (BR-CAT-E06-21).</summary>
    public bool Prefix { get; init; }
}
