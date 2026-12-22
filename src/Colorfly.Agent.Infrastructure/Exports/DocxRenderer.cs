using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using Pic = DocumentFormat.OpenXml.Drawing.Pictures;
using Wp = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// Word file with the Open XML SDK (BR-EXP-E09-22): A4, portrait up to 6 columns and landscape above, margins of 2 cm.
/// Title, subtitle, interpretation with the tier label in bold, narrative, chart, then the table with a header row that
/// repeats on every page, figures on the right and zebra rows. Header: the Tier 3 label; footer: page X of Y and the
/// reference. At most 500 rows and 12 columns, with a note when there are more (DR-0124).
/// </summary>
internal sealed class DocxRenderer : IFileRenderer
{
    private const int PortraitColumns = 6;

    // A4 in twentieths of a point, margins of 2 cm.
    private const uint ShortSide = 11_906;
    private const uint LongSide = 16_838;
    private const uint Margin = 1_134;
    private const uint HeaderDistance = 567;

    // The chart is 16 cm wide on a portrait page and 24 cm on a landscape one, 1200 × 675 like its picture.
    private const long EmuPerCm = 360_000;

    private const string HeaderFill = "D9D9D9";
    private const string ZebraFill = "F2F2F2";

    public FileFormat Format => FileFormat.Docx;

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
        using var memory = new MemoryStream();
        using (var package = WordprocessingDocument.Create(memory, WordprocessingDocumentType.Document))
        {
            package.PackageProperties.Title = document.Title;
            package.PackageProperties.Creator = "Colorfly AI Reporting Agent";
            var main = package.AddMainDocumentPart();
            AddStyles(main);
            var body = new Body();
            body.Append(Text(document.Title, "Title"));
            body.Append(Text(frame.Subtitle, "Subtitle"));
            body.Append(InterpretationOf(frame));
            if (frame.Narrative is { } narrative)
            {
                foreach (var line in narrative.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    body.Append(Text(line));
                }
            }

            if (frame.Chart is { } chart)
            {
                body.Append(PictureOf(main, chart, landscape));
            }
            else if (frame.ChartNote is { } note)
            {
                body.Append(Text(note));
            }

            ct.ThrowIfCancellationRequested();
            body.Append(TableOf(columns, rows, (landscape ? LongSide : ShortSide) - (2 * Margin)));
            foreach (var note in frame.Notes)
            {
                body.Append(Text(note));
            }

            body.Append(SectionOf(main, document, landscape));
            main.Document = new Document(body);
        }

