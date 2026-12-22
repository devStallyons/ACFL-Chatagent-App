using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Answers;

/// <summary>What came of the suggestion of the model: a chart, or the reason why there is none.</summary>
/// <param name="Chart">The chart.</param>
/// <param name="Reason">For the audit record, never for the user.</param>
/// <param name="HasTooManyPoints">True when the user should know that a chart was left out.</param>
internal sealed record ChartResult(ChartPart? Chart, string? Reason, bool HasTooManyPoints = false);

/// <summary>
/// Builds a chart from the stored rows (E08 §4.2). The model suggests a kind and columns; every value and every word of the
/// chart is written here.
/// </summary>
internal sealed class ChartBuilder(DataAnswer answer, TableBuilder table, NoticeTexts texts, ChartOptions limits)
{
    private const int MaxTitle = 120;
    private const int MaxAltText = 500;
    private const int MaxMeasures = 3;

    /// <summary>Name the catalogue gives to a column of days.</summary>
    private const string Day = "day";

    /// <param name="wish">The suggestion of the model.</param>
    /// <param name="columns">Columns of the result.</param>
    /// <param name="rows">All stored rows.</param>
    public ChartResult Build(DisplayWish wish, IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows)
    {
        if (wish.Chart == "none" || KindOf(wish.Chart) is not { } kind)
        {
            return new(null, wish.Chart == "none" ? null : "unknown_kind");
        }

        if (rows.Count < 2)
        {
            return new(null, "too_few_rows");
        }

        var fields = columns.Select((column, index) => new ChartField(index, column, table.ColumnOf(column))).ToList();
        var (data, problem) = DataOf(kind, wish, fields);
        if (data is null)
        {
            return new(null, problem);
        }

        if (!data.TryRead(rows))
        {
            return new(null, "repeated_categories");
        }

        return data.Categories.Count < 2 ? new(null, "too_few_categories")
            : data.FirstMeasure().Take(2).Count() < 2 ? new(null, "too_few_values") // the words in the table say why
            : kind == ChartKind.Pie && FindPieProblem(data) is { } wrong ? new(null, wrong)
            : Draw(kind, data);
    }

    private static ChartKind? KindOf(string name) => name switch
    {
        "bar" => ChartKind.Bar,
        "line" => ChartKind.Line,
        "pie" => ChartKind.Pie,
        "stackedBar" => ChartKind.StackedBar,
        _ => null,
    };

    // ---- Columns ----

    /// <summary>Checks the columns (BR-ANS-E08-11, 12). Columns the model has left out are the first that fit.</summary>
    private (ChartData? Data, string? Problem) DataOf(ChartKind kind, DisplayWish wish, List<ChartField> fields)
    {
        if (wish.Y is { Count: > MaxMeasures })
        {
            return (null, "too_many_measures"); // the tool schemas allow 3, and so does the chart event
        }

        if (MeasuresOf(wish, fields) is not { } measures)
        {
            return (null, "y_invalid");
        }

        // A name the result does not have counts as left out; a column of the wrong kind is still no chart.
        var x = (wish.X is null ? null : Find(fields, wish.X))
            ?? fields.Find(field => kind == ChartKind.Line ? field.IsTime : field.CanBeAxis);
        if (x is not { CanBeAxis: true })
        {
            return (null, "x_invalid");
        }

        if (kind == ChartKind.Line && !x.IsTime)
        {
            return (null, "line_without_time");
        }

        var series = wish.Series is not null ? Find(fields, wish.Series)
            : kind == ChartKind.StackedBar ? fields.Find(field => field.CanBeAxis && field != x)
            : null;
        var isSplit = wish.Series is not null || kind == ChartKind.StackedBar;
        if (isSplit && (series is not { CanBeAxis: true } || series == x || kind == ChartKind.Pie || measures.Count > 1))
        {
            return (null, "series_invalid");
        }

        return kind == ChartKind.Pie && measures.Count > 1
            ? (null, "pie_several_measures")
            : (new(x, series, measures, measures.TrueForAll(field => answer.Additive.Contains(field.Name))), null);
    }

    /// <summary>Null when a column is not a figure. One axis has one unit, so measures of another unit stay in the table only.</summary>
    private List<ChartField>? MeasuresOf(DisplayWish wish, List<ChartField> fields)
    {
        // Names the result does not have count as left out (the model guessed a name); a column of the wrong kind is no chart.
        var names = (wish.Y ?? []).Distinct(StringComparer.Ordinal).Where(name => Find(fields, name) is not null).ToList();
        if (names.Count == 0)
        {
            // The metric that was asked for, not the figures it was worked out from.
            var first = fields.Find(field => field.IsFigure && answer.Spec.Metrics.Contains(field.Name)) ?? fields.Find(field => field.IsFigure);
            return first is null ? null : [first];
        }

        var measures = names.Select(name => Find(fields, name)).ToList();
        return measures.TrueForAll(field => field is { IsFigure: true })
            ? [.. measures.OfType<ChartField>().Where(field => field.Column.Unit == measures[0]!.Column.Unit)]
            : null;
    }

    private static ChartField? Find(List<ChartField> fields, string name) => fields.Find(field => field.Name == name);

    private static string? FindPieProblem(ChartData data)
    {
        var values = data.FirstMeasure().ToList();
        return values.Exists(value => value < 0) ? "pie_negative_values"
            : !data.IsAdditive ? "pie_not_additive"
            : values.Sum() == 0 ? "pie_empty"
            : null;
    }

    // ---- Drawing ----

