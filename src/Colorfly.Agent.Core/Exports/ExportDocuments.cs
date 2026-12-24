using System.Globalization;
using System.Runtime.CompilerServices;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Exports;

/// <summary>
/// Turns a stored answer into a file content with the labels, units, words and masks of the table in the chat
/// (BR-EXP-E09-47): both come from <see cref="TableBuilder"/>.
/// </summary>
public static class ExportDocuments
{
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    /// <param name="run">The run that asked for the file.</param>
    /// <param name="answer">The query and what is known about it.</param>
    /// <param name="result">All its rows.</param>
    /// <param name="words">Texts of the language of the run.</param>
    /// <param name="language">That language.</param>
    /// <param name="staleAfterDays">For the interpretation line.</param>
    /// <param name="now">Time of the export.</param>
    /// <param name="extras">For docx and pdf: narrative, chart and limits; null for spreadsheets.</param>
    /// <param name="piiUnmasked">
    /// True shows personal data as it is: only when the role policy unmasks it for the caller and the channel allows it
    /// (E15 FR-SEC-005, E10 DR-0131). Else the masks of the chat table.
    /// </param>
    public static ExportDocument Build(
        RunContext run,
        DataAnswer answer,
        ResultReader result,
        LanguageTexts words,
        ReplyLanguage language,
        int staleAfterDays,
        DateTimeOffset now,
        DocumentExtras? extras = null,
        bool piiUnmasked = false)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(words);
        var texts = new NoticeTexts(words.Notices, language);
        var table = new TableBuilder(answer, texts, piiUnmasked);
        var shown = result.Columns.Select(table.ColumnOf).ToList();
        var line = InterpretationBuilder.Build(answer, run.Caller, IndiaTime.DateOf(now), staleAfterDays, words.Interpretation, language);
        var notes = new Dictionary<(int, string), string>();
        foreach (var note in table.NotesOf(result.Columns, result.TotalRows))
        {
            notes.TryAdd((note.Row, note.Column), ExportText.Clean(note.Text));
        }

