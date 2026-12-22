using System.Text.Json;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary>Reads the arguments of a tool, which the loop has already checked against their schema.</summary>
internal static class ToolArguments
{
    public static T Read<T>(JsonElement arguments) =>
        arguments.Deserialize<T>(QuerySpecJson.Options) ?? throw new ArgumentException("The arguments are empty.", nameof(arguments));
}

/// <summary>Input of <c>search_catalogue</c>.</summary>
internal sealed record SearchArguments(string Query, string Kind);

/// <summary>Input of <c>answer_with_report</c>.</summary>
internal sealed record ReportArguments(string ReportId, IReadOnlyList<SpecParameter> Parameters, TimeRange? TimeRange);

/// <summary>Input of <c>query_metric</c>.</summary>
internal sealed record MetricArguments(
    IReadOnlyList<string> Metrics, IReadOnlyList<string> Dimensions, IReadOnlyList<QueryFilter> Filters, TimeRange TimeRange, TimeGrain TimeGrain,
    IReadOnlyList<QuerySort>? Sort, int? Limit);

/// <summary>Input of <c>lookup_values</c>.</summary>
internal sealed record LookupArguments(string Dimension, string Search, int? Limit);
