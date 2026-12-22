using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary><c>colorfly.interpretation</c>: how the agent understood the question (E03 §5.5.1). Built by code, never by the model.</summary>
/// <param name="Text">The whole line, at most 700 characters.</param>
/// <param name="Tier">1, 2 or 3.</param>
/// <param name="TierLabel"><c>Report</c>, <c>Defined metric</c> or <c>Generated, not verified</c>.</param>
/// <param name="SpecSummary">What was queried.</param>
/// <param name="DateRange">Inclusive period, or null.</param>
/// <param name="CatalogueVersion">Version of the report catalogue.</param>
/// <param name="Kpi">The KPI and why it was taken.</param>
/// <param name="Scope">The row scope that was applied.</param>
/// <param name="Unit">One entry per measure.</param>
/// <param name="DataAsOf">One entry per dataset used.</param>
/// <param name="StaleWarning">Set when a dataset is more than 7 days old.</param>
public sealed record InterpretationPart(
    string Text,
    int Tier,
    string TierLabel,
    SpecSummary SpecSummary,
    DateRange? DateRange,
    string CatalogueVersion,
    KpiChoice? Kpi,
    ScopeLabel Scope,
    IReadOnlyList<MeasureUnit> Unit,
    IReadOnlyList<DatasetDate> DataAsOf,
    StaleWarning? StaleWarning) : RunPart
{
    public override string EventName => "colorfly.interpretation";
}

public sealed record SpecSummary(
    SpecKind Kind,
    string? Id,
    string Title,
    IReadOnlyList<string> Measures,
    IReadOnlyList<string> Dimensions,
    IReadOnlyList<SpecFilter> Filters,
    IReadOnlyList<SpecChange> Changed);

[JsonConverter(typeof(JsonStringEnumConverter<SpecKind>))]
public enum SpecKind
{
    [JsonStringEnumMemberName("report")]
    Report,

    [JsonStringEnumMemberName("metric")]
    Metric,

    [JsonStringEnumMemberName("sql")]
    Sql,
}

public sealed record SpecFilter(string Field, string Label, FilterOperator Op, IReadOnlyList<object?> Values);

[JsonConverter(typeof(JsonStringEnumConverter<FilterOperator>))]
public enum FilterOperator
{
    [JsonStringEnumMemberName("eq")]
    Equal,

    [JsonStringEnumMemberName("in")]
    In,

    [JsonStringEnumMemberName("between")]
    Between,

    [JsonStringEnumMemberName("gte")]
    AtLeast,

    [JsonStringEnumMemberName("lte")]
    AtMost,
}

/// <summary>A change a follow-up question made to the previous query (FR-CONV-006).</summary>
public sealed record SpecChange(string What, object? From, object? To);

/// <param name="From">First day.</param>
/// <param name="To">Last day, included.</param>
/// <param name="Tz">Always <c>Asia/Kolkata</c>.</param>
public sealed record DateRange(DateOnly From, DateOnly To, string Tz = "Asia/Kolkata");

public sealed record KpiChoice(string Id, string Label, KpiReason Reason);

[JsonConverter(typeof(JsonStringEnumConverter<KpiReason>))]
public enum KpiReason
{
    [JsonStringEnumMemberName("named")]
    Named,

    [JsonStringEnumMemberName("role_default")]
    RoleDefault,
}

/// <param name="Role">Portal role.</param>
/// <param name="UserCode">USER_CODE or DealerCode.</param>
/// <param name="Node">Label of the scope, at most 80 characters, for example <c>ASM area of ASM-T01</c>.</param>
public sealed record ScopeLabel(string Role, string UserCode, string Node);

/// <param name="Field">Column name of the measure.</param>
/// <param name="Unit">Unit of the raw values: <c>INR</c>, <c>units</c>, <c>%</c> or <c>days</c>.</param>
/// <param name="DisplayScale">For money only.</param>
public sealed record MeasureUnit(string Field, string Unit, DisplayScale? DisplayScale);

public sealed record DatasetDate(string Dataset, DateOnly? AsOf);

public sealed record StaleWarning(IReadOnlyList<string> Datasets, int MaxAgeDays);
