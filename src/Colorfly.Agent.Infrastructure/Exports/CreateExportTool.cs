using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>The tool <c>create_export</c>. The model names a result and a format; it never gives any content (FR-EXP-006).</summary>
/// <param name="exports">Made at the first call: without an agent core there are no texts to write a file with.</param>
internal sealed class CreateExportTool(Lazy<IExportService> exports) : IToolBackend
{
    public string Name => ToolNames.CreateExport;

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var handle = toolCall.Arguments.GetProperty("resultHandle").GetString()!;
        var format = toolCall.Arguments.GetProperty("format").Deserialize<FileFormat>();
        var includeChart = !toolCall.Arguments.TryGetProperty("includeChart", out var chart) || chart.ValueKind != JsonValueKind.False;
        try
        {
            var start = await exports.Value.StartAsync(toolCall, handle, format, includeChart, ct);
            var file = start.File;
            var body = new JsonObject
            {
                ["fileId"] = file.Part.FileId,
                ["format"] = ExportFileName.ExtensionOf(format),
                ["fileName"] = file.Part.FileName,
                ["rows"] = file.Part.RowCount,
                ["moreRowsThanInFile"] = file.Part.Truncated,
                ["availableDays"] = file.RetentionDays,
                ["status"] = start.Pending ? "pending" : "ready",
            };

            // A large file is made by the job RenderExport; the run waits for it (UC-EXP-02).
            return start.Pending
                ? ToolResult.Success(body) with { PendingFile = file, Notice = start.Notice }
                : ToolResult.Success(body) with { File = file };
        }
        catch (ExportException ex)
        {
            return ToolResult.Failure(new(ex.Code, ex.Message, "/" + (ex.Formats.Count > 0 ? "format" : "resultHandle"), ex.Formats, ex.Retryable));
        }
    }
}
