using System.Globalization;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// Makes the table event from a page of a stored result (E08 §5.2): raw values with a hint how to show them, one scale per
/// money column, masked personal data, and words for the cells without a base.
/// </summary>
/// <param name="answer">The query and its stored result.</param>
/// <param name="texts">Words of the notes.</param>
/// <param name="piiUnmasked">
/// True when the role policy of the tenant unmasks personal data for the caller now (E15 FR-SEC-005, BR-SEC-E15-08); else
/// every personal-data column is masked in the form of its kind and marked <c>masked</c>.
/// </param>
internal sealed class TableBuilder(DataAnswer answer, NoticeTexts texts, bool piiUnmasked = false)
{
    private const int MaxTitle = 120;
    private const int MaxLabel = 80;

    /// <summary>Largest whole number that JavaScript keeps exactly.</summary>
    private const decimal MaxSafeNumber = 9_007_199_254_740_991;

    /// <param name="page">The rows from <paramref name="offset"/>.</param>
    /// <param name="title">Title of the answer.</param>
    /// <param name="offset">Index of the first row of the page in the stored result, from 0.</param>
    /// <returns>The table, and whether a figure had to become text.</returns>
    public (TablePart Table, bool HasNumbersAsText) Build(ResultPage page, string title, int offset = 0)
    {
        var columns = page.Columns.Select(ColumnOf).ToArray();
        var rows = new List<IReadOnlyList<object?>>(page.Rows.Count);
        var tooLarge = new HashSet<int>();
        foreach (var row in page.Rows)
        {
            var cells = new object?[columns.Length];
            for (var i = 0; i < columns.Length; i++)
            {
                cells[i] = ValueOf(row[i], page.Columns[i], columns[i]);
                if (cells[i] is decimal or long && Math.Abs(Convert.ToDecimal(cells[i], CultureInfo.InvariantCulture)) > MaxSafeNumber)
                {
                    tooLarge.Add(i);
                }
            }

            rows.Add(cells);
        }

        // One column has one type, so all its figures become text.
        foreach (var i in tooLarge)
        {
            columns[i] = columns[i] with { Type = ColumnType.Text, Format = ColumnFormat.Text, DisplayScale = null, Decimals = null };
            foreach (var cells in rows.Cast<object?[]>().Where(cells => cells[i] is not null))
            {
                cells[i] = Convert.ToString(cells[i], CultureInfo.InvariantCulture);
            }
        }

        // The notes count the rows of the page from 0.
        var notes = NotesOf(page.Columns, offset, page.Rows.Count).ToList();
        return (
            new(answer.View.ResultHandle, columns, rows, page.TotalRows, page.Truncated, new(offset, rows.Count, page.TotalRows > offset + rows.Count))
            {
                Title = SafeText.Cut(title, MaxTitle),
                CellNotes = notes.Count > 0 ? notes : null,
            },
            tooLarge.Count > 0);
    }

    /// <summary>How a column is shown.</summary>
    public TableColumn ColumnOf(ResultColumn column)
    {
        var label = SafeText.Normalize(column.Label);
        if (column.Pii && !piiUnmasked)
        {
            return new(column.Name, SafeText.Cut(label, MaxLabel), ColumnType.Text, ColumnFormat.Text, null, null, Masked: true) { Role = ColumnRole.Dimension };
        }

        var isFigure = column.Type is ColumnType.WholeNumber or ColumnType.DecimalNumber;
        var isMeasure = isFigure && (answer.Spec.Kind == SpecKind.Sql || column.Unit is not null);
        var (format, decimals) = column switch
        {
            { Unit: "INR" } when isFigure => (ColumnFormat.CurrencyInr, (int?)2),
            { Unit: "%" } when isFigure => (ColumnFormat.Percent, 1),
            { Type: ColumnType.WholeNumber } => (ColumnFormat.WholeNumber, null),
            { Type: ColumnType.DecimalNumber } => (ColumnFormat.DecimalNumber, 2),
            { Type: ColumnType.Date } when IsMonth(column) => (ColumnFormat.Month, null),
            { Type: ColumnType.Date } => (ColumnFormat.Date, null),
            { Type: ColumnType.DateTime } => (ColumnFormat.DateTime, null),
            { Type: ColumnType.Month } => (ColumnFormat.Month, null),
            { Type: ColumnType.Boolean } => (ColumnFormat.Boolean, null),
            _ => (ColumnFormat.Text, null),
        };
        var scale = format != ColumnFormat.CurrencyInr ? (DisplayScale?)null
            : answer.Units.FirstOrDefault(unit => unit.Field == column.Name)?.DisplayScale ?? DisplayScale.INR;
        if (isMeasure && column.Unit is { } unit)
        {
            label = WithUnit(label, unit, scale);
        }

        return new(
            column.Name, SafeText.Cut(label, MaxLabel), format == ColumnFormat.Month ? ColumnType.Month : column.Type, format, column.Unit, scale, Masked: false)
        {
            Decimals = scale == DisplayScale.INR ? 0 : decimals,
            Role = isMeasure ? ColumnRole.Measure : ColumnRole.Dimension,
        };
    }

