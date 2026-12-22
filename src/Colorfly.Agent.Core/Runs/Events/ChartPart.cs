using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary>
/// <c>colorfly.chart</c>: what a widget needs to draw a chart (E03 §5.5.3). Every value comes from the stored result or is
/// a sum of stored values; the model only suggests the kind and the columns.
/// </summary>
/// <param name="ChartId"><c>ch_</c> and 26 characters.</param>
/// <param name="ResultHandle">The result it shows.</param>
/// <param name="Kind">Bar, line, pie or stacked bar.</param>
/// <param name="Title">At most 120 characters.</param>
/// <param name="X">The categories or days.</param>
/// <param name="Y">1-3 measures with the same unit and scale.</param>
/// <param name="Series">1-12 series; exactly one for a pie.</param>
/// <param name="OtherBucket">Set when there were more categories than the chart can show.</param>
/// <param name="AltText">The chart in words, at most 500 characters.</param>
public sealed record ChartPart(
    string ChartId,
    string ResultHandle,
    ChartKind Kind,
    string Title,
    ChartAxis X,
    IReadOnlyList<ChartMeasure> Y,
    IReadOnlyList<ChartSeries> Series,
    OtherBucket? OtherBucket,
    string AltText) : RunPart
{
    public override string EventName => "colorfly.chart";

    /// <summary>Widgets that do not know the version show the picture.</summary>
    public int SpecVersion { get; init; } = 1;

    /// <summary>The picture for widgets that cannot draw; null until E09 renders it.</summary>
    public string? PngUrl { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ChartKind>))]
public enum ChartKind
{
    [JsonStringEnumMemberName("bar")]
    Bar,

    [JsonStringEnumMemberName("line")]
    Line,

    [JsonStringEnumMemberName("pie")]
    Pie,

    [JsonStringEnumMemberName("stackedBar")]
    StackedBar,
}

/// <param name="Field">Column name.</param>
/// <param name="Label">Header of the column.</param>
/// <param name="Type">What the values are.</param>
/// <param name="Values">Labels of at most 24 characters, or days and months in ISO form.</param>
public sealed record ChartAxis(string Field, string Label, ChartAxisType Type, IReadOnlyList<string> Values);

[JsonConverter(typeof(JsonStringEnumConverter<ChartAxisType>))]
public enum ChartAxisType
{
    [JsonStringEnumMemberName("category")]
    Category,

    [JsonStringEnumMemberName("date")]
    Date,

    [JsonStringEnumMemberName("month")]
    Month,
}

/// <param name="Field">Column name.</param>
/// <param name="Label">With the unit, for example <c>Activation value (₹ lakh)</c>.</param>
/// <param name="Format">How to show the values.</param>
/// <param name="Unit">Unit of the values; money is in rupees and a percentage is a ratio.</param>
/// <param name="DisplayScale">For money: the scale of the whole axis.</param>
public sealed record ChartMeasure(string Field, string Label, ColumnFormat Format, string? Unit, DisplayScale? DisplayScale)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Decimals { get; init; }
}

/// <param name="Key">Different for every series of the chart.</param>
/// <param name="Label">For the legend.</param>
/// <param name="YField">The measure it belongs to.</param>
/// <param name="Data">One value per category; null when there is none or it has no base.</param>
public sealed record ChartSeries(string Key, string Label, string YField, IReadOnlyList<decimal?> Data);

/// <param name="Applied">True when the last category holds the sum of the rest.</param>
/// <param name="CategoriesFolded">Categories that have no mark of their own.</param>
/// <param name="Mode">Whether the rest was added up or left out.</param>
public sealed record OtherBucket(bool Applied, int CategoriesFolded, OtherMode Mode);

[JsonConverter(typeof(JsonStringEnumConverter<OtherMode>))]
public enum OtherMode
{
    [JsonStringEnumMemberName("summed")]
    Summed,

    [JsonStringEnumMemberName("dropped")]
    Dropped,
}
