using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary><c>query_metric</c> (FR-CAT-005).</summary>
internal sealed class QueryMetricTool(ICatalogue catalogue, QueryRunner runner, ICatalogueOverrides? overrides = null) : QueryTool(catalogue, runner, overrides)
{
    public override string Name => "query_metric";

    protected override Task<ToolResult> ExecuteAsync(ToolCall toolCall, CatalogueView view, CancellationToken ct)
    {
        var input = ToolArguments.Read<MetricArguments>(toolCall.Arguments);
        return RunNewAsync(
            toolCall, view,
            new()
            {
                Kind = SpecKind.Metric,
                Metrics = input.Metrics,
                Dimensions = input.Dimensions,
                Filters = input.Filters,
                TimeGrain = input.TimeGrain,
                Sort = input.Sort ?? [],
                Limit = input.Limit,
                CatalogueVersion = view.Snapshot.Version,
            },
            input.TimeRange, ct);
    }
}