    /// <summary>For example "Activation value (₹ lakh)" (BR-ANS-E08-46).</summary>
    public string WithUnit(string label, string unit, DisplayScale? scale)
    {
        var word = IndianFormatter.UnitOf(unit, scale, texts.Language);
        return label.Contains(word, StringComparison.OrdinalIgnoreCase) ? label : $"{label} ({word})";
    }

    /// <summary>The value for the event. Money is in rupees and a percentage is a ratio: 0.125 for 12.5 %.</summary>
    public static object? ValueOf(object? value, ResultColumn column, TableColumn shown) => value switch
    {
        null => null,
        _ when column.Pii && shown.Masked => PiiMasker.Mask(column.Kind!.Value, value),
        decimal percent when shown.Format == ColumnFormat.Percent => Trim(percent / 100, 6),
        decimal number => Trim(number, 4),
        DateOnly day => day.ToString(shown.Format == ColumnFormat.Month ? "yyyy-MM" : "yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime time => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        string text => SafeText.Normalize(text),
        _ => value,
    };

    /// <summary>The compiler writes the first day of the month.</summary>
    // A report keeps the grain of its backing in the catalogue, not in the spec; its column is named after the grain as well.
    private bool IsMonth(ResultColumn column) => (answer.Spec.TimeGrain == TimeGrain.Month || answer.Spec.Kind == SpecKind.Report) && column.Name == "month";

    /// <summary>Rounded, and without zeros at the end.</summary>
    private static decimal Trim(decimal value, int digits) =>
        decimal.Round(value, digits, MidpointRounding.AwayFromZero) / 1.0000000000000000000000000000m;

    /// <summary>Why a cell is empty.</summary>
    /// <param name="columns">Columns of the result.</param>
    /// <param name="count">Only for this many rows from the first one.</param>
    public IEnumerable<CellNote> NotesOf(IReadOnlyList<ResultColumn> columns, int count) => NotesOf(columns, 0, count);

    /// <summary>Why a cell of a page is empty; the rows are counted from the first one of the page.</summary>
    /// <param name="columns">Columns of the result.</param>
    /// <param name="offset">Index of the first row of the page in the stored result.</param>
    /// <param name="count">Rows of the page.</param>
    public IEnumerable<CellNote> NotesOf(IReadOnlyList<ResultColumn> columns, int offset, int count)
    {
        foreach (var missing in answer.NotLoaded)
        {
            var text = NoticeTexts.CellText(texts.NotLoaded(missing));
            for (var row = 0; row < count; row++)
            {
                yield return new(row, missing.Column, CellNoteReason.NoData, text);
            }
        }

        foreach (var zero in answer.ZeroBase)
        {
            var (reason, text) = texts.ZeroBase(zero, columns.Any(column => column.Name == zero.Column && column.Unit == "days"));
            foreach (var row in zero.Rows.Where(row => row >= offset && row < offset + count))
            {
                yield return new(row - offset, zero.Column, reason, text);
            }
        }
    }
}
