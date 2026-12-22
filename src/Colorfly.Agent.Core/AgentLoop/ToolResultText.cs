using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>
/// Writes a tool result for the model. Text from the tenant database is set apart as data between two marks, so that an
/// instruction hidden in a dealer name is not taken for one of ours (BR-AGT-E05-08).
/// </summary>
internal static class ToolResultText
{
    public const string Begin = "<<<DB_DATA";
    public const string End = "<<<END_DB_DATA>>>";

    private const int MaxValueLength = 200;

    /// <summary>Hindi stays readable; <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c> are written as escapes, so no value can contain a mark.</summary>
    internal static JsonSerializerOptions Json { get; } = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    /// <param name="result">The result.</param>
    /// <param name="number">Number of the result in the run.</param>
    public static string Write(ToolResult result, int number)
    {
        if (result.Error is { } error)
        {
            return error.ToJson().ToJsonString(Json);
        }

        var body = (JsonObject)result.Body.DeepClone();
        JsonArray? untrusted = null;
        if (result.Data is { } data)
        {
            AddData(body, data);
            untrusted = new([.. data.View.SampleRows.Take(IResultStore.MaxSampleRows).Select(row => (JsonNode)new JsonArray([.. row.Select(CellOf)]))]);
        }
        else if (result.Untrusted.Count > 0)
        {
            untrusted = new([.. result.Untrusted.Take(IResultStore.MaxSampleRows).Select(text => (JsonNode)Cut(text))]);
        }

        var text = new StringBuilder(body.ToJsonString(Json));
        if (untrusted is not null)
        {
            text.Append('\n').Append(Begin).Append(string.Create(CultureInfo.InvariantCulture, $" id=\"r{number}\">>>\n"))
                .Append(new JsonObject { ["untrusted"] = untrusted }.ToJsonString(Json))
                .Append('\n').Append(End);
        }

        return text.ToString();
    }

    /// <summary>What is kept with the message: no rows and no text from the database.</summary>
    public static JsonElement Summarize(ToolResult result)
    {
        if (result.Error is { } error)
        {
            return JsonSerializer.SerializeToElement(new JsonObject { ["error"] = error.Code, ["path"] = error.Path });
        }

        if (result.Summary is { } summary)
        {
            return JsonSerializer.SerializeToElement(summary);
        }

        return JsonSerializer.SerializeToElement(result.Data is { } data
            ? new JsonObject
            {
                ["resultHandle"] = data.View.ResultHandle,
                ["tier"] = data.Spec.Tier,
                ["columns"] = new JsonArray([.. data.View.Columns.Select(column => (JsonNode)column.Name)]),
                ["rowCount"] = data.View.RowCount,
                ["truncated"] = data.View.Truncated,
            }
            : new JsonObject { ["ok"] = true });
    }

    private static void AddData(JsonObject body, Answers.DataAnswer data)
    {
        var view = data.View;
        body["resultHandle"] = view.ResultHandle;
        body["tier"] = data.Spec.Tier;
        // Without the values of filters and parameters, which can come from the tenant database. The model has given them itself.
        body["spec"] = JsonSerializer.SerializeToNode(
            data.Spec with { Sql = null, Purpose = null, Filters = [], Params = new Dictionary<string, string>() }, QuerySpecJson.Options);
        body["columns"] = new JsonArray([.. view.Columns.Select(column => (JsonNode)new JsonObject
        {
            ["name"] = column.Name,
            ["label"] = column.Label,
            ["type"] = JsonSerializer.SerializeToNode(column.Type),
            ["unit"] = column.Unit,
            ["pii"] = column.Pii,
        })]);
        // The period of the spec is the one asked for; the figures end on the newest day with data (sty_bsb run 2026-12-17).
        if (data.ShownPeriod is { } asked && data.Covered is { } covered && covered.To < asked.To)
        {
            body["figuresCover"] = string.Create(
                CultureInfo.InvariantCulture,
                $"{covered.From:yyyy-MM-dd} to {covered.To:yyyy-MM-dd} only: the data ends there, so the period is not complete");
        }

        body["rowCount"] = view.RowCount;
        body["truncated"] = view.Truncated;
        body["aggregates"] = JsonSerializer.SerializeToNode(view.Aggregates, QuerySpecJson.Options);
        var shown = Math.Min(view.SampleRows.Count, IResultStore.MaxSampleRows);
        body["sampleRows"] = view.RowCount > shown
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"in the untrusted block: the first {shown} of {view.RowCount} rows, one array per row in the order of the columns. The other rows are not in it: take the total, the largest and the smallest figure of a column from aggregates, and name the row of the largest or smallest only when the result is sorted by that figure")
            : "in the untrusted block, one array per row in the order of the columns";
    }

    private static JsonNode? CellOf(object? value) => value switch
    {
        null => null,
        string text => Cut(text),
        long number => number,
        decimal number => number,
        bool flag => flag,
        DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime time => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        _ => Cut(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
    };

    private static string Cut(string text) => 
        text.Length <= MaxValueLength ? text : text[..(char.IsHighSurrogate(text[MaxValueLength - 1]) ? MaxValueLength - 1 : MaxValueLength)] + "…";
}
