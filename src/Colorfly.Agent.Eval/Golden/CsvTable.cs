using System.Globalization;
using System.Text;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Eval.Scoring;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>An expected result that was written down, for a reference that cannot run (<c>reference.kind = csv</c>).</summary>
internal static class CsvTable
{
    /// <param name="text">A header and rows, with commas and quotes as in RFC 4180. An empty field is null.</param>
    public static (ResultTable? Table, string? Problem) Read(string text)
    {
        var lines = Split(text);
        if (lines is not [{ } header, ..] || header.Any(string.IsNullOrWhiteSpace) || header.Distinct(StringComparer.OrdinalIgnoreCase).Count() != header.Count)
        {
            return (null, "must begin with a line of different column names");
        }

        if (lines.Skip(1).Any(line => line.Count != header.Count))
        {
            return (null, "has a line with another number of fields than the header");
        }

        var columns = new List<ComparedColumn>();
        var rows = Enumerable.Range(1, lines.Count - 1).Select(_ => new object?[header.Count]).ToList();
        for (var i = 0; i < header.Count; i++)
        {
            var values = lines.Skip(1).Select(line => line[i]).ToList();
            var filled = values.Where(value => value.Length > 0).ToList();
            var type = filled.Count == 0 ? ColumnType.Text
                : filled.All(value => TryNumber(value, out _)) ? ColumnType.DecimalNumber
                : filled.All(value => TryDate(value, out _)) ? ColumnType.Date
                : ColumnType.Text;
            columns.Add(new(header[i].Trim(), type));
            for (var row = 0; row < rows.Count; row++)
            {
                rows[row][i] = values[row].Length == 0 ? null
                    : type == ColumnType.DecimalNumber && TryNumber(values[row], out var number) ? number
                    : type == ColumnType.Date && TryDate(values[row], out var date) ? date
                    : values[row];
            }
        }

        return (new(columns, rows), null);
    }

    // With a zero in front it is a code, not a number.
    private static bool TryNumber(string text, out decimal number) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number)
        && !(text.Length > 1 && text[0] == '0' && char.IsDigit(text[1]));

    private static bool TryDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static List<List<string>> Split(string text)
    {
        var lines = new List<List<string>>();
        var line = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"')
                {
                    field.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                EndField();
            }
            else if (c == '\n')
            {
                EndLine();
            }
            else if (c != '\r')
            {
                field.Append(c);
            }
        }

        EndLine();
        return lines;

        void EndField()
        {
            line.Add(field.ToString());
            field.Clear();
        }

        void EndLine()
        {
            EndField();
            if (line.Count > 1 || line[0].Length > 0)
            {
                lines.Add(line);
            }

            line = [];
        }
    }
}
