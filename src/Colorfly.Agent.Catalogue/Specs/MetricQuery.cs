using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Specs;

/// <summary>The metrics, dimensions and filters that a query or a report asks for, with their entries.</summary>
internal sealed record MetricQuery(
    IReadOnlyList<MetricEntry> Metrics, IReadOnlyList<DimensionEntry> Dimensions, IReadOnlyList<QueryFilter> Filters, TimeGrain Grain,
    IReadOnlyList<QuerySort> Sort, int? Limit);