        var about = new List<(string, string)>
        {
            (texts.Get("export_report"), line.SpecSummary.Title),
            (texts.Get("export_interpretation"), line.Text),
            (texts.Get("export_tier"), words.Interpretation.Get(answer.Spec.Tier switch { 1 => "tier1", 2 => "tier2", _ => "tier3" })),
            (texts.Get("export_period"), answer.Spec.TimeRange is { } period ? texts.Period(period.From, period.To) : ""),
            (texts.Get("export_filters"), answer.Labels.Filters.Count > 0 ? string.Join("; ", answer.Labels.Filters.Select(InterpretationBuilder.FilterText)) : ""),
            (texts.Get("export_company"), run.Caller.Tenant.DisplayName),
            (texts.Get("export_generated"), IndianFormatter.Time(now.UtcDateTime)),
            (texts.Get("export_rows"), IndianFormatter.Number(result.TotalRows)),
            (texts.Get("export_cut"), result.Truncated
                ? $"{texts.Get("export_yes")}. {texts.Fill("export_truncated", ("rows", IndianFormatter.Number(result.TotalRows)))}"
                : texts.Get("export_no")),
            (texts.Get("export_catalogue"), answer.Spec.CatalogueVersion),
            (texts.Get("export_reference"), run.RunId.Value),
        };
        var tier = words.Interpretation.Get(answer.Spec.Tier switch { 1 => "tier1", 2 => "tier2", _ => "tier3" });
        return new(
            ExportText.Clean(line.SpecSummary.Title),
            [.. shown.Select((column, i) => ColumnOf(column, result.Columns[i]))],
            RowsOf(result, shown, notes),
            [.. about.Select(entry => (entry.Item1, ExportText.Clean(entry.Item2)))],
            answer.Spec.Tier == 3 ? words.Interpretation.Get("tier3") : null) // "Generated, not verified" (BR-EXP-E09-06)
        {
            Frame = extras is null ? DocumentFrame.None : FrameOf(run, result, texts, line.Text, tier, language, now, extras),
        };
    }

    /// <summary>
    /// The first rows for the body of an email (E10 BR-DLV-E10-43): the cells of a docx or pdf table, with personal data
    /// masked whatever the role may see.
    /// </summary>
    /// <param name="maxRows">Rows shown at most.</param>
    /// <param name="maxColumns">Columns shown at most; the others are counted.</param>
    public static async Task<ReportPreview> PreviewAsync(
        RunContext run,
        DataAnswer answer,
        ResultReader result,
        LanguageTexts words,
        ReplyLanguage language,
        int staleAfterDays,
        DateTimeOffset now,
        int maxRows,
        int maxColumns,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxColumns);
        var document = Build(run, answer, result, words, language, staleAfterDays, now, extras: null, piiUnmasked: false);
        var shown = Math.Min(document.Columns.Count, maxColumns);
        var figures = new bool[shown];
        var rows = new List<IReadOnlyList<string>>();
        await foreach (var row in document.Rows.WithCancellation(ct))
        {
            if (rows.Count >= maxRows)
            {
                break;
            }

            var cells = new string[shown];
            for (var i = 0; i < shown; i++)
            {
                cells[i] = ExportText.Plain(DocumentCells.TextOf(row[i], document.Columns[i]));
                figures[i] |= DocumentCells.IsFigure(row[i]);
            }

            rows.Add(cells);
        }

        var line = InterpretationBuilder.Build(answer, run.Caller, IndiaTime.DateOf(now), staleAfterDays, words.Interpretation, language);
        return new(
            ExportText.Plain(line.Text),
            [.. document.Columns.Take(shown).Select((column, i) => new PreviewColumn(column.Header, figures[i]))],
            rows,
            document.Columns.Count - shown);
    }

    private static DocumentFrame FrameOf(
        RunContext run, ResultReader result, NoticeTexts texts, string interpretation, string tier, ReplyLanguage language, DateTimeOffset now, DocumentExtras extras)
    {
        var company = ExportText.Plain(run.Caller.Tenant.DisplayName);
        var notes = new List<string>();
        if (result.TotalRows > extras.MaxRows)
        {
            notes.Add(texts.Fill("export_doc_rows", ("shown", IndianFormatter.Number(extras.MaxRows)), ("rows", IndianFormatter.Number(result.TotalRows))));
        }

        if (result.Columns.Count > extras.MaxColumns)
        {
            notes.Add(texts.Fill("export_doc_columns", ("shown", IndianFormatter.Number(extras.MaxColumns)), ("columns", IndianFormatter.Number(result.Columns.Count))));
        }

        if (result.Truncated)
        {
            notes.Add(texts.Fill("export_truncated", ("rows", IndianFormatter.Number(result.TotalRows))));
        }

        return new(
            company,
            ExportText.Plain(texts.Fill("export_subtitle", ("company", company), ("time", IndianFormatter.Time(now.UtcDateTime)))),
            ExportText.Plain(interpretation),
            ExportText.Plain(tier),
            ExportText.Plain(texts.Get("export_page")),
            ExportText.Plain(texts.Fill("export_ref", ("reference", run.RunId.Value))),
            ReplyLanguages.TagOf(language),
            extras.MaxRows,
            extras.MaxColumns)
        {
            GeneratedAt = IndianFormatter.Time(now.UtcDateTime),
            Narrative = extras.Narrative is { } narrative && !string.IsNullOrWhiteSpace(narrative) ? ExportText.Plain(narrative.Trim()) : null,
            Chart = extras.Chart is { } chart ? chart with { AltText = ExportText.Plain(chart.AltText) } : null,
            ChartNote = extras.Chart is null && extras.ChartFailed ? ExportText.Plain(texts.Get("export_chart_unavailable")) : null,
            Notes = notes,
        };
    }

    private static ExportColumn ColumnOf(TableColumn shown, ResultColumn column)
    {
        // Spreadsheets get the base unit in English: a script may read them.
        var label = column.Label;
        var raw = shown.Role != ColumnRole.Measure || column.Unit is not { } unit || label.Contains(unit, StringComparison.OrdinalIgnoreCase)
            ? label
            : $"{label} ({unit})";
        return new(
            ExportText.Clean(shown.Label),
            ExportText.Clean(raw),
            shown.Format,
            shown.Format == ColumnFormat.CurrencyInr ? 2 : shown.Decimals ?? 0,
            shown.DisplayScale);
    }

    private static async IAsyncEnumerable<IReadOnlyList<object?>> RowsOf(
        ResultReader result, List<TableColumn> shown, Dictionary<(int, string), string> notes, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var number = 0;
        await foreach (var row in result.Rows.WithCancellation(ct))
        {
            var cells = new object?[shown.Count];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i] = row[i] is null ? notes.GetValueOrDefault((number, shown[i].Name)) : CellOf(row[i]!, result.Columns[i], shown[i]);
            }

            number++;
            yield return cells;
        }
    }

    private static object CellOf(object value, ResultColumn column, TableColumn shown) => value switch
    {
        _ when shown.Masked => ExportText.Clean(PiiMasker.Mask(column.Kind ?? PiiKind.Other, value) as string ?? PiiMasker.Masked),
        string month when shown.Format == ColumnFormat.Month
            && DateOnly.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) => first,
        string text => ExportText.Clean(text),
        DateTime time => time.Add(India),
        _ => value,
    };
}
