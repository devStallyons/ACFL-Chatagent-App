using System.Text;

namespace Colorfly.Agent.Core.Places;

/// <summary>Reads the file of <c>alias import</c>: commas, and quotes around a value that has a comma or a quote (RFC 4180).</summary>
internal static class PlaceAliasCsv
{
    public const string Header = "alias,language,targetType,targetCode,label";

    /// <returns>The rows with their line numbers. A row with another number of values has a problem instead of an input.</returns>
    /// <exception cref="FormatException">The header is wrong or a quote is not closed. The message is safe to show.</exception>
    public static IReadOnlyList<(int Line, PlaceAliasInput? Input, string? Problem)> Read(string text)
    {
        var rows = new List<(int, PlaceAliasInput?, string?)>();
        var isHeader = true;
        foreach (var (line, values) in Split(text.TrimStart('﻿')))
        {
            if (isHeader)
            {
                isHeader = false;
                if (!string.Equals(string.Join(',', values.Select(value => value.Trim())), Header, StringComparison.OrdinalIgnoreCase))
                {
                    throw new FormatException($"the first line must be {Header}");
                }
            }
            else if (values.Count is not (4 or 5))
            {
                rows.Add((line, null, $"has {values.Count} values instead of 5"));
            }
            else
            {
                rows.Add((line, new()
                {
                    Alias = values[0], Language = values[1], TargetType = values[2], TargetCode = values[3], Label = values.ElementAtOrDefault(4),
                }, null));
            }
        }

        return isHeader ? throw new FormatException("the file is empty") : rows;
    }

    private static IEnumerable<(int Line, List<string> Values)> Split(string text)
    {
        var values = new List<string>();
        var value = new StringBuilder();
        var (line, start, quoted) = (1, 1, false);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n')
            {
                line++;
            }

            if (quoted)
            {
                if (c != '"')
                {
                    value.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    value.Append('"');
                    i++;
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"' && value.ToString().Trim().Length == 0)
            {
                value.Clear();
                quoted = true;
            }
            else if (c == ',')
            {
                Next();
            }
            else if (c == '\n')
            {
                Next();
                if (values.Exists(v => v.Trim().Length > 0)) // not an empty line
                {
                    yield return (start, values);
                }

                values = [];
                start = line;
            }
            else
            {
                value.Append(c);
            }
        }

        if (quoted)
        {
            throw new FormatException($"the quote that is open since line {start} has no end");
        }

        Next();
        if (values.Exists(v => v.Trim().Length > 0))
        {
            yield return (start, values);
        }

        void Next()
        {
            values.Add(value.ToString().TrimEnd('\r'));
            value.Clear();
        }
    }
}
