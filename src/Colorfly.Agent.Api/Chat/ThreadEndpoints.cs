using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;
using Microsoft.OpenApi;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// The history of the caller (E03 §3.4, §5.7): <c>GET /v1/threads</c>, <c>GET /v1/threads/{threadId}/messages</c> and
/// <c>DELETE /v1/threads/{threadId}</c> (FR-API-014, FR-API-015). A thread that is unknown, deleted or of somebody else
/// gives the same 404.
/// </summary>
internal static class ThreadEndpoints
{
    public const string ListThreads = "listThreads";
    public const string ListMessages = "listMessages";
    public const string DeleteThread = "deleteThread";

    private const int DefaultLimit = 20;
    private const int MaxThreads = 50;
    private const int MaxMessages = 100;
    private const string InvalidCursor = "invalid cursor"; // DR-0171

    private static readonly TimeSpan AuditTime = TimeSpan.FromSeconds(5);

    public static void MapThreads(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/threads", ListAsync)
            .WithName(ListThreads)
            .WithTags("Threads")
            .WithSummary("List the caller's threads, newest activity first")
            .WithDescription("Deleted threads are never listed. Follow nextCursor for the next page; it is null on the last one. A cursor works only for the user and the list it was given for. 429 has a Retry-After header.")
            .Produces<ThreadList>(StatusCodes.Status200OK)
            .ProducesErrors(400, 401, 403, 429, 500);
        endpoints.MapGet("/threads/{threadId}/messages", MessagesAsync)
            .WithName(ListMessages)
            .WithTags("Threads")
            .WithSummary("Replay the messages of a thread, newest first")
            .WithDescription("Parts are texts and colorfly.* custom parts with the value of their event. A colorfly.file that can no longer be downloaded has expired: true; a colorfly.table whose result has expired has no rows and is followed by a colorfly.notice RESULT_EXPIRED. 404 is the same for an unknown thread, a deleted one and one of somebody else. 429 has a Retry-After header.")
            .Produces<MessageList>(StatusCodes.Status200OK)
            .ProducesErrors(400, 401, 403, 404, 429, 500);
        endpoints.MapDelete("/threads/{threadId}", DeleteAsync)
            .WithName(DeleteThread)
            .WithTags("Threads")
            .WithSummary("Delete a thread")
            .WithDescription("A running answer in the thread is stopped first. The thread is gone from the list and the replay at once, and its messages, results and files are removed within 24 h. 404 is the same for an unknown thread, one deleted before and one of somebody else. 429 has a Retry-After header.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesErrors(401, 403, 404, 429, 500);
    }

    /// <summary>The query parameters for the description; the endpoints read them as text, to answer every wrong value with <c>VALIDATION_FAILED</c>.</summary>
    internal static void DescribePaging(OpenApiOperation operation)
    {
        var max = operation.OperationId == ListThreads ? MaxThreads : MaxMessages;
        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            switch (parameter.Name)
            {
                case "limit":
                    parameter.Description = string.Create(CultureInfo.InvariantCulture, $"Items per page, 1 to {max}; {DefaultLimit} when missing.");
                    parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "1", Maximum = max.ToString(CultureInfo.InvariantCulture), Default = DefaultLimit };
                    break;
                case "cursor":
                    parameter.Description = "nextCursor of the page before; missing or empty for the first page.";
                    parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Pattern = "^[A-Za-z0-9_-]*$" };
                    break;
            }
        }
    }

    private static async Task ListAsync(
        HttpContext http, string? cursor, string? limit, RateLimits limits, IThreadStore threads, PageCursors cursors, SecurityEvents events, ChatTelemetry telemetry,
        IScopeResolver scopes)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        // The app lists the threads when the chat opens: the scope is read now, not when the first question waits for it.
        scopes.Prepare(caller.Tenant, caller.UserId, caller.Role);

        if (LimitOf(limit, MaxThreads) is not { } count)
        {
            await LimitError(MaxThreads).WriteAsync(http);
            return;
        }

        ThreadPosition? after = null;
        if (!string.IsNullOrEmpty(cursor) && (after = cursors.ThreadsAfter(caller, cursor)) is null)
        {
            await ApiError.Invalid(new FieldIssue("cursor", InvalidCursor)).WriteAsync(http);
            return;
        }

        var found = await threads.ListAsync(caller, after, count + 1, http.RequestAborted);
        var page = found.Take(count).ToList();
        var next = found.Count > count ? cursors.OfThreads(caller, page[^1].Position) : null;
        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsJsonAsync(
            new ThreadList([.. page.Select(t => new ThreadView(t.ThreadId, t.Title, t.CreatedAt, t.LastActivityAt))], next), http.RequestAborted);
    }

    private static async Task MessagesAsync(
        HttpContext http, string threadId, string? cursor, string? limit, RateLimits limits, ThreadReplay replay, PageCursors cursors, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        if (LimitOf(limit, MaxMessages) is not { } count)
        {
            await LimitError(MaxMessages).WriteAsync(http);
            return;
        }

        if (!ClientId.IsValid(threadId))
        {
            await ApiError.NotFound.WriteAsync(http); // no thread can have this id
            return;
        }

        int? before = null;
        if (!string.IsNullOrEmpty(cursor) && (before = cursors.MessagesBefore(caller, threadId, cursor)) is null)
        {
            await ApiError.Invalid(new FieldIssue("cursor", InvalidCursor)).WriteAsync(http);
            return;
        }

        MessagePage page;
        try
        {
            page = await replay.ReadAsync(caller, threadId, before, count, http.RequestAborted);
        }
        catch (NotFoundException)
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        var next = page.NextBeforeSeq is { } seq ? cursors.OfMessages(caller, threadId, seq) : null;
        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsJsonAsync(new MessageList(threadId, [.. page.Messages.Select(ViewOf)], next), http.RequestAborted);
    }

    private static async Task DeleteAsync(
        HttpContext http, string threadId, RateLimits limits, IThreadStore threads, RunRegistry runs, IAuditLog audit, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        if (!ClientId.IsValid(threadId))
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        // Not cancelled by a disconnect: afterwards it must be certain whether the thread is deleted.
        IReadOnlyList<RunId> running;
        try
        {
            running = await threads.DeleteAsync(caller, threadId, CancellationToken.None);
        }
        catch (NotFoundException)
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        foreach (var runId in running)
        {
            runs.Cancel(runId, CancelReason.Requested); // when another instance works on it, that one finds the note
        }

        using (var limit = new CancellationTokenSource(AuditTime))
        {
            await audit.WriteEventAsync(
                new AuditEvent("thread_deleted", caller.UserId, AuditOutcome.Succeeded)
                {
                    TenantId = caller.TenantId,
                    Payload = new Dictionary<string, object?> { ["threadId"] = threadId },
                },
                limit.Token);
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <returns>Null for anything but a whole number from 1 to <paramref name="max"/>.</returns>
    private static int? LimitOf(string? text, int max) =>
        string.IsNullOrEmpty(text) ? DefaultLimit
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit >= 1 && limit <= max ? limit
        : null;

    private static ApiError LimitError(int max) =>
        ApiError.Invalid(new FieldIssue("limit", string.Create(CultureInfo.InvariantCulture, $"must be a whole number from 1 to {max}")));

    private static MessageView ViewOf(ReplayedMessage message) => new(
        message.MessageId,
        message.RunId,
        message.Role,
        message.CreatedAt,
        message.Status,
        [.. message.Parts.Select(part => part.Name is null
            ? new PartView("text") { Text = part.Text ?? string.Empty }
            : new PartView("custom") { Name = part.Name, Value = part.Value ?? [] })]);

    /// <param name="Items">Newest activity first.</param>
    /// <param name="NextCursor">For the next page; null on the last one.</param>
    internal sealed record ThreadList(IReadOnlyList<ThreadView> Items, string? NextCursor);

    /// <param name="ThreadId">The thread.</param>
    /// <param name="Title">The first 60 characters of its first question.</param>
    /// <param name="CreatedAt">Start of the thread, UTC.</param>
    /// <param name="LastActivityAt">Start or end of its newest answer, UTC.</param>
    internal sealed record ThreadView(string ThreadId, string Title, DateTimeOffset CreatedAt, DateTimeOffset LastActivityAt);

    /// <param name="ThreadId">The thread.</param>
    /// <param name="Items">Newest first.</param>
    /// <param name="NextCursor">For the next page; null on the last one.</param>
    internal sealed record MessageList(string ThreadId, IReadOnlyList<MessageView> Items, string? NextCursor);

    /// <param name="MessageId">The message.</param>
    /// <param name="RunId">The run it belongs to.</param>
    /// <param name="Role">user or assistant.</param>
    /// <param name="CreatedAt">When it was stored, UTC.</param>
    /// <param name="Status">complete, cancelled or error.</param>
    /// <param name="Parts">Texts and colorfly.* parts in their order; empty for an answer that was stopped before it showed anything.</param>
    internal sealed record MessageView(
        string MessageId,
        string RunId,
        [property: Description("user or assistant.")] string Role,
        DateTimeOffset CreatedAt,
        [property: Description("complete, cancelled or error.")] string Status,
        IReadOnlyList<PartView> Parts);

    /// <summary>A text, or a <c>colorfly.*</c> event as it was sent during the run.</summary>
    /// <param name="Type">text or custom.</param>
    internal sealed record PartView([property: Description("text or custom.")] string Type)
    {
        [Description("For type text: what the user reads.")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Text { get; init; }

        [Description("For type custom: name of the CUSTOM event, colorfly.*.")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; init; }

        [Description("For type custom: the value of the event as described in contracts/events; a colorfly.file can also have expired: true.")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonObject? Value { get; init; }
    }
}
