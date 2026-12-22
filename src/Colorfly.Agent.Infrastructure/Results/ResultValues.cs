using System.Globalization;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Results;

/// <summary>
/// The values of a stored result: one .NET type per column type (see <see cref="ResultColumn"/>), and their form in a
/// chunk, a gzip of a JSON array of rows.
/// </summary>
internal static partial class ResultValues
{
    private const string MonthFormat = "yyyy-MM";
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>A row with the types of the columns.</summary>
    /// <exception cref="ArgumentException">A value does not fit. The message has no value in it.</exception>
    public static object?[] Normalise(IReadOnlyList<ResultColumn> columns, object?[] row)
    {
        if (row.Length != columns.Count)
        {
            throw new ArgumentException($"A row has {row.Length} values for {columns.Count} columns.", nameof(row));
        }

        var values = new object?[row.Length];
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i] is not (null or DBNull))
            {
                values[i] = Convert(row[i]!, columns[i].Type)
                    ?? throw new ArgumentException($"A {row[i]!.GetType().Name} does not fit column {columns[i].Name} of type {columns[i].Type}.", nameof(row));
            }
        }

        return values;
    }

    public static byte[] Pack(IReadOnlyList<object?[]> rows)
    {
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        using (var json = new Utf8JsonWriter(zip, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartArray();
            foreach (var row in rows)
            {
                json.WriteStartArray();
                foreach (var value in row)
                {
                    Write(json, value);
                }

                json.WriteEndArray();
            }

            json.WriteEndArray();
        }

        return buffer.ToArray();
    }

    public static List<object?[]> Unpack(IReadOnlyList<ResultColumn> columns, byte[] packed)
    {
        using var buffer = new MemoryStream(packed);
        using var zip = new GZipStream(buffer, CompressionMode.Decompress);
        using var json = JsonDocument.Parse(zip);
        var rows = new List<object?[]>(json.RootElement.GetArrayLength());
        foreach (var row in json.RootElement.EnumerateArray())
        {
            var values = new object?[columns.Count];
            var i = 0;
            foreach (var value in row.EnumerateArray())
            {
                values[i] = Read(value, columns[i].Type);
                i++;
            }

            rows.Add(values);
        }

        return rows;
    }

    /// <summary>The value in the type of the column, or null when it does not fit.</summary>
    private static object? Convert(object value, ColumnType type) => type switch
    {
        ColumnType.Text => value switch
        {
            string text => text,
            DateTime moment => moment.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateOnly day => day.ToString(DateFormat, CultureInfo.InvariantCulture),
            byte[] => null,
            IFormattable other => other.ToString(null, CultureInfo.InvariantCulture),
            bool flag => flag ? "true" : "false",
            _ => null,
        },
        ColumnType.WholeNumber => ToDecimal(value) is { } number && number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue
            ? (long)number
            : null,
        ColumnType.DecimalNumber => ToDecimal(value),
        ColumnType.Boolean => value as bool?,
        ColumnType.Date => ToDate(value),
        ColumnType.DateTime => value switch
        {
            DateTime { Kind: DateTimeKind.Local } moment => moment.ToUniversalTime(),
            DateTime moment => DateTime.SpecifyKind(moment, DateTimeKind.Utc),
            DateTimeOffset moment => moment.UtcDateTime,
            _ => null,
        },
        ColumnType.Month => value is string text
            ? (MonthPattern().IsMatch(text) ? text : null)
            : ToDate(value)?.ToString(MonthFormat, CultureInfo.InvariantCulture),
        _ => null,
    };

    private static DateOnly? ToDate(object value) => value switch
    {
        DateOnly day => day,
        DateTime moment => DateOnly.FromDateTime(moment),
        _ => null,
    };

    private static decimal? ToDecimal(object value)
    {
        try
        {
            return value switch
            {
                decimal number => number,
                long number => number,
                int number => number,
                short number => number,
                byte number => number,
                double number => (decimal)number,
                float number => (decimal)number,
                _ => null,
            };
        }
        catch (OverflowException)
        {
            return null; // also not a number and infinity
        }
    }

    private static void Write(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null:
                json.WriteNullValue();
                break;
            case string text:
                json.WriteStringValue(text);
                break;
            case long number:
                json.WriteNumberValue(number);
                break;
            case decimal number:
                json.WriteNumberValue(number);
                break;
            case bool flag:
                json.WriteBooleanValue(flag);
                break;
            case DateOnly day:
                json.WriteStringValue(day.ToString(DateFormat, CultureInfo.InvariantCulture));
                break;
            case DateTime moment:
                json.WriteStringValue(moment);
                break;
            default:
                throw new InvalidOperationException("The value was not normalised.");
        }
    }

    private static object? Read(JsonElement value, ColumnType type) => value.ValueKind == JsonValueKind.Null ? null : type switch
    {
        ColumnType.WholeNumber => value.GetInt64(),
        ColumnType.DecimalNumber => value.GetDecimal(),
        ColumnType.Boolean => value.GetBoolean(),
        ColumnType.Date => DateOnly.ParseExact(value.GetString()!, DateFormat, CultureInfo.InvariantCulture),
        ColumnType.DateTime => value.GetDateTime(),
        _ => value.GetString(),
    };

    [GeneratedRegex(@"^\d{4}-(0[1-9]|1[0-2])\z", RegexOptions.CultureInvariant | RegexOptions.ECMAScript)]
    private static partial Regex MonthPattern();
}