    private ChartResult Draw(ChartKind kind, ChartData data)
    {
        // Days keep their order and cannot be put together as "Other": too many bars over time become a line.
        var isOverTime = data.X.IsTime && kind != ChartKind.Pie;
        if (isOverTime && kind != ChartKind.Line && data.Categories.Count > limits.MaxCategories)
        {
            kind = ChartKind.Line;
        }

        if (kind == ChartKind.Line && (data.SeriesKeys.Count > limits.MaxSeries || data.Points > limits.MaxPoints))
        {
            return new(null, "too_many_points", HasTooManyPoints: true);
        }

        var entries = data.Categories.Count; // with rows, not the gaps of a line
        OtherBucket? other = null;
        var (shown, all) = (0, 0);
        if (isOverTime)
        {
            data.SortByTime();
            if (kind == ChartKind.Line)
            {
                data.FillTime(limits.MaxPoints);
            }
        }
        else
        {
            data.SortBySize();
            var max = kind == ChartKind.Pie ? limits.MaxSlices : limits.MaxCategories;
            if (data.Categories.Count > max)
            {
                (shown, all) = (max, data.Categories.Count);
                other = data.LimitCategories(max, texts.Get("other"));
            }
        }

        entries = Math.Min(entries, data.Categories.Count);
        var maxSeries = kind == ChartKind.StackedBar ? limits.MaxStacks : limits.MaxSeries;
        if (data.SeriesKeys.Count > maxSeries)
        {
            (shown, all) = all > 0 ? (shown, all) : (maxSeries, data.SeriesKeys.Count);
            data.LimitSeries(maxSeries, texts.Get("other"));
        }

        var title = TitleOf(data, all > 0 && !data.IsAdditive
            ? " " + texts.Fill("chart_top", ("shown", IndianFormatter.Number(shown)), ("count", IndianFormatter.Number(all)))
            : "");
        var axis = !isOverTime ? ChartAxisType.Category : data.X.Shown.Type == ColumnType.Month ? ChartAxisType.Month : ChartAxisType.Date;

        // One axis has one scale: the largest of its measures.
        var scale = data.Measures.Min(measure => measure.Shown.DisplayScale);
        return new(
            new(
                "ch_" + Crockford32.Random(26), answer.View.ResultHandle, kind, title,
                new(data.X.Name, data.X.Label, axis, data.CategoryLabels(iso: isOverTime)),
                [.. data.Measures.Select(measure => MeasureOf(measure, scale))], data.ToSeries(), other, AltTextOf(kind, data, title, entries)),
            null);
    }

    private ChartMeasure MeasureOf(ChartField field, DisplayScale? scale) => new(
        field.Name,
        field.Column.Unit is { } unit ? table.WithUnit(field.Label, unit, scale) : field.Label,
        field.Shown.Format,
        field.Column.Unit,
        scale)
    {
        Decimals = scale switch { null => field.Shown.Decimals, DisplayScale.INR => 0, _ => 2 },
    };

    // ---- Texts ----

    private string TitleOf(ChartData data, string suffix)
    {
        var measure = string.Join(", ", data.Measures.Select(field => field.Label));
        var title = data.Series is { } series
            ? texts.Fill("chart_title_series", ("measure", measure), ("x", data.X.Label), ("series", series.Label))
            : texts.Fill("chart_title", ("measure", measure), ("x", data.X.Label));
        // The axis of a chart by day says itself which days it shows. A week or month is only named by its first day.
        var covered = answer.Covered;
        var period = covered is not null && data.X.Name == Day ? data.Days ?? covered : covered;
        if (period is not null)
        {
            title += ", " + texts.Period(period.From, period.To);
        }

        return SafeText.Cut(title, MaxTitle - suffix.Length) + suffix;
    }

    private string AltTextOf(ChartKind kind, ChartData data, string title, int entries)
    {
        var head = texts.Fill(
            kind switch { ChartKind.Bar => "chart_bar", ChartKind.Line => "chart_line", ChartKind.Pie => "chart_pie", _ => "chart_stackedBar" }, ("title", title));
        if (data.Marks() is not { Length: > 0 } marks)
        {
            return SafeText.Cut(head, MaxAltText);
        }

        // Money in the one scale of the axis, as on the chart (BR-ANS-E08-44).
        var shown = data.Measures[0].Shown with { DisplayScale = data.Measures.Min(measure => measure.Shown.DisplayScale) };
        var total = data.Total();
        var rest = texts.Fill(
            total is null ? "chart_points" : "chart_points_total",
            ("count", IndianFormatter.Number(entries)),
            ("high", marks[0].Label), ("highValue", TextOf(marks[0].Value, shown)),
            ("low", marks[^1].Label), ("lowValue", TextOf(marks[^1].Value, shown)),
            ("total", total is { } sum ? TextOf(sum, shown) : ""));
        return SafeText.Cut($"{head} {rest}", MaxAltText);
    }

    private string TextOf(decimal value, TableColumn column) => column.Format switch
    {
        ColumnFormat.CurrencyInr => column.DisplayScale is { } scale ? IndianFormatter.Money(value, scale, texts.Language) : IndianFormatter.Money(value, texts.Language),
        ColumnFormat.Percent => IndianFormatter.Percent(value * 100),
        ColumnFormat.WholeNumber => WithUnit(IndianFormatter.Number(value), column.Unit),
        _ => WithUnit(IndianFormatter.Number(value, 2), column.Unit),
    };

    private string WithUnit(string text, string? unit) => unit is null ? text : $"{text} {IndianFormatter.UnitOf(unit, null, texts.Language)}";
}