        memory.Position = 0;
        await memory.CopyToAsync(output, ct);
        return rows.Count;
    }

    private static void AddStyles(MainDocumentPart main)
    {
        var styles = main.AddNewPart<StyleDefinitionsPart>();
        styles.Styles = new Styles(
            new DocDefaults(
                new RunPropertiesDefault(new RunPropertiesBaseStyle(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", ComplexScript = "Nirmala UI" }, // fonts are not embedded
                    new FontSize { Val = "20" },
                    new FontSizeComplexScript { Val = "20" })),
                new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(new SpacingBetweenLines { After = "120" }))),
            new Style(new StyleName { Val = "Normal" }, new PrimaryStyle()) { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true },
            new Style(
                new StyleName { Val = "Title" },
                new BasedOn { Val = "Normal" },
                new PrimaryStyle(),
                new StyleRunProperties(new Bold(), new BoldComplexScript(), new FontSize { Val = "36" }, new FontSizeComplexScript { Val = "36" }))
            { Type = StyleValues.Paragraph, StyleId = "Title" },
            new Style(
                new StyleName { Val = "Subtitle" },
                new BasedOn { Val = "Normal" },
                new PrimaryStyle(),
                new StyleRunProperties(new Color { Val = "595959" }))
            { Type = StyleValues.Paragraph, StyleId = "Subtitle" });
    }

    private static Paragraph Text(string text, string? style = null)
    {
        var paragraph = new Paragraph();
        if (style is not null)
        {
            paragraph.Append(new ParagraphProperties(new ParagraphStyleId { Val = style }));
        }

        paragraph.Append(RunOf(text));
        return paragraph;
    }

    private static Run RunOf(string text, bool bold = false)
    {
        var run = new Run();
        if (bold)
        {
            run.Append(new RunProperties(new Bold(), new BoldComplexScript()));
        }

        run.Append(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        return run;
    }

    /// <summary>The line ends with the tier label, which stands out in bold.</summary>
    private static Paragraph InterpretationOf(DocumentFrame frame)
    {
        var text = frame.Interpretation;
        return text.EndsWith(frame.TierLabel, StringComparison.Ordinal) && frame.TierLabel.Length > 0
            ? new Paragraph(RunOf(text[..^frame.TierLabel.Length]), RunOf(frame.TierLabel, bold: true))
            : new Paragraph(RunOf(text), RunOf(" " + frame.TierLabel, bold: true));
    }

    private static Paragraph PictureOf(MainDocumentPart main, ChartImage chart, bool landscape)
    {
        var image = main.AddImagePart(ImagePartType.Png);
        using (var png = new MemoryStream(chart.Png, writable: false))
        {
            image.FeedData(png);
        }

        var id = main.GetIdOfPart(image);
        var width = (landscape ? 24 : 16) * EmuPerCm;
        var height = width * 675 / 1200;
        var picture = new Pic.Picture(
            new Pic.NonVisualPictureProperties(
                new Pic.NonVisualDrawingProperties { Id = 0U, Name = "chart.png", Description = chart.AltText },
                new Pic.NonVisualPictureDrawingProperties()),
            new Pic.BlipFill(new A.Blip { Embed = id }, new A.Stretch(new A.FillRectangle())),
            new Pic.ShapeProperties(
                new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = width, Cy = height }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
        var inline = new Wp.Inline(
            new Wp.Extent { Cx = width, Cy = height },
            new Wp.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
            new Wp.DocProperties { Id = 1U, Name = "Chart", Description = chart.AltText },
            new Wp.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
            new A.Graphic(new A.GraphicData(picture) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
        {
            DistanceFromTop = 0U,
            DistanceFromBottom = 0U,
            DistanceFromLeft = 0U,
            DistanceFromRight = 0U,
        };
        return new Paragraph(new Run(new Drawing(inline)));
    }

    private static Table TableOf(List<ExportColumn> columns, List<IReadOnlyList<object?>> rows, uint width)
    {
        var border = new Func<BorderType, BorderType>(edge =>
        {
            edge.Val = BorderValues.Single;
            edge.Size = 4U;
            edge.Color = "BFBFBF";
            return edge;
        });
        var table = new Table(
            new TableProperties(
                new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
                new TableBorders(
                    border(new TopBorder()),
                    border(new LeftBorder()),
                    border(new BottomBorder()),
                    border(new RightBorder()),
                    border(new InsideHorizontalBorder()),
                    border(new InsideVerticalBorder())),
                new TableLayout { Type = TableLayoutValues.Autofit }),
            new TableGrid(columns.Select(_ => new GridColumn { Width = (width / (uint)columns.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) })));

        // The header repeats on every page and is never split.
        var header = new TableRow(new TableRowProperties(new CantSplit(), new TableHeader()));
        foreach (var column in columns)
        {
            header.Append(CellOf(column.Header, HeaderFill, bold: true, right: false));
        }

        table.Append(header);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = new TableRow(new TableRowProperties(new CantSplit()));
            for (var c = 0; c < columns.Count; c++)
            {
                var value = c < rows[i].Count ? rows[i][c] : null;
                row.Append(CellOf(DocumentCells.TextOf(value, columns[c]), i % 2 == 1 ? ZebraFill : "FFFFFF", bold: false, DocumentCells.IsFigure(value)));
            }

            table.Append(row);
        }

        return table;
    }

    private static TableCell CellOf(string text, string fill, bool bold, bool right)
    {
        var paragraph = new Paragraph(
            new ParagraphProperties(
                new SpacingBetweenLines { Before = "0", After = "0" },
                new Justification { Val = right ? JustificationValues.Right : JustificationValues.Left }),
            RunOf(text, bold));
        return new TableCell(
            new TableCellProperties(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = fill }),
            paragraph);
    }

    private static SectionProperties SectionOf(MainDocumentPart main, ExportDocument document, bool landscape)
    {
        var section = new SectionProperties();
        if (document.Warning is { } warning)
        {
            var header = main.AddNewPart<HeaderPart>();
            header.Header = new Header(new Paragraph(
                new ParagraphProperties(new Justification { Val = JustificationValues.Center }),
                RunOf(warning, bold: true)));
            section.Append(new HeaderReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(header) });
        }

        var footer = main.AddNewPart<FooterPart>();
        footer.Footer = new Footer(FooterOf(document.Frame));
        section.Append(new FooterReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(footer) });
        section.Append(landscape
            ? new PageSize { Width = LongSide, Height = ShortSide, Orient = PageOrientationValues.Landscape }
            : new PageSize { Width = ShortSide, Height = LongSide, Orient = PageOrientationValues.Portrait });
        section.Append(new PageMargin
        {
            Top = (int)Margin,
            Bottom = (int)Margin,
            Left = Margin,
            Right = Margin,
            Header = HeaderDistance,
            Footer = HeaderDistance,
            Gutter = 0U,
        });
        return section;
    }

    /// <summary>"Page X of Y · Ref …", with the fields PAGE and NUMPAGES where the template has <c>{page}</c> and <c>{pages}</c>.</summary>
    private static Paragraph FooterOf(DocumentFrame frame)
    {
        var paragraph = new Paragraph(new ParagraphProperties(new Justification { Val = JustificationValues.Center }));
        var template = frame.PageTemplate;
        var at = 0;
        while (at < template.Length)
        {
            var page = template.IndexOf("{page}", at, StringComparison.Ordinal);
            var pages = template.IndexOf("{pages}", at, StringComparison.Ordinal);
            var next = new[] { page, pages }.Where(index => index >= 0).DefaultIfEmpty(-1).Min();
            if (next < 0)
            {
                paragraph.Append(RunOf(template[at..]));
                break;
            }

            if (next > at)
            {
                paragraph.Append(RunOf(template[at..next]));
            }

            var isTotal = next == pages;
            paragraph.Append(new SimpleField(RunOf("1")) { Instruction = isTotal ? " NUMPAGES " : " PAGE " });
            at = next + (isTotal ? "{pages}".Length : "{page}".Length);
        }

        paragraph.Append(RunOf(" · " + frame.ReferenceLine));
        return paragraph;
    }
}
