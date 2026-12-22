using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// Draws a chart of the composer (E08 §5.3) as SVG of 1200 × 675 CSS pixels (BR-EXP-E09-24): white background, Noto fonts,
/// one scale for the value axis with its unit in the axis title, labels in Indian format. Every value and word comes from
/// the chart part; nothing is loaded and no script runs.
/// </summary>
internal static class ChartSvg
{
    public const int Width = 1200;
    public const int Height = 675;

    private const string Font = "'Noto Sans', 'Noto Sans Devanagari', sans-serif";
    private const int Left = 120;
    private const int Right = 40;
    private const int Top = 70;
    private const int MaxLabeled = 15;

    private static readonly string[] Palette = ["#2F6EBA", "#E07B39", "#3A9D5D", "#C9474E", "#8064A2", "#4BACC6", "#B8860B", "#7F7F7F", "#D46FA6", "#5B9BD5", "#70AD47", "#A5A5A5"];

    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    /// <summary>The page that Chromium takes a picture of.</summary>
    public static string Page(ChartPart chart, ReplyLanguage language) =>
        $"""<!DOCTYPE html><html><head><meta charset="utf-8"><style>html,body{"{"}margin:0;padding:0;background:#fff{"}"}</style></head><body>{Draw(chart, language)}</body></html>""";

    public static string Draw(ChartPart chart, ReplyLanguage language)
    {
        ArgumentNullException.ThrowIfNull(chart);
        var svg = new StringBuilder(16_384);
        svg.Append(Invariant($"""<svg xmlns="http://www.w3.org/2000/svg" width="{Width}" height="{Height}" viewBox="0 0 {Width} {Height}" font-family="{Font}">"""));
        svg.Append(Invariant($"""<rect width="{Width}" height="{Height}" fill="#ffffff"/>"""));
        Text(svg, Width / 2, 38, chart.Title, 24, "middle", bold: true);
        if (chart.Kind == ChartKind.Pie)
        {
            DrawPie(svg, chart, language);
        }
        else
        {
            DrawAxes(svg, chart, language);
        }

        return svg.Append("</svg>").ToString();
    }

    /// <summary>A figure as the axis shows it: in the scale of the measure, without the unit, which the axis title names.</summary>
    public static string Label(decimal value, ChartMeasure measure)
    {
        ArgumentNullException.ThrowIfNull(measure);
        return measure.Format switch
        {
            ColumnFormat.Percent => IndianFormatter.Percent(value * 100), // a ratio on the wire
            ColumnFormat.CurrencyInr => IndianFormatter.Number(value / DivisorOf(measure.DisplayScale), measure.DisplayScale is DisplayScale.Cr or DisplayScale.Lakh ? 2 : 0),
            _ => IndianFormatter.Number(value, measure.Decimals ?? 0),
        };
    }

    /// <summary>A figure on its mark: money with the sign and the scale of the axis, for example <c>₹ 10.56 Cr</c>.</summary>
    public static string ValueLabel(decimal value, ChartMeasure measure, ReplyLanguage language)
    {
        ArgumentNullException.ThrowIfNull(measure);
        return measure.Format == ColumnFormat.CurrencyInr ? IndianFormatter.Money(value, measure.DisplayScale ?? DisplayScale.INR, language) : Label(value, measure);
    }

