using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Model;

/// <summary>A ready-made report (E06 §5.2).</summary>
internal sealed record ReportEntry : CatalogueEntry
{
    public required LocalText Description { get; init; }

    /// <summary>As in <see cref="MetricEntry.Kpi"/>.</summary>
    public string? Kpi { get; init; }

    public IReadOnlyList<string> ExampleQuestions { get; init; } = [];

    /// <summary>What one row of the result is.</summary>
    public required string Grain { get; init; }

    public required ScopeRule ScopeColumn { get; init; }

    public required IReadOnlyList<string> FreshnessDataset { get; init; }

    public required UnitScale UnitScale { get; init; }

    public required ReportBacking Backing { get; init; }

    public required IReadOnlyList<ReportParameter> Parameters { get; init; }

    /// <summary>The period when the question names none. Null for a report without a period.</summary>
    public TimePreset? DefaultTimeRange { get; init; }

    public int? MaxDateSpanDays { get; init; }

    /// <summary>For <see cref="BackingKind.View"/> only: metrics and dimensions describe their own columns.</summary>
    public IReadOnlyList<ReportColumn> Output { get; init; } = [];
}

/// <summary>What a report reads. Procedures are not supported: nobody has reviewed one yet.</summary>
internal enum BackingKind
{
    /// <summary>The rows of a view as they are.</summary>
    View,

    /// <summary>A fixed set of metrics. The compiler writes the query, as for <c>query_metric</c>.</summary>
    Metrics,
}

internal sealed record ReportBacking
{
    public required BackingKind Kind { get; init; }

    /// <summary>The view.</summary>
    public string? Object { get; init; }

    /// <summary>
    /// For a view: the output column that counts the rows of the view per group of the other output columns, for example
    /// the models per category and sub-category. Without it the rows are shown as they are.
    /// </summary>
    public string? Count { get; init; }

    /// <summary>The output columns that come from the view.</summary>
    public bool IsViewColumn(string column) => !string.Equals(column, Count, StringComparison.Ordinal);

    public IReadOnlyList<ColumnOrder> DefaultOrder { get; init; } = [];

    public IReadOnlyList<string> Metrics { get; init; } = [];

    public IReadOnlyList<string> Dimensions { get; init; } = [];

    /// <summary>One more dimension, put first, that depends on who asks: usually the level below the user.</summary>
    public IReadOnlyDictionary<string, string> DimensionByRole { get; init; } = new Dictionary<string, string>();

    public TimeGrain TimeGrain { get; init; }

    public IReadOnlyList<QueryFilter> Filters { get; init; } = [];

    public IReadOnlyList<QuerySort> Sort { get; init; } = [];

    public int? Limit { get; init; }

    public IEnumerable<string> DimensionsFor(string role) =>
        DimensionByRole.TryGetValue(role, out var first) ? Dimensions.Prepend(first).Distinct(StringComparer.Ordinal) : Dimensions;
}

internal sealed record ColumnOrder(string Column, SortDirection Direction);

internal enum ParameterType
{
    Int,
    String,
    Enum,
    Lookup,

    /// <summary>A number with a fractional part; the dimension it filters gives the precision and scale (BR-CAT-E06-03).</summary>
    Decimal,
}

internal enum ParameterRole
{
    /// <summary>Filters the dimension <see cref="ReportParameter.Filter"/>.</summary>
    Filter,

    /// <summary>Highest number of rows.</summary>
    Limit,
}

internal sealed record ReportParameter
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public required ParameterType Type { get; init; }

    public ParameterRole Role { get; init; }

    /// <summary>Dimension it filters.</summary>
    public string? Filter { get; init; }

    /// <summary>
    /// How the value filters (E06 <c>parameters[].op</c>): equal; <c>in</c>, one of several names given with commas between
    /// them; or a part of the name with <c>contains</c>.
    /// </summary>
    public QueryOperator Op { get; init; } = QueryOperator.Equal;

    /// <summary>The names in the text of the value: several for <c>in</c>.</summary>
    public IReadOnlyList<string> ValuesOf(string text) => Op == QueryOperator.In
        ? [.. text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)]
        : [text];

    public required bool Required { get; init; }

    public JsonNode? Default { get; init; }

    public IReadOnlyList<AllowedValue> AllowedValues { get; init; } = [];

    public decimal? Min { get; init; }

    public decimal? Max { get; init; }

    public int? MaxLength { get; init; }
}

internal sealed record AllowedValue
{
    public required string Value { get; init; }

    public required LocalText Label { get; init; }

    public IReadOnlyList<string> Synonyms { get; init; } = [];
}

/// <summary>A column of a view report.</summary>
internal sealed record ReportColumn
{
    public required string Name { get; init; }

    public required LocalText Label { get; init; }

    public required FieldType Type { get; init; }

    public string? Unit { get; init; }

    public string? Format { get; init; }

    public required Pii Pii { get; init; }
}
