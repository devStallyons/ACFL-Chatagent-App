using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary><c>colorfly.table</c>: the first rows of a stored result (E03 §5.5.2).</summary>
/// <param name="ResultHandle">Handle of the stored result, <c>rs_</c> and 26 characters.</param>
/// <param name="Columns">1-100 columns.</param>
/// <param name="Rows">
/// At most 200 rows, aligned with the columns. Raw values: numbers unformatted, dates as <c>yyyy-MM-dd</c>, masked values
/// as text.
/// </param>
/// <param name="TotalRows">Rows of the stored result.</param>
/// <param name="Truncated">True when the query reached the row limit.</param>
/// <param name="Page">Which rows these are.</param>
public sealed record TablePart(
    string ResultHandle,
    IReadOnlyList<TableColumn> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows,
    int TotalRows,
    bool Truncated,
    TablePage Page) : RunPart
{
    public override string EventName => "colorfly.table";

    /// <summary>At most 120 characters.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    /// <summary>Words for null cells whose base is zero or missing (FR-ANS-011).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CellNote>? CellNotes { get; init; }
}

/// <param name="Name">Column name.</param>
/// <param name="Label">Header text.</param>
/// <param name="Type">Type of the values; <see cref="ColumnType.Text"/> for a masked column.</param>
/// <param name="Format">How to show them.</param>
/// <param name="Unit">For example <c>INR</c>, <c>units</c> or <c>%</c>.</param>
/// <param name="DisplayScale">Required for <see cref="ColumnFormat.CurrencyInr"/>, else null.</param>
/// <param name="Masked">True when personal data was masked for the role.</param>
public sealed record TableColumn(
    string Name, string Label, ColumnType Type, ColumnFormat Format, string? Unit, DisplayScale? DisplayScale, bool Masked)
{
    /// <summary>0-4.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Decimals { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ColumnRole? Role { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ColumnType>))]
public enum ColumnType
{
    [JsonStringEnumMemberName("string")]
    Text,

    [JsonStringEnumMemberName("integer")]
    WholeNumber,

    [JsonStringEnumMemberName("decimal")]
    DecimalNumber,

    [JsonStringEnumMemberName("date")]
    Date,

    [JsonStringEnumMemberName("datetime")]
    DateTime,

    [JsonStringEnumMemberName("month")]
    Month,

    [JsonStringEnumMemberName("boolean")]
    Boolean,
}

[JsonConverter(typeof(JsonStringEnumConverter<ColumnFormat>))]
public enum ColumnFormat
{
    [JsonStringEnumMemberName("text")]
    Text,

    [JsonStringEnumMemberName("integer")]
    WholeNumber,

    [JsonStringEnumMemberName("decimal")]
    DecimalNumber,

    [JsonStringEnumMemberName("currency_inr")]
    CurrencyInr,

    [JsonStringEnumMemberName("percent")]
    Percent,

    [JsonStringEnumMemberName("date")]
    Date,

    [JsonStringEnumMemberName("datetime")]
    DateTime,

    [JsonStringEnumMemberName("month")]
    Month,

    [JsonStringEnumMemberName("fy")]
    FinancialYear,

    [JsonStringEnumMemberName("boolean")]
    Boolean,
}

[JsonConverter(typeof(JsonStringEnumConverter<ColumnRole>))]
public enum ColumnRole
{
    [JsonStringEnumMemberName("dimension")]
    Dimension,

    [JsonStringEnumMemberName("measure")]
    Measure,
}

/// <param name="Offset">Index of the first row, from 0.</param>
/// <param name="Size">Rows in this page.</param>
/// <param name="HasMore">True when <c>GET /v1/results/{handle}</c> has more rows.</param>
public sealed record TablePage(int Offset, int Size, bool HasMore);

/// <param name="Row">Index in the rows of this page, from 0.</param>
/// <param name="Column">Column name.</param>
/// <param name="Reason">Why the cell is null.</param>
/// <param name="Text">What to show instead, at most 80 characters.</param>
public sealed record CellNote(int Row, string Column, CellNoteReason Reason, string Text);

[JsonConverter(typeof(JsonStringEnumConverter<CellNoteReason>))]
public enum CellNoteReason
{
    [JsonStringEnumMemberName("no_target")]
    NoTarget,

    [JsonStringEnumMemberName("no_base")]
    NoBase,

    [JsonStringEnumMemberName("no_sales")]
    NoSales,

    [JsonStringEnumMemberName("no_data")]
    NoData,
}
