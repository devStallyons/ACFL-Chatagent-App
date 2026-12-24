using System.Globalization;
using System.Net;
using System.Text;
using Colorfly.Agent.Core.Exports;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>
/// The first rows of a report in the body of an email (BR-DLV-E10-43): an HTML table with inline styles, which mail
/// programs keep, and the same rows as aligned text for the text part. Every cell and header is escaped here.
/// </summary>
internal static class EmailTable
{
    private const string Cell = "padding:8px;border-bottom:1px solid #eef0f3;color:#111827";

    /// <summary>A text cell up to this length is not broken: on a phone a code would break at its hyphen.</summary>
    private const int ShortCell = 14;

    public static string Html(ReportPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var html = new StringBuilder();
        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse;font-size:13px;line-height:18px\">");
        html.Append("<tr>");
        foreach (var column in preview.Columns)
        {
            html.Append(CultureInfo.InvariantCulture, $"<th style=\"padding:8px;text-align:{SideOf(column)};background:#f3f4f6;color:#374151;font-weight:bold;border-bottom:1px solid #e5e7eb\">{Escape(column.Header)}</th>");
        }

        html.Append("</tr>");
        foreach (var row in preview.Rows)
        {
            html.Append("<tr>");
            for (var i = 0; i < preview.Columns.Count; i++)
            {
                var column = preview.Columns[i];
                var text = i < row.Count ? row[i] : "";
                var wrap = column.IsFigure || text.Length <= ShortCell ? ";white-space:nowrap" : ""; // codes such as ASM-T01 stay whole
                html.Append(CultureInfo.InvariantCulture, $"<td style=\"{Cell};text-align:{SideOf(column)}{wrap}\">{Escape(text)}</td>");
            }

            html.Append("</tr>");
        }

        return html.Append("</table>").ToString();
    }

    /// <summary>Columns padded to their widest cell, figures on the right.</summary>
    public static string Text(ReportPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var widths = preview.Columns.Select((column, i) => preview.Rows.Select(row => i < row.Count ? row[i].Length : 0).Prepend(column.Header.Length).Max()).ToArray();
        var lines = new List<string>
        {
            Line(preview.Columns.Select(column => column.Header).ToList()),
            string.Join("  ", widths.Select(width => new string('-', width))),
        };
        lines.AddRange(preview.Rows.Select(Line));
        return string.Join('\n', lines);

        string Line(IReadOnlyList<string> cells) => string.Join(
            "  ",
            preview.Columns.Select((column, i) => i < cells.Count ? cells[i] : "").Select((cell, i) => preview.Columns[i].IsFigure ? cell.PadLeft(widths[i]) : cell.PadRight(widths[i]))).TrimEnd();
    }

    /// <summary>Text for HTML with its line breaks kept.</summary>
    public static string Lines(string text) => Escape(text.ReplaceLineEndings("\n")).Replace("\n", "<br>", StringComparison.Ordinal);

    private static string SideOf(PreviewColumn column) => column.IsFigure ? "right" : "left";

    private static string Escape(string text) => WebUtility.HtmlEncode(text);
}
