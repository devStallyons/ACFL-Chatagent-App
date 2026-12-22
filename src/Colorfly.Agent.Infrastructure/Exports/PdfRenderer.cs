using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// PDF through Chromium (BR-EXP-E09-23): an HTML page with the blocks of the docx file, printed on A4 with margins of
/// 15 mm, landscape above 6 columns. Header on every page: company, title and the Tier 3 label; footer: page X of Y, the
/// time in India and the reference. Noto Sans and Noto Sans Devanagari from the image are embedded by Chromium. Every value
/// is HTML-encoded; the page runs no script and loads nothing (<see cref="ChromiumBrowser"/>).
/// </summary>
internal sealed class PdfRenderer(ChromiumBrowser browser, IOptions<ExportOptions> options) : IFileRenderer
{
    private const int PortraitColumns = 6;

    public FileFormat Format => FileFormat.Pdf;

    public async Task<int> RenderAsync(ExportDocument document, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        var frame = document.Frame;
        var columns = document.Columns.Take(frame.MaxColumns).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        await foreach (var row in document.Rows.WithCancellation(ct))
        {
            if (rows.Count == frame.MaxRows)
            {
                break;
            }

            rows.Add(row);
        }

        var landscape = columns.Count > PortraitColumns;
        var html = PdfPage.Body(document, columns, rows);
        var pdf = await browser.RenderAsync(
            landscape ? (1123, 794) : (794, 1123), // A4 at 96 dpi
            1,
            async page =>
            {
                await page.SetContentAsync(html, new() { WaitUntil = WaitUntilState.Load });
                return await page.PdfAsync(new()
                {
                    Format = "A4",
                    Landscape = landscape,
                    PrintBackground = true,
                    DisplayHeaderFooter = true,
                    HeaderTemplate = PdfPage.Header(document),
                    FooterTemplate = PdfPage.Footer(frame),
                    Margin = new() { Top = "15mm", Bottom = "15mm", Left = "15mm", Right = "15mm" },
                    Tagged = true,
                });
            },
            TimeSpan.FromSeconds(options.Value.PdfRenderTimeoutSeconds),
            ct);
        await output.WriteAsync(pdf, ct);
        return rows.Count;
    }
}

/// <summary>The HTML of a pdf file. Every text goes through the encoder; nothing refers to anything outside the page.</summary>
internal static class PdfPage
{
    private const string Font = "'Noto Sans', 'Noto Sans Devanagari', sans-serif";

    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    private static readonly string Style = $$"""
        html, body { margin: 0; padding: 0; font-family: {{Font}}; font-size: 9.5pt; color: #262626; }
        h1 { font-size: 18pt; margin: 0 0 4pt 0; }
        p { margin: 0 0 6pt 0; }
        .subtitle { color: #595959; }
        .chart { margin: 6pt 0 10pt 0; }
        .chart img { width: 100%; height: auto; display: block; }
        table { width: 100%; border-collapse: collapse; margin-top: 6pt; }
        thead { display: table-header-group; }
        tr { break-inside: avoid; page-break-inside: avoid; }
        th { background: #D9D9D9; font-weight: bold; text-align: left; }
        th, td { border: 0.5pt solid #BFBFBF; padding: 2pt 4pt; vertical-align: top; }
        tbody tr:nth-child(even) td { background: #F2F2F2; }
        td.n { text-align: right; white-space: nowrap; }
        .note { margin-top: 8pt; color: #404040; }
        """;

    public static string Body(ExportDocument document, IReadOnlyList<ExportColumn> columns, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        ArgumentNullException.ThrowIfNull(document);
        var frame = document.Frame;
        var html = new StringBuilder(32_768);
        html.Append("<!DOCTYPE html><html lang=\"").Append(Encode(frame.Language)).Append("\"><head><meta charset=\"utf-8\"><title>")
            .Append(Encode(document.Title)).Append("</title><style>").Append(Style).Append("</style></head><body>");
        html.Append("<h1>").Append(Encode(document.Title)).Append("</h1>");
        html.Append("<p class=\"subtitle\">").Append(Encode(frame.Subtitle)).Append("</p>");
        html.Append("<p class=\"interpretation\">");
        if (frame.TierLabel.Length > 0 && frame.Interpretation.EndsWith(frame.TierLabel, StringComparison.Ordinal))
        {
            html.Append(Encode(frame.Interpretation[..^frame.TierLabel.Length])).Append("<b>").Append(Encode(frame.TierLabel)).Append("</b>");
        }
        else
        {
            html.Append(Encode(frame.Interpretation)).Append(" <b>").Append(Encode(frame.TierLabel)).Append("</b>");
        }

        html.Append("</p>");
        if (frame.Narrative is { } narrative)
        {
            foreach (var line in narrative.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                html.Append("<p class=\"narrative\">").Append(Encode(line)).Append("</p>");
            }
        }

        if (frame.Chart is { } chart)
        {
            html.Append("<div class=\"chart\"><img alt=\"").Append(Encode(chart.AltText)).Append("\" src=\"data:image/png;base64,")
                .Append(Convert.ToBase64String(chart.Png)).Append("\"></div>");
        }
        else if (frame.ChartNote is { } note)
        {
            html.Append("<p class=\"note\">").Append(Encode(note)).Append("</p>");
        }

        html.Append("<table><thead><tr>");
        foreach (var column in columns)
        {
            html.Append("<th>").Append(Encode(column.Header)).Append("</th>");
        }

        html.Append("</tr></thead><tbody>");
        foreach (var row in rows)
        {
            html.Append("<tr>");
            for (var c = 0; c < columns.Count; c++)
            {
                var value = c < row.Count ? row[c] : null;
                html.Append(DocumentCells.IsFigure(value) ? "<td class=\"n\">" : "<td>").Append(Encode(DocumentCells.TextOf(value, columns[c]))).Append("</td>");
            }

            html.Append("</tr>");
        }

        html.Append("</tbody></table>");
        foreach (var note in frame.Notes)
        {
            html.Append("<p class=\"note\">").Append(Encode(note)).Append("</p>");
        }

        return html.Append("</body></html>").ToString();
    }

    /// <summary>Company and title, and the Tier 3 label in bold. The header has no style of the page: it needs its own.</summary>
    public static string Header(ExportDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var warning = document.Warning is { } label ? $"<span style=\"font-weight:bold\">{Encode(label)}</span>" : "<span></span>";
        return Line($"<span>{Encode(document.Frame.Company)} · {Encode(document.Title)}</span>{warning}");
    }

    /// <summary>Page X of Y, with the numbers that Chromium puts into the classes pageNumber and totalPages.</summary>
    public static string Footer(DocumentFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var page = Encode(frame.PageTemplate)
            .Replace(Encode("{pages}"), "<span class=\"totalPages\"></span>", StringComparison.Ordinal)
            .Replace(Encode("{page}"), "<span class=\"pageNumber\"></span>", StringComparison.Ordinal);
        return Line($"<span>{page}</span><span>{Encode(frame.GeneratedAt)}</span><span>{Encode(frame.ReferenceLine)}</span>");
    }

    private static string Line(string content) =>
        $"<div style=\"font-family:{Font};font-size:8pt;color:#595959;width:100%;margin:0 15mm;display:flex;justify-content:space-between;gap:8mm\">{content}</div>";

    private static string Encode(string text) => Encoder.Encode(text);
}
