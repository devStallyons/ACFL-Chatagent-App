using ClosedXML.Excel;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// Excel workbook with typed cells (BR-EXP-E09-20): the sheet "Data" to calculate with, and "About" to know what it is.
/// No formulas, macros or links.
/// </summary>
internal sealed class XlsxRenderer : IFileRenderer
{
    private const int RowsForWidth = 1_000;
    private const int MinWidth = 8;
    private const int MaxWidth = 60;

    /// <summary>A double keeps 15 digits; a longer number would change without a word.</summary>
    private const decimal MaxNumber = 999_999_999_999_999;

    private const string DateFormat = "dd-mmm-yyyy";

    public FileFormat Format => FileFormat.Xlsx;

    public async Task<int> RenderAsync(ExportDocument document, Stream output, CancellationToken ct)
    {
        using var workbook = new XLWorkbook();
        workbook.Properties.Title = document.Title;
        workbook.Properties.Author = "Colorfly AI Reporting Agent";
        var count = await AddDataAsync(workbook.AddWorksheet("Data"), document, ct);
        AddAbout(workbook.AddWorksheet("About"), document);
        await Task.Run(() => workbook.SaveAs(output), ct); // it has no token of its own; the stream stops it
        return count;
    }

    private static async Task<int> AddDataAsync(IXLWorksheet sheet, ExportDocument document, CancellationToken ct)
    {
        var columns = document.Columns;
        for (var i = 0; i < columns.Count; i++)
        {
            SetText(sheet.Cell(1, i + 1), columns[i].Header);
            if (FormatOf(columns[i]) is { } format)
            {
                sheet.Column(i + 1).Style.NumberFormat.Format = format;
            }
        }

        var header = sheet.Range(1, 1, 1, columns.Count).Style;
        header.Font.Bold = true;
        header.Fill.BackgroundColor = XLColor.FromHtml("#F2F2F2");
        header.Border.BottomBorder = XLBorderStyleValues.Thin;
        header.NumberFormat.Format = "@";

        var row = 1;
        await foreach (var values in document.Rows.WithCancellation(ct))
        {
            row++;
            for (var i = 0; i < columns.Count; i++)
            {
                if (values[i] is { } value)
                {
                    Write(sheet.Cell(row, i + 1), value, columns[i]);
                }
            }
        }

        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, row, columns.Count).SetAutoFilter();
        sheet.Columns(1, columns.Count).AdjustToContents(1, Math.Min(row, RowsForWidth + 1), MinWidth, MaxWidth);
        if (document.Warning is { } warning)
        {
            sheet.PageSetup.Header.Center.AddText(warning);
        }

        return row - 1;
    }

    private static void Write(IXLCell cell, object value, ExportColumn column)
    {
        switch (value)
        {
            case string text:
                SetText(cell, text);
                break;
            case bool flag:
                cell.SetValue(flag);
                break;
            case DateOnly day:
                cell.SetValue(day.ToDateTime(TimeOnly.MinValue));
                break;
            case DateTime time:
                cell.SetValue(time);
                break;
            case long or decimal:
                var number = Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
                if (Math.Abs(number) > MaxNumber)
                {
                    cell.SetValue(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    // 12.5 for 12.5 % is 0.125 in Excel.
                    cell.SetValue(column.Format == ColumnFormat.Percent ? number / 100 : number / column.Divisor);
                }

                break;
            default:
                throw new InvalidOperationException($"A cell cannot hold a {value.GetType().Name}.");
        }
    }

    private static void AddAbout(IXLWorksheet sheet, ExportDocument document)
    {
        for (var i = 0; i < document.About.Count; i++)
        {
            SetText(sheet.Cell(i + 1, 1), document.About[i].Item).Style.Font.Bold = true;
            SetText(sheet.Cell(i + 1, 2), document.About[i].Value).Style.Alignment.WrapText = true;
        }

        sheet.Column(1).AdjustToContents(MinWidth, MaxWidth);
        sheet.Column(2).Width = MaxWidth;
        sheet.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
    }

    /// <summary>
    /// ClosedXML takes a first apostrophe for the quote prefix of Excel and drops it from the text. The apostrophe that
    /// protects a formula (BR-EXP-E09-03), like one of the data, has to stay in the cell: a second one in front keeps it.
    /// </summary>
    private static IXLCell SetText(IXLCell cell, string text) => cell.SetValue(text.StartsWith('\'') ? "'" + text : text);

    /// <summary>
    /// Lakh and crore grouping takes one section per size. A negative figure falls into the last one, which groups by
    /// thousands: Excel has only three.
    /// </summary>
    private static string? FormatOf(ExportColumn column)
    {
        var decimals = column.Decimals > 0 ? "." + new string('0', column.Decimals) : "";
        return column.Format switch
        {
            ColumnFormat.CurrencyInr => Grouped("\"₹\"", decimals),
            ColumnFormat.WholeNumber or ColumnFormat.DecimalNumber => Grouped("", decimals),
            ColumnFormat.Percent => "0.0%",
            ColumnFormat.Date => DateFormat,
            ColumnFormat.DateTime => DateFormat + " hh:mm",
            ColumnFormat.Month => "mmm-yyyy",
            _ => null,
        };

        static string Grouped(string sign, string decimals) =>
            $@"[>=10000000]{sign}##\,##\,##\,##0{decimals};[>=100000]{sign}##\,##\,##0{decimals};{sign}##,##0{decimals}";
    }
}
