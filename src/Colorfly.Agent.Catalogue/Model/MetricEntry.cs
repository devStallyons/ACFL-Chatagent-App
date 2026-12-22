using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Catalogue.Model;

/// <summary>A defined figure (E06 §5.3): either an aggregate of one column, or worked out from other metrics.</summary>
internal sealed record MetricEntry : CatalogueEntry
{
    public required LocalText Description { get; init; }

    /// <summary>The flow or stock it belongs to, for example <c>activation</c>: an id of the intent map.</summary>
    public string? Kpi { get; init; }

    public IReadOnlyList<string> ExampleQuestions { get; init; } = [];

    public required string BaseView { get; init; }

    /// <summary>What one row of the base view is.</summary>
    public required string Grain { get; init; }

    public MetricExpression? Expression { get; init; }

    public DerivedMetric? Derived { get; init; }

    /// <summary>The inputs lie in several views. The compiler adds each of them up by itself before it combines them.</summary>
    public bool AcrossViews { get; init; }

    public ZeroBaseReason? ZeroBaseReason { get; init; }

    /// <summary>The definition waits for this decision of the client (BR-CAT-E06-15).</summary>
    public string? OpenDecision { get; init; }

    public required ScopeRule ScopeColumn { get; init; }

    public required IReadOnlyList<string> FreshnessDataset { get; init; }

    public required UnitScale UnitScale { get; init; }

    public required string TimeDimension { get; init; }

    public TimePreset? DefaultTimeRange { get; init; }

    public required FieldType Type { get; init; }

    /// <summary><c>INR</c>, <c>units</c>, <c>%</c>, <c>days</c> or another word for the column header.</summary>
    public string? Unit { get; init; }

    public string? Format { get; init; }

    public required Pii Pii { get; init; }

    /// <summary>Null allows every dimension that can be reached.</summary>
    public IReadOnlyList<string>? AllowedFilters { get; init; }

    public int? MaxDateSpanDays { get; init; }
}

internal enum Aggregate
{
    Sum,
    Count,
    CountDistinct,
    Avg,
    Min,
    Max,
}

internal sealed record MetricExpression
{
    public required Aggregate Aggregate { get; init; }

    /// <summary>A column of the base view; <c>*</c> for a count of rows.</summary>
    public required string Column { get; init; }

    /// <summary>Only rows that fit are counted.</summary>
    public IReadOnlyList<FixedCondition> Where { get; init; } = [];
}

/// <summary>A condition that belongs to a definition.</summary>
internal sealed record FixedCondition
{
    public required string Column { get; init; }

    public required string SqlType { get; init; }

    public required ConditionOperator Op { get; init; }

    public required string Value { get; init; }
}

internal enum ConditionOperator
{
    Eq,
    Ne,
    Gt,
    Gte,
    Lt,
    Lte,
}

internal enum DerivedOp
{
    Ratio,
    Difference,
    ShareOfTotal,
    PeriodGrowth,
    Projection,
    StockCover,
    SumSigned,

    /// <summary>What is left of the target (second input) after the sales (first), a day, for the days left in the month.</summary>
    RunRate,
}

/// <summary>The earlier period a growth is measured against.</summary>
internal enum CompareTo
{
    /// <summary>The same days of the month before.</summary>
    Lmtd,

    /// <summary>The same days one year earlier.</summary>
    Lymtd,

    /// <summary>The year to date, one year earlier.</summary>
    Lytd,
}

internal sealed record DerivedMetric
{
    public required DerivedOp Op { get; init; }

    public required IReadOnlyList<DerivedInput> Inputs { get; init; }

    public CompareTo? CompareTo { get; init; }

    /// <summary>Whether the value can be missing because its base is zero.</summary>
    [JsonIgnore]
    public bool HasBase => Op is not (DerivedOp.Difference or DerivedOp.SumSigned);

    /// <summary>The operation fixes the days it needs, so there is no such figure per day or week.</summary>
    [JsonIgnore]
    public bool HasOwnPeriod => Op is DerivedOp.PeriodGrowth or DerivedOp.Projection or DerivedOp.StockCover or DerivedOp.RunRate;
}

/// <param name="Metric">Id of a metric with an expression.</param>
/// <param name="Sign">1 or -1, for <see cref="DerivedOp.SumSigned"/>.</param>
internal sealed record DerivedInput(string Metric, int Sign = 1);
