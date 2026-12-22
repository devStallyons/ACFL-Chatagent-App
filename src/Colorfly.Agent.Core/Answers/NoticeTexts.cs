using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Answers;

/// <summary>The fixed texts around an answer in one language, from <c>prompts/notices.*.yaml</c> (E08 §7).</summary>
public sealed class NoticeTexts(TextTemplates texts, ReplyLanguage language)
{
    /// <summary>Starts the keys of the names of datasets.</summary>
    public const string DatasetPrefix = "dataset_";

    private const int MaxCellNote = 80;

    /// <summary>The texts every language file must have. Names of datasets are optional.</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "number_check", "tier3", "truncated", "inline_limit", "values_as_text",
        "empty", "empty_plain", "not_loaded", "newest_data", "period",
        "no_target", "no_base", "no_base_plain", "no_sales", "no_sales_plain", "no_sales_30_days", "no_target_text",
        "other", "chart_title", "chart_title_series", "chart_top", "chart_bar", "chart_line", "chart_pie", "chart_stackedBar", "chart_points",
        "chart_points_total", "chart_skipped",
        "export_ready", "export_truncated", "export_report", "export_interpretation", "export_tier", "export_period", "export_filters",
        "export_company", "export_generated", "export_rows", "export_cut", "export_yes", "export_no", "export_catalogue", "export_reference",
        "export_subtitle", "export_doc_rows", "export_doc_columns", "export_chart_unavailable", "export_page", "export_ref",
        "explain_none", "explain_report", "explain_metrics", "explain_metric", "explain_metric_unit", "explain_grouping", "explain_filters",
        "explain_sql", "sql_hidden",
        "export_large", "export_large_more", "export_queued", "export_later", "export_failed",
    ];

    public ReplyLanguage Language { get; } = language;

    public string Get(string key) => texts.Get(key);

    public string Fill(string key, params ReadOnlySpan<(string Name, string Value)> values) => texts.Fill(key, values);

    /// <summary>Explicit days, so that nobody has to know what "month to date" stood for (BR-ANS-E08-50).</summary>
    public string Period(DateOnly from, DateOnly to) =>
        from == to ? IndianFormatter.Date(from) : Fill("period", ("from", IndianFormatter.Date(from)), ("to", IndianFormatter.Date(to)));

    /// <summary>For example "No secondary data loaded for 01-Dec-2026 to 10-Dec-2026."</summary>
    public string NotLoaded(NotLoaded missing)
    {
        ArgumentNullException.ThrowIfNull(missing);
        var name = DatasetPrefix + missing.Dataset;
        return Fill(
            "not_loaded",
            ("dataset", texts.Has(name) ? Get(name) : missing.Dataset.Replace('_', ' ')),
            ("period", Period(missing.Days.From, missing.Days.To)));
    }

    /// <summary>For example "The newest secondary data is from 27-Oct-2026."; empty when the dataset has no day at all.</summary>
    public string NewestData(NotLoaded missing)
    {
        ArgumentNullException.ThrowIfNull(missing);
        var name = DatasetPrefix + missing.Dataset;
        return missing.NewestDay is { } day
            ? Fill("newest_data", ("dataset", texts.Has(name) ? Get(name) : missing.Dataset.Replace('_', ' ')), ("day", IndianFormatter.Date(day)))
            : "";
    }

    /// <summary>Words for a cell that has no base (BR-ANS-E08-47).</summary>
    /// <param name="zero">Column, reason and days.</param>
    /// <param name="isStockCover">The base is then always the sell-out of 30 days.</param>
    public (CellNoteReason Reason, string Text) ZeroBase(ZeroBase zero, bool isStockCover)
    {
        ArgumentNullException.ThrowIfNull(zero);
        var reason = zero.Reason switch
        {
            "no_target" => CellNoteReason.NoTarget,
            "no_sales" => CellNoteReason.NoSales,
            _ => CellNoteReason.NoBase,
        };
        var key = reason switch
        {
            CellNoteReason.NoTarget => "no_target",
            CellNoteReason.NoSales when isStockCover => "no_sales_30_days",
            CellNoteReason.NoSales => "no_sales",
            _ => "no_base",
        };
        var text = key is "no_target" or "no_sales_30_days" ? Get(key)
            : zero.Days is { } days ? Fill(key, ("period", Period(days.From, days.To)))
            : Get(key + "_plain");
        return (reason, CellText(text));
    }

    /// <summary>The sentence as it fits into a cell: without the full stop.</summary>
    public static string CellText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SafeText.Cut(text.TrimEnd('.', '।'), MaxCellNote);
    }
}
