using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// The narrative and the chart of the answer that showed a result, from the stored messages of the thread, for a docx or
/// pdf file. The narrative counts only when it passed the number check: a message with the notice
/// <c>NUMBER_CHECK_FALLBACK</c> has none (BR-EXP-E09-01). A file made in the run of its answer has neither yet.
/// </summary>
internal sealed class AnswerParts(IThreadStore threads)
{
    private const int MessagesToSearch = 20;
    private const string TableEvent = "colorfly.table";
    private const string ChartEvent = "colorfly.chart";
    private const string NoticeEvent = "colorfly.notice";
    private const string FallbackCode = "NUMBER_CHECK_FALLBACK";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="caller">Owner of the thread.</param>
    /// <param name="threadId">The thread of the run that asks for the file.</param>
    /// <param name="resultHandle">The result of the answer.</param>
    /// <param name="ct">Cancels the lookup.</param>
    /// <returns>Nothing when no answer of the thread showed the result, or when the messages cannot be read.</returns>
    public async Task<(string? Narrative, ChartPart? Chart)> FindAsync(TenantUserContext caller, string threadId, string resultHandle, CancellationToken ct)
    {
        IReadOnlyList<StoredMessage> messages;
        try
        {
            messages = await threads.ReadMessagesAsync(caller, threadId, beforeSeq: null, MessagesToSearch, ct);
        }
        catch (Exception ex) when (ex is NotFoundException or RunStoreException)
        {
            return (null, null); // a schedule has no thread; a file never fails for want of a narrative
        }

        foreach (var message in messages.Where(message => message.Role == "assistant"))
        {
            if (!message.Parts.Any(part => part.Name == TableEvent && HandleOf(part.Json) == resultHandle))
            {
                continue;
            }

            var checkedText = !message.Parts.Any(part => part.Name == NoticeEvent && ValueOf(part.Json)?["code"]?.GetValue<string>() == FallbackCode);
            var narrative = checkedText ? string.Concat(message.Parts.Where(part => part.Name is null).Select(part => part.Text)) : null;
            var chart = message.Parts.Where(part => part.Name == ChartEvent && HandleOf(part.Json) == resultHandle).Select(part => ChartOf(part.Json)).FirstOrDefault();
            return (string.IsNullOrWhiteSpace(narrative) ? null : narrative, chart);
        }

        return (null, null);
    }

    private static string? HandleOf(string? json) => ValueOf(json)?["resultHandle"]?.GetValue<string>();

    private static JsonObject? ValueOf(string? json)
    {
        try
        {
            return json is null ? null : JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ChartPart? ChartOf(string? json)
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<ChartPart>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