    private static void DrawAxes(StringBuilder svg, ChartPart chart, ReplyLanguage language)
    {
        var measure = chart.Y[0];
        var categories = CategoriesOf(chart);
        var series = chart.Series;
        var stacked = chart.Kind == ChartKind.StackedBar;
        var legend = series.Count > 1;
        var rotate = categories.Count > 8;
        var bottom = Height - (rotate ? 150 : 90) - (legend ? 30 : 0);
        var plotWidth = Width - Left - Right;
        var plotHeight = bottom - Top;

        var values = stacked
            ? Enumerable.Range(0, categories.Count).SelectMany(i => new[]
            {
                series.Sum(s => Math.Max(0, s.Data.ElementAtOrDefault(i) ?? 0)),
                series.Sum(s => Math.Min(0, s.Data.ElementAtOrDefault(i) ?? 0)),
            })
            : series.SelectMany(s => s.Data).OfType<decimal>();
        var (low, high, step) = Ticks(values.DefaultIfEmpty(0).Min(), values.DefaultIfEmpty(0).Max());
        double Y(decimal value) => bottom - ((double)((value - low) / (high - low)) * plotHeight);

        // Grid, ticks and the axis title with the unit (for example "Activation value (₹ Cr)").
        for (var tick = low; tick <= high; tick += step)
        {
            var y = Y(tick);
            svg.Append(Invariant($"""<line x1="{Left}" y1="{y:0.#}" x2="{Width - Right}" y2="{y:0.#}" stroke="#E0E0E0"/>"""));
            Text(svg, Left - 10, y + 5, Label(tick, measure), 14, "end");
        }

        svg.Append(Invariant($"""<line x1="{Left}" y1="{Y(Math.Max(low, Math.Min(0, high))):0.#}" x2="{Width - Right}" y2="{Y(Math.Max(low, Math.Min(0, high))):0.#}" stroke="#808080"/>"""));
        svg.Append(Invariant($"""<text x="24" y="{Top + (plotHeight / 2)}" font-size="15" fill="#404040" text-anchor="middle" transform="rotate(-90 24 {Top + (plotHeight / 2)})">{Encode(AxisTitle(measure, language))}</text>"""));

        var band = (double)plotWidth / Math.Max(1, categories.Count);
        for (var i = 0; i < categories.Count; i++)
        {
            var x = Left + (band * (i + 0.5));
            if (rotate)
            {
                svg.Append(Invariant($"""<text x="{x:0.#}" y="{bottom + 16}" font-size="13" fill="#404040" text-anchor="end" transform="rotate(-40 {x:0.#} {bottom + 16})">{Encode(categories[i])}</text>"""));
            }
            else
            {
                Text(svg, x, bottom + 24, categories[i], 14, "middle");
            }
        }

        if (chart.Kind == ChartKind.Line)
        {
            DrawLines(svg, series, categories.Count, band, Y);
        }
        else
        {
            DrawBars(svg, series, measure, language, categories.Count, band, stacked, Y);
        }

        if (legend)
        {
            DrawLegend(svg, series.Select(s => s.Label).ToList(), Height - 30);
        }
    }

    private static void DrawBars(
        StringBuilder svg, IReadOnlyList<ChartSeries> series, ChartMeasure measure, ReplyLanguage language, int count, double band, bool stacked, Func<decimal, double> y)
    {
        var groups = stacked ? 1 : series.Count;
        var width = band * 0.7 / groups;
        var labels = !stacked && series.Count == 1 && count <= MaxLabeled;
        for (var i = 0; i < count; i++)
        {
            decimal up = 0, down = 0;
            for (var s = 0; s < series.Count; s++)
            {
                if (series[s].Data.ElementAtOrDefault(i) is not { } value)
                {
                    continue;
                }

                var x = Left + (band * i) + (band * 0.15) + (stacked ? 0 : width * s);
                double from, to;
                if (stacked)
                {
                    var start = value >= 0 ? up : down;
                    (from, to) = (y(start), y(start + value));
                    if (value >= 0)
                    {
                        up += value;
                    }
                    else
                    {
                        down += value;
                    }
                }
                else
                {
                    (from, to) = (y(0), y(value));
                }

                var (top, height) = (Math.Min(from, to), Math.Abs(from - to));
                svg.Append(Invariant($"""<rect x="{x:0.#}" y="{top:0.#}" width="{width:0.#}" height="{Math.Max(height, 0.5):0.#}" fill="{Palette[s % Palette.Length]}"/>"""));
                if (labels)
                {
                    Text(svg, x + (width / 2), value >= 0 ? top - 6 : top + height + 16, ValueLabel(value, measure, language), 13, "middle");
                }
            }
        }
    }

    private static void DrawLines(StringBuilder svg, IReadOnlyList<ChartSeries> series, int count, double band, Func<decimal, double> y)
    {
        for (var s = 0; s < series.Count; s++)
        {
            var color = Palette[s % Palette.Length];
            var path = new StringBuilder();
            var pen = 'M';
            for (var i = 0; i < count; i++)
            {
                if (series[s].Data.ElementAtOrDefault(i) is not { } value)
                {
                    pen = 'M'; // a gap stays a gap
                    continue;
                }

                var (x, top) = (Left + (band * (i + 0.5)), y(value));
                path.Append(Invariant($"{pen}{x:0.#} {top:0.#} "));
                pen = 'L';
                svg.Append(Invariant($"""<circle cx="{x:0.#}" cy="{top:0.#}" r="4" fill="{color}"/>"""));
            }

            svg.Append(Invariant($"""<path d="{path.ToString().Trim()}" fill="none" stroke="{color}" stroke-width="3"/>"""));
        }
    }

