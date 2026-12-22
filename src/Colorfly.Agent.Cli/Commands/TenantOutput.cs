using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>Prints the results of the commands for tenants and place names as a table or as one line of JSON (E02 §5.1).</summary>
internal sealed class TenantOutput(TextWriter writer, bool json)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <param name="value">Printed as JSON.</param>
    /// <param name="fields">Printed as a table; null values are left out.</param>
    /// <param name="test">Printed below the table.</param>
    public async Task WriteAsync(object value, IEnumerable<(string Name, object? Value)> fields, ConnectionTestReport? test = null)
    {
        if (json)
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(value, Json));
            return;
        }

        var lines = fields.Where(f => f.Value is not null).ToList();
        var width = lines.Count == 0 ? 0 : lines.Max(f => f.Name.Length) + 2;
        foreach (var (name, text) in lines)
        {
            await writer.WriteLineAsync((name + ":").PadRight(width) + Text(text));
        }

        if (test is not null)
        {
            await WriteChecksAsync(test);
        }
    }

    public Task WriteTestAsync(ConnectionTestReport test) =>
        WriteAsync(
            test,
            [
                ("Overall", test.Overall), ("Server version", test.ServerVersion), ("Edition", test.Edition),
                ("Duration", string.Create(CultureInfo.InvariantCulture, $"{test.DurationMs} ms")),
            ],
            test);

    public Task WriteListAsync(IReadOnlyList<TenantSummary> tenants) => WriteRowsAsync(
        tenants,
        ["Identifier", "Name", "Status", "Host", "Database", "Last test", "Result", "Created"],
        t => [t.Identifier, t.Name, t.Status, t.Host, t.Database, t.LastTestAt, t.LastTestOverall, t.CreatedAt]);

    public async Task WriteRowsAsync<T>(IReadOnlyList<T> rows, string[] header, Func<T, object?[]> cells)
    {
        if (json)
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(rows, Json));
            return;
        }

        await WriteTableAsync(header, rows.Select(cells));
    }

    private Task WriteChecksAsync(ConnectionTestReport test) => WriteTableAsync(
        ["Check", "Status", "Detail"], test.Checks.Select(c => new object?[] { c.Name, c.Status, c.Detail }));

    private async Task WriteTableAsync(string[] header, IEnumerable<object?[]> rows)
    {
        var lines = rows.Select(r => r.Select(Text).ToArray()).Prepend(header).ToList();
        var widths = header.Select((_, column) => lines.Max(l => l[column].Length) + 2).ToArray();
        foreach (var line in lines)
        {
            await writer.WriteLineAsync(string.Concat(line.Select((cell, column) => cell.PadRight(widths[column]))).TrimEnd());
        }
    }

    private static string Text(object? value) => value switch
    {
        null => "-",
        DateTimeOffset time => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "-",
    };
}
