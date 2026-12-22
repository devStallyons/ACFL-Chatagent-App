using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AGUI.Abstractions;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Microsoft.AspNetCore.Http.Features;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// The AG-UI event stream of one run (E03 §5.2.4, §5.3). Every event is one SSE frame, written by one caller at a time
/// and flushed at once; between them a heartbeat keeps proxies from closing the connection. <see cref="FinishAsync"/>
/// sends the only terminal event, and nothing can follow it (BR-API-E03-19). With <c>schemas</c> (Development) a custom
/// event that does not match its schema is not sent: the call fails.
/// </summary>
/// <remarks>
/// <c>AGUI.Formatting</c> is not used: it escapes Devanagari, which must be sent as it is, and has no heartbeat.
/// </remarks>
internal sealed class RunEventStream(
    HttpResponse response,
    RunContext context,
    string firstMessageId,
    TimeSpan heartbeat,
    TimeProvider time,
    ActiveRun run,
    EventSchemas? schemas = null) : IRunEventSink, IDisposable
{
    /// <summary>How long the last event may wait for a client that does not read.</summary>
    private static readonly TimeSpan LastWriteTime = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions EventJson =
        new(AGUIJsonSerializerContext.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // JavaScriptEncoder: the stream is never HTML. The default encoder would escape every Hindi character.
    private static readonly JsonSerializerOptions ValueJson =
        new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly byte[] Ping = ": ping\n\n"u8.ToArray();

    /// <summary>How the value of a <c>colorfly.*</c> event is written, also outside the stream.</summary>
    internal static JsonSerializerOptions PartJson => ValueJson;

    private readonly CancellationToken connection = response.HttpContext.RequestAborted;
    private readonly CancellationToken cancelled = run.Cancellation.Token;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource ended = new();
    private readonly Lock gate = new();
    private readonly List<MessagePart> parts = [];
    private readonly Dictionary<string, TimeSpan> stages = [];
    private long stepStart;
    private StringBuilder? openText;
    private string? openModelText;
    private RunStep? openStep;
    private string? nextMessageId = firstMessageId;
    private bool isSealed;
    private bool finished;

    public bool IsConnectionLost => connection.IsCancellationRequested;

    /// <summary>From the start of the run to the first piece of text; null when there was none.</summary>
    public TimeSpan? FirstText { get; private set; }

    /// <summary>Milliseconds by step; read it after <see cref="Seal"/>.</summary>
    public Dictionary<string, int> StagesMs => stages.ToDictionary(stage => stage.Key, stage => (int)stage.Value.TotalMilliseconds);

    /// <summary>Sends the headers and <c>RUN_STARTED</c>, and starts the heartbeat.</summary>
    public async Task StartAsync()
    {
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers.CacheControl = "no-cache, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        response.Headers["X-Colorfly-Run-Id"] = context.RunId.Value;
        if (HttpProtocol.IsHttp11(response.HttpContext.Request.Protocol))
        {
            response.Headers.Connection = "keep-alive";
        }

        response.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        // Also for a run that has just been cancelled: no stream begins with the terminal event.
        await WriteFrameAsync(FrameOf(new RunStartedEvent { ThreadId = context.ThreadId, RunId = context.RunId.Value }), connection);
        _ = PingAsync(ended.Token);
    }

    /// <summary><c>MESSAGES_SNAPSHOT</c>: only right after <c>RUN_STARTED</c> (E03 §5.3, §5.4).</summary>
    public Task SendMessagesAsync(IReadOnlyList<AGUIMessage> messages, CancellationToken ct) => WriteAsync(
        new MessagesSnapshotEvent { Messages = [.. messages] },
        () => Require(openStep is null && openText is null && parts.Count == 0 && stages.Count == 0, "The snapshot comes before everything else."),
        ct);

    public Task StartStepAsync(RunStep runStep, CancellationToken ct) => WriteAsync(
        new StepStartedEvent { StepName = NameOf(runStep) },
        () =>
        {
            Require(openStep is null && openText is null, "A step or text is still open.");
            openStep = runStep;
            stepStart = time.GetTimestamp();
        },
        ct);

    public Task FinishStepAsync(RunStep runStep, CancellationToken ct) => WriteAsync(
        new StepFinishedEvent { StepName = NameOf(runStep) },
        () =>
        {
            Require(openStep == runStep && openText is null, "The step is not open, or a text in it is.");
            CloseStep(runStep);
        },
        ct);

    public Task<string> SendTextAsync(IAsyncEnumerable<string> chunks, CancellationToken ct) => SendTextAsync(chunks, null, ct);

    public async Task<string> SendTextAsync(IAsyncEnumerable<string> chunks, string? modelText, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        // The first text gets the id under which the whole answer is stored.
        var messageId = Interlocked.Exchange(ref nextMessageId, null) ?? MessageId.NewAssistant();
        await WriteAsync(
            new TextMessageStartEvent { MessageId = messageId, Role = "assistant" },
            () =>
            {
                Require(openText is null, "A text is still open.");
                openText = new StringBuilder();
                openModelText = modelText;
            },
            ct);
        await foreach (var chunk in chunks.WithCancellation(ct))
        {
            if (!string.IsNullOrEmpty(chunk))
            {
                await WriteAsync(
                    new TextMessageContentEvent { MessageId = messageId, Delta = chunk },
                    () =>
                    {
                        openText!.Append(chunk);
                        FirstText ??= time.GetUtcNow() - context.StartedAt;
                    },
                    ct);
            }
        }

        await WriteAsync(new TextMessageEndEvent { MessageId = messageId }, StoreText, ct);
        return messageId;
    }

    public Task SendAsync(RunPart part, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(part);

        // The rows and their notes are kept under the result handle, not with the message (BR-CONV-E04-18).
        var stored = part is TablePart table ? table with { Rows = [], CellNotes = null } : part;
        var value = JsonSerializer.SerializeToElement(part, part.GetType(), ValueJson);
        if (schemas?.Check(part.EventName, value) is [_, ..] issues)
        {
            throw new InvalidOperationException($"{part.EventName} does not match its schema: {string.Join("; ", issues)}");
        }

        var json = JsonSerializer.Serialize(stored, stored.GetType(), ValueJson);
        return WriteAsync(
            new CustomEvent { Name = part.EventName, Value = value },
            () =>
            {
                Require(openText is null, "A text is still open.");
                parts.Add(new(Text: null, part.EventName, json));
            },
            ct);
    }

    /// <summary>Takes no more parts. Gives what the user has seen, and whether a step or text was left open.</summary>
    public (IReadOnlyList<MessagePart> Parts, bool LeftOpen) Seal()
    {
        lock (gate)
        {
            isSealed = true;
            var leftOpen = openStep is not null || openText is not null;
            if (openStep is { } step)
            {
                CloseStep(step);
            }

            if (openText is not null)
            {
                StoreText();
            }

            return ([.. parts], leftOpen);
        }
    }

    /// <summary>Sends the terminal event as the last one. Never throws: a client that is gone gets nothing.</summary>
    /// <param name="terminal">RUN_FINISHED or RUN_ERROR.</param>
    /// <param name="before">An event that comes right before it, after everything of the agent core.</param>
    public async Task FinishAsync(BaseEvent terminal, BaseEvent? before = null)
    {
        Seal();
        await ended.CancelAsync();
        if (connection.IsCancellationRequested || !await writer.WaitAsync(LastWriteTime, CancellationToken.None))
        {
            response.HttpContext.Abort(); // an earlier event is still waiting for the client
            return;
        }

        try
        {
            if (finished)
            {
                return;
            }

            finished = true;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(connection);
            limit.CancelAfter(LastWriteTime);
            await WriteFrameAsync(before is null ? FrameOf(terminal) : [.. FrameOf(before), .. FrameOf(terminal)], limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            response.HttpContext.Abort();
        }
        finally
        {
            writer.Release();
        }
    }

    // The semaphore is not disposed: an agent core that did not stop in time may still wait for it.
    public void Dispose() => ended.Dispose();

    private static string NameOf(RunStep step) => step switch
    {
        RunStep.Understanding => "understanding",
        RunStep.Querying => "querying",
        RunStep.Composing => "composing",
        RunStep.Exporting => "exporting",
        _ => throw new ArgumentOutOfRangeException(nameof(step), step, null),
    };

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static byte[] FrameOf(BaseEvent item) => [.. "data: "u8, .. JsonSerializer.SerializeToUtf8Bytes(item, EventJson), .. "\n\n"u8];

    private async Task WriteFrameAsync(byte[] frame, CancellationToken ct)
    {
        try
        {
            await response.Body.WriteAsync(frame, ct);
            await response.Body.FlushAsync(ct);
        }
        catch (IOException)
        {
            run.Cancel(CancelReason.Disconnected);
            throw new OperationCanceledException("The client is gone.");
        }
    }

    private void CloseStep(RunStep step)
    {
        openStep = null;
        stages[NameOf(step)] = stages.GetValueOrDefault(NameOf(step)) + time.GetElapsedTime(stepStart);
    }

    private void StoreText()
    {
        // The text with the tokens of the model, when it has any, is what the history of the model gets (BR-CONV-E04-18).
        if (openText is { Length: > 0 })
        {
            parts.Add(new(openText.ToString()) { LlmText = openModelText });
        }

        openText = null;
        openModelText = null;
    }

    /// <param name="item">The event.</param>
    /// <param name="record">Checks the order and notes the event, under the lock.</param>
    /// <param name="ct">Token of the caller.</param>
    private async Task WriteAsync(BaseEvent item, Action record, CancellationToken ct)
    {
        var frame = FrameOf(item);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, cancelled);
        await writer.WaitAsync(either.Token);
        try
        {
            lock (gate)
            {
                either.Token.ThrowIfCancellationRequested();
                if (isSealed)
                {
                    throw new OperationCanceledException("The run has ended.");
                }

                record();
            }

            // From here only a lost connection stops the write: half a frame would break the stream.
            await WriteFrameAsync(frame, connection);
        }
        finally
        {
            writer.Release();
        }
    }

    private async Task PingAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(heartbeat, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await writer.WaitAsync(ct);
                try
                {
                    await WriteFrameAsync(Ping, connection);
                }
                finally
                {
                    writer.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The run has ended or the client is gone.
        }
    }
}