    private static void DrawPie(StringBuilder svg, ChartPart chart, ReplyLanguage language)
    {
        var measure = chart.Y[0];
        var categories = CategoriesOf(chart);
        var data = chart.Series[0].Data;
        var total = data.OfType<decimal>().Where(value => value > 0).Sum();
        const double cx = 420, cy = 370, r = 250;
        var angle = -Math.PI / 2;
        var legend = new List<string>();
        for (var i = 0; i < categories.Count; i++)
        {
            if (data.ElementAtOrDefault(i) is not { } value || value <= 0 || total == 0)
            {
                continue;
            }

            var sweep = (double)(value / total) * 2 * Math.PI;
            var color = Palette[legend.Count % Palette.Length];
            if (sweep >= (2 * Math.PI) - 1e-9)
            {
                svg.Append(Invariant($"""<circle cx="{cx}" cy="{cy}" r="{r}" fill="{color}"/>"""));
            }
            else
            {
                var (x1, y1) = (cx + (r * Math.Cos(angle)), cy + (r * Math.Sin(angle)));
                var (x2, y2) = (cx + (r * Math.Cos(angle + sweep)), cy + (r * Math.Sin(angle + sweep)));
                svg.Append(Invariant($"""<path d="M{cx} {cy} L{x1:0.##} {y1:0.##} A{r} {r} 0 {(sweep > Math.PI ? 1 : 0)} 1 {x2:0.##} {y2:0.##} Z" fill="{color}" stroke="#fff" stroke-width="2"/>"""));
            }

            angle += sweep;
            legend.Add($"{categories[i]}: {Label(value, measure)} ({IndianFormatter.Percent(value * 100 / total)})");
        }

        for (var i = 0; i < legend.Count; i++)
        {
            var y = 120 + (i * 34);
            svg.Append(Invariant($"""<rect x="720" y="{y - 14}" width="18" height="18" fill="{Palette[i % Palette.Length]}"/>"""));
            Text(svg, 748, y, legend[i], 16, "start");
        }

        Text(svg, 720, 90, AxisTitle(measure, language), 15, "start");
    }

    private static void DrawLegend(StringBuilder svg, List<string> labels, int y)
    {
        var x = Left;
        for (var i = 0; i < labels.Count; i++)
        {
            var label = labels[i].Length > 24 ? labels[i][..23] + "…" : labels[i];
            svg.Append(Invariant($"""<rect x="{x}" y="{y - 12}" width="14" height="14" fill="{Palette[i % Palette.Length]}"/>"""));
            Text(svg, x + 20, y, label, 13, "start");
            x += 40 + (label.Length * 8);
        }
    }

    /// <summary>Days and months come in ISO form on a time axis.</summary>
    private static List<string> CategoriesOf(ChartPart chart) => [.. chart.X.Values.Select(value => chart.X.Type switch
    {
        ChartAxisType.Date when DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) => IndianFormatter.Date(day),
        ChartAxisType.Month when DateOnly.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month) => IndianFormatter.Month(month),
        _ => value,
    })];

    /// <summary>The label of the measure, which names its unit and scale; for money without one, the unit is added.</summary>
    private static string AxisTitle(ChartMeasure measure, ReplyLanguage language) =>
        measure.Unit is { } unit && !measure.Label.Contains('(', StringComparison.Ordinal)
            ? $"{measure.Label} ({IndianFormatter.UnitOf(unit, measure.DisplayScale, language)})"
            : measure.Label;

    private static decimal DivisorOf(DisplayScale? scale) => scale switch { DisplayScale.Cr => 10_000_000, DisplayScale.Lakh => 100_000, _ => 1 };

    /// <summary>Round ticks from below the smallest to above the largest value, zero included.</summary>
    private static (decimal Low, decimal High, decimal Step) Ticks(decimal min, decimal max)
    {
        (min, max) = (Math.Min(0, min), Math.Max(0, max));
        if (min == max)
        {
            max = min + 1;
        }

        var raw = (double)(max - min) / 5;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = (decimal)(new[] { 1, 2, 2.5, 5, 10 }.Select(f => f * magnitude).First(s => s >= raw));
        return (Math.Floor(min / step) * step, Math.Ceiling(max / step) * step, step);
    }

    private static void Text(StringBuilder svg, double x, double y, string text, int size, string anchor, bool bold = false) =>
        svg.Append(Invariant($"""<text x="{x:0.#}" y="{y:0.#}" font-size="{size}" fill="#262626" text-anchor="{anchor}"{(bold ? " font-weight=\"bold\"" : "")}>{Encode(text)}</text>"""));

    private static string Encode(string text) => Encoder.Encode(text);

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);
}
