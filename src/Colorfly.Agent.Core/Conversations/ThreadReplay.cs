using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>
/// The stored messages of a thread as the app gets them again (E03 §3.4, FR-API-014): every <c>colorfly.*</c> part with the
/// value of its event, so that the app can render it as before. A message keeps no rows of a table (DR-0105): they are
/// read from the result store while it keeps them, and after that the table comes without rows and with the notice
/// <c>RESULT_EXPIRED</c>. A file that can no longer be downloaded is marked <c>expired</c>.
/// </summary>
public sealed class ThreadReplay(IThreadStore threads, IResultStore results)
{
    private const string TableEvent = "colorfly.table";
    private const string FileEvent = "colorfly.file";

    /// <summary>The fixed text of the notice; the language of the question is not stored with the message.</summary>
    public const string ResultExpiredText = "Result expired, ask again.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A page of messages, newest first.</summary>
    /// <param name="caller">Owner of the thread.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="beforeSeq">Only messages before this one; null for the newest.</param>
    /// <param name="limit">1 or more.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="NotFoundException">Unknown, deleted, or not one of the caller.</exception>
    public async Task<MessagePage> ReadAsync(TenantUserContext caller, string threadId, int? beforeSeq, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var stored = await threads.ReadMessagesAsync(caller, threadId, beforeSeq, limit + 1, ct);
        var messages = new List<ReplayedMessage>(Math.Min(stored.Count, limit));
        foreach (var message in stored.Take(limit))
        {
            var parts = new List<ReplayedPart>(message.Parts.Count);
            foreach (var part in message.Parts)
            {
                await AddAsync(caller, part, parts, ct);
            }

            messages.Add(new(message.MessageId, message.RunId, message.Role, message.Seq, message.Status, message.CreatedAt, parts));
        }

        return new(messages, stored.Count > limit ? messages[^1].Seq : null);
    }

    private async Task AddAsync(TenantUserContext caller, StoredPart part, List<ReplayedPart> parts, CancellationToken ct)
    {
        if (part.Name is null)
        {
            parts.Add(new(part.Text ?? string.Empty, null, null));
            return;
        }

        var value = ValueOf(part.Json);
        parts.Add(new(null, part.Name, value));
        if (part.Name == FileEvent && part.FileGone)
        {
            value["expired"] = true;
        }
        else if (part.Name == TableEvent && !await AddRowsAsync(caller, value, ct))
        {
            // The rows are gone with the result (results 7 d, messages a year): the app shows "ask again" (DR-0105).
            value["rows"] = new JsonArray();
            value["page"] = new JsonObject { ["offset"] = (int?)value["page"]?["offset"] ?? 0, ["size"] = 0, ["hasMore"] = false };
            parts.Add(new(null, "colorfly.notice", JsonSerializer.SerializeToNode(new NoticePart(NoticeLevel.Info, NoticeCode.ResultExpired, ResultExpiredText), Json)!.AsObject()));
        }
    }

    /// <summary>Puts the rows of the page that the table showed back into it.</summary>
    /// <returns>False when the result has expired or is gone.</returns>
    private async Task<bool> AddRowsAsync(TenantUserContext caller, JsonObject table, CancellationToken ct)
    {
        if ((string?)table["resultHandle"] is not { } handle
            || table["page"] is not JsonObject page
            || (int?)page["size"] is not { } size
            || table["columns"]?.Deserialize<TableColumn[]>(Json) is not { } columns)
        {
            return true; // not a table this code wrote: left as it is
        }

        if (size <= 0)
        {
            return true;
        }

        ResultPage rows;
        try
        {
            rows = await results.GetPageAsync(caller, handle, (int?)page["offset"] ?? 0, Math.Min(size, IResultStore.MaxPageSize), ct);
        }
        catch (NotFoundException)
        {
            return false;
        }

        // Masking follows the role policy of now, as for a page (E08 TC-ANS-013), not the one of the run.
        var unmasked = PiiMasker.SeesPii(caller);
        for (var i = 0; i < columns.Length; i++)
        {
            if (rows.Columns.FirstOrDefault(column => column.Name == columns[i].Name) is { Pii: true } personal && columns[i].Masked == unmasked)
            {
                columns[i] = columns[i] with { Masked = !unmasked, Type = unmasked ? personal.Type : ColumnType.Text };
                if (table["columns"]?[i] is JsonObject column)
                {
                    column["masked"] = !unmasked;
                }
            }
        }

        table["rows"] = RowsOf(columns, rows);
        return true;
    }

    /// <summary>The values as <see cref="TableBuilder"/> sent them: masked, rounded, and as text where the table says so.</summary>
    private static JsonArray RowsOf(TableColumn[] shown, ResultPage page)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < page.Columns.Count; i++)
        {
            index.TryAdd(page.Columns[i].Name, i);
        }

        var rows = new JsonArray();
        foreach (var row in page.Rows)
        {
            var cells = new object?[shown.Length];
            for (var i = 0; i < shown.Length; i++)
            {
                if (!index.TryGetValue(shown[i].Name, out var at) || row[at] is null)
                {
                    continue;
                }

                var value = TableBuilder.ValueOf(row[at], page.Columns[at], shown[i]);
                cells[i] = value switch
                {
                    not null when shown[i].Masked && page.Columns[at].Kind is not { } => ModelResultView.MaskedValue,

                    // A figure too large for JavaScript was sent as text, and so was its whole column.
                    decimal or long when shown[i].Type == ColumnType.Text => Convert.ToString(value, CultureInfo.InvariantCulture),
                    _ => value,
                };
            }

            rows.Add(JsonSerializer.SerializeToNode(cells, Json));
        }

        return rows;
    }

    private static JsonObject ValueOf(string? json)
    {
        try
        {
            return json is null ? [] : JsonNode.Parse(json) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <param name="Messages">Newest first.</param>
/// <param name="NextBeforeSeq">Where the next page begins; null after the oldest message.</param>
public sealed record MessagePage(IReadOnlyList<ReplayedMessage> Messages, int? NextBeforeSeq);

/// <param name="MessageId">The message.</param>
/// <param name="RunId">The run it belongs to.</param>
/// <param name="Role"><c>user</c> or <c>assistant</c>.</param>
/// <param name="Seq">Its number in the thread.</param>
/// <param name="Status"><c>complete</c>, <c>cancelled</c> or <c>error</c>.</param>
/// <param name="CreatedAt">When it was stored, UTC.</param>
/// <param name="Parts">Texts and <c>colorfly.*</c> parts in their order.</param>
public sealed record ReplayedMessage(
    string MessageId, string RunId, string Role, int Seq, string Status, DateTimeOffset CreatedAt, IReadOnlyList<ReplayedPart> Parts);

/// <param name="Text">The text; null for a <c>colorfly.*</c> part.</param>
/// <param name="Name">Name of the event; null for a text.</param>
/// <param name="Value">Value of the event; null for a text.</param>
public sealed record ReplayedPart(string? Text, string? Name, JsonObject? Value);
