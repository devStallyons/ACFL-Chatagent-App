using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>
/// What a data answer was calculated from (E04 §5.3): enough to run it again without the model. Filters, sort and time
/// range have the shape of the E05 tool input. Schema: <c>contracts/internal/last-query-spec.v1.json</c>.
/// </summary>
public sealed record QuerySpec
{
    public int SpecVersion { get; init; } = 1;

    public required SpecKind Kind { get; init; }

    /// <summary>Answer tier, which follows from the kind: 1, 2 or 3.</summary>
    public int Tier => Kind switch { SpecKind.Report => 1, SpecKind.Metric => 2, _ => 3 };

    /// <summary>For a report.</summary>
    public string? ReportId { get; init; }

    /// <summary>For a report: its parameters as the tool takes them. The catalogue turns them into their types.</summary>
    public IReadOnlyDictionary<string, string> Params { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<string> Metrics { get; init; } = [];

    public IReadOnlyList<string> Dimensions { get; init; } = [];

    public IReadOnlyList<QueryFilter> Filters { get; init; } = [];

    /// <summary>For a report or metric with a period.</summary>
    public ResolvedTimeRange? TimeRange { get; init; }

    public TimeGrain TimeGrain { get; init; }

    public IReadOnlyList<QuerySort> Sort { get; init; } = [];

    /// <summary>Null for no limit beyond the row cap.</summary>
    public int? Limit { get; init; }

    /// <summary>Set when the question said "sales" and the role decided which KPI that is (BR-AGT-E05-19).</summary>
    public KpiDefault? KpiDefault { get; init; }

    /// <summary>For SQL of the model: the text after the guard.</summary>
    public string? Sql { get; init; }

    /// <summary>For SQL of the model: what it calculates, for the interpretation line.</summary>
    public string? Purpose { get; init; }

    public required string CatalogueVersion { get; init; }

    /// <summary>The stored result of this query; null until it has run.</summary>
    public string? ResultHandle { get; init; }
}

/// <param name="Dimension">Dimension id.</param>
/// <param name="Op">Comparison.</param>
/// <param name="Values">One value; two for <see cref="QueryOperator.Between"/>; 1-50 for the lists.</param>
public sealed record QueryFilter(string Dimension, QueryOperator Op, IReadOnlyList<string> Values);

/// <summary>Operators of the query tools. The interpretation event of E03 knows fewer.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<QueryOperator>))]
public enum QueryOperator
{
    [JsonStringEnumMemberName("eq")]
    Equal,

    [JsonStringEnumMemberName("ne")]
    NotEqual,

    [JsonStringEnumMemberName("in")]
    In,

    [JsonStringEnumMemberName("not_in")]
    NotIn,

    [JsonStringEnumMemberName("gte")]
    AtLeast,

    [JsonStringEnumMemberName("lte")]
    AtMost,

    [JsonStringEnumMemberName("between")]
    Between,

    [JsonStringEnumMemberName("contains")]
    Contains,
}

/// <param name="Field">Metric or dimension id.</param>
/// <param name="Direction">Order.</param>
public sealed record QuerySort(string Field, SortDirection Direction);

[JsonConverter(typeof(JsonStringEnumConverter<SortDirection>))]
public enum SortDirection
{
    [JsonStringEnumMemberName("asc")]
    Ascending,

    [JsonStringEnumMemberName("desc")]
    Descending,
}

[JsonConverter(typeof(JsonStringEnumConverter<TimeGrain>))]
public enum TimeGrain
{
    [JsonStringEnumMemberName("none")]
    None,

    [JsonStringEnumMemberName("day")]
    Day,

    [JsonStringEnumMemberName("week")]
    Week,

    [JsonStringEnumMemberName("month")]
    Month,

    [JsonStringEnumMemberName("quarter")]
    Quarter,

    [JsonStringEnumMemberName("fy")]
    FinancialYear,
}

/// <summary>A period as the model states it (E05 §5.1).</summary>
/// <param name="Preset">Relative period, or <see cref="TimePreset.Custom"/>.</param>
/// <param name="N">Number of days, for <see cref="TimePreset.LastNDays"/> only.</param>
/// <param name="From">First day, for <see cref="TimePreset.Custom"/> only.</param>
/// <param name="To">Last day, included, for <see cref="TimePreset.Custom"/> only.</param>
public sealed record TimeRange(TimePreset Preset, int? N = null, DateOnly? From = null, DateOnly? To = null);

/// <summary>
/// The same period with the days it stood for when the question was asked. Follow-ups keep these days; only schedules work
/// them out again (BR-CONV-E04-13).
/// </summary>
/// <param name="Preset">As stated.</param>
/// <param name="N">As stated.</param>
/// <param name="From">First day.</param>
/// <param name="To">Last day, included.</param>
public sealed record ResolvedTimeRange(TimePreset Preset, int? N, DateOnly From, DateOnly To)
{
    public string Tz { get; init; } = "Asia/Kolkata";
}

[JsonConverter(typeof(JsonStringEnumConverter<TimePreset>))]
public enum TimePreset
{
    [JsonStringEnumMemberName("custom")]
    Custom,

    [JsonStringEnumMemberName("today")]
    Today,

    [JsonStringEnumMemberName("yesterday")]
    Yesterday,

    [JsonStringEnumMemberName("this_week")]
    ThisWeek,

    [JsonStringEnumMemberName("last_week")]
    LastWeek,

    [JsonStringEnumMemberName("this_month")]
    ThisMonth,

    [JsonStringEnumMemberName("last_month")]
    LastMonth,

    [JsonStringEnumMemberName("this_quarter")]
    ThisQuarter,

    [JsonStringEnumMemberName("last_quarter")]
    LastQuarter,

    [JsonStringEnumMemberName("this_fy")]
    ThisFinancialYear,

    [JsonStringEnumMemberName("last_fy")]
    LastFinancialYear,

    [JsonStringEnumMemberName("mtd")]
    MonthToDate,

    [JsonStringEnumMemberName("ytd")]
    YearToDate,

    [JsonStringEnumMemberName("last_n_days")]
    LastNDays,
}

/// <param name="Kpi">Id of the KPI; two are joined with <c>+</c>.</param>
/// <param name="Reason">Why it was taken.</param>
public sealed record KpiDefault(string Kpi, KpiReason Reason);

/// <summary>JSON of specs and patches: camelCase, and Hindi text readable.</summary>
public static class QuerySpecJson
{
    // JavaScriptEncoder: the text goes to the database and the model, never into HTML.
    public static JsonSerializerOptions Options { get; } =
        new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write(QuerySpec spec) => JsonSerializer.Serialize(spec, Options);
}
