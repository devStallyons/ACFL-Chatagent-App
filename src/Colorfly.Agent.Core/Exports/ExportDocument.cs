using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Exports;

/// <summary>
/// What a renderer writes (E09 §5). Everything in it comes from a stored result and fixed texts, never from words of the
/// model, and text cells are already safe to open in Excel.
/// </summary>
/// <param name="Title">Title of the report.</param>
/// <param name="Columns">At least one.</param>
/// <param name="Rows">
/// One value per column: null, <see cref="string"/>, <see cref="long"/>, <see cref="decimal"/>, <see cref="bool"/>,
/// <see cref="DateOnly"/> or <see cref="DateTime"/> in India time. Money is in rupees, a percentage is 12.5 for 12.5 %. A
/// figure without a base is the text that says so.
/// </param>
/// <param name="About">Item and value, in order.</param>
/// <param name="Warning">The label of generated SQL (FR-SQL-013), or null.</param>
public sealed record ExportDocument(
    string Title,
    IReadOnlyList<ExportColumn> Columns,
    IAsyncEnumerable<IReadOnlyList<object?>> Rows,
    IReadOnlyList<(string Item, string Value)> About,
    string? Warning)
{
    /// <summary>What only docx and pdf show around the table (BR-EXP-E09-22, 23).</summary>
    public DocumentFrame Frame { get; init; } = DocumentFrame.None;
}

/// <summary>
/// The blocks of a docx or pdf file besides the title and the table, in their order (BR-EXP-E09-22): subtitle,
/// interpretation, narrative, chart, then the notes under the table. Header: <see cref="ExportDocument.Warning"/>. Footer:
/// page numbers and reference.
/// </summary>
/// <param name="Company">Display name of the tenant.</param>
/// <param name="Subtitle">Company and the time of the file in India.</param>
/// <param name="Interpretation">The interpretation line; it ends with <paramref name="TierLabel"/>.</param>
/// <param name="TierLabel">Report, Defined metric or Generated, not verified, in the language of the file.</param>
/// <param name="PageTemplate">With the placeholders <c>{page}</c> and <c>{pages}</c>, for example <c>Page {page} of {pages}</c>.</param>
/// <param name="ReferenceLine">For example <c>Ref run_…</c>.</param>
/// <param name="Language">BCP 47 tag of the file, for example <c>hi</c>.</param>
/// <param name="MaxRows">Rows in the file at most (DR-0124).</param>
/// <param name="MaxColumns">Columns in the file at most.</param>
public sealed record DocumentFrame(
    string Company,
    string Subtitle,
    string Interpretation,
    string TierLabel,
    string PageTemplate,
    string ReferenceLine,
    string Language,
    int MaxRows,
    int MaxColumns)
{
    /// <summary>For spreadsheets, which have none.</summary>
    public static DocumentFrame None { get; } = new("", "", "", "", "{page} / {pages}", "", "en", int.MaxValue, int.MaxValue);

    /// <summary>Time of the file in India, for example <c>10-Dec-2026 14:05 IST</c>.</summary>
    public string GeneratedAt { get; init; } = "";

    /// <summary>The text of the answer, only when it passed the number check (BR-EXP-E09-01).</summary>
    public string? Narrative { get; init; }

    /// <summary>The chart as a picture, or null.</summary>
    public ChartImage? Chart { get; init; }

    /// <summary>"Chart unavailable" when the chart could not be drawn (E09 §3.6 E1).</summary>
    public string? ChartNote { get; init; }

    /// <summary>Under the table: rows or columns left out, rows cut off at the cap of exports.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <param name="Png">The picture, drawn at twice the size for print.</param>
/// <param name="AltText">The chart in words.</param>
public sealed record ChartImage(byte[] Png, string AltText);

/// <summary>What the service adds to a docx or pdf file besides the stored result.</summary>
public sealed record DocumentExtras
{
    /// <summary>The checked text of the answer of the result, if there is one.</summary>
    public string? Narrative { get; init; }

    public ChartImage? Chart { get; init; }

    /// <summary>True when a chart was wanted but could not be drawn.</summary>
    public bool ChartFailed { get; init; }

    public int MaxRows { get; init; } = 500;

    public int MaxColumns { get; init; } = 12;
}

/// <param name="Header">With the unit the values are shown in, for example <c>Activation value (₹ lakh)</c>.</param>
/// <param name="RawHeader">With the base unit, for example <c>Activation value (INR)</c>.</param>
/// <param name="Format">How to show the values.</param>
/// <param name="Decimals">Digits behind the point of a figure.</param>
/// <param name="Scale">For money: what the values are divided by to show them.</param>
public sealed record ExportColumn(string Header, string RawHeader, ColumnFormat Format, int Decimals, DisplayScale? Scale)
{
    public decimal Divisor => Scale switch { DisplayScale.Cr => 10_000_000, DisplayScale.Lakh => 100_000, _ => 1 };
}

/// <summary>Writes one format. One implementation per format; registering it offers the format.</summary>
public interface IFileRenderer
{
    FileFormat Format { get; }

    /// <returns>Number of data rows in the file.</returns>
    Task<int> RenderAsync(ExportDocument document, Stream output, CancellationToken ct);
}
