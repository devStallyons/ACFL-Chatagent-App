using System.Buffers;
using System.Globalization;
using System.Text;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>CSV for Excel and scripts (BR-EXP-E09-21): UTF-8 with a BOM, RFC 4180, figures in their base unit and without grouping.</summary>
internal sealed class CsvRenderer : IFileRenderer
{
    private const string LineEnd = "\r\n";
    private static readonly SearchValues<char> NeedsQuotes = SearchValues.Create(",\"\r\n");

    public FileFormat Format => FileFormat.Csv;

    public async Task<int> RenderAsync(ExportDocument document, Stream output, CancellationToken ct)
    {
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65_536, leaveOpen: true);
        await WriteAsync(document.Columns.Select(column => column.RawHeader));
        var count = 0;
        await foreach (var row in document.Rows.WithCancellation(ct))
        {
            await WriteAsync(row.Select((value, i) => TextOf(value, document.Columns[i].Format)));
            count++;
        }

        return count;

        Task WriteAsync(IEnumerable<string> fields) => writer.WriteAsync((string.Join(',', fields.Select(Quote)) + LineEnd).AsMemory(), ct);
    }

    private static string TextOf(object? value, ColumnFormat format) => value switch
    {
        null => "",
        bool flag => flag ? "true" : "false",
        DateOnly day => day.ToString(format == ColumnFormat.Month ? "yyyy-MM" : "yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime time => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        decimal percent when format == ColumnFormat.Percent => Raw(percent / 100), // a ratio, as in the table event and in xlsx
        decimal number => Raw(number),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>Without zeros at the end.</summary>
    private static string Raw(decimal number) => (number / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    private static string Quote(string field) =>
        field.AsSpan().ContainsAny(NeedsQuotes) ? $"\"{field.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : field;
}
