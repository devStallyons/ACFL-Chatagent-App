using System.Diagnostics;
using System.Text.Json;
using AGUI.Abstractions;
using Colorfly.Agent.Api.Telemetry;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Runs;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Takes a stored run from <c>RUN_STARTED</c> to its terminal event (E03 §3.1 steps 9-12). Whatever happens in between,
/// the run ends the same way: audit record, end in the database, usage, place in the limits given back, terminal event.
/// </summary>
internal sealed partial class RunExecutor(
    IRunStore store,
    RunRecorder recorder,
    IUsageRecorder usage,
    ISummaryService summaries,
    IShutdownCoordinator shutdown,
    RunRegistry runs,
    RunStatsSetting runStats,
    IRunStatsReader statsReader,
    ChatTelemetry telemetry,
    IOptions<ChatApiOptions> options,
    IHostEnvironment environment,
    TimeProvider time,
    ILogger<RunExecutor> logger)
{
    /// <summary>How long the agent core may take to stop after the cancellation (NFR-PERF-007).</summary>
    private static readonly TimeSpan StopTime = TimeSpan.FromSeconds(2);

    /// <summary>Limit for audit record and database together, so that a database that hangs does not hold the stream.</summary>
    private static readonly TimeSpan StoreTime = TimeSpan.FromSeconds(10);

    /// <summary>The same limit when the process is about to end.</summary>
    private static readonly TimeSpan StoreTimeAtShutdown = TimeSpan.FromSeconds(2);

    private const string RunStatsName = "colorfly.runStats";

    /// <summary>Limit for reading the statistics of the run, which no client needs.</summary>
    private static readonly TimeSpan StatsTime = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Custom events are checked against their schemas in Development, where tests and developers see a mistake.</summary>
    private readonly EventSchemas? schemas = environment.IsDevelopment() ? EventSchemas.Embedded : null;

    /// <param name="http">The request; its response must not have started.</param>
    /// <param name="context">The run, already stored as running.</param>
    /// <param name="turn">The question.</param>
    /// <param name="slot">Its place in the limits.</param>
    public async Task ExecuteAsync(HttpContext http, RunContext context, UserTurn turn, RunSlot slot)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["RunId"] = context.RunId.Value });
        var request = http.Features.Get<IHttpActivityFeature>()?.Activity;
        request?.SetTag(RunTagProcessor.RunId, context.RunId.Value).SetTag(RunTagProcessor.TenantId, context.Caller.TenantId);
        using var span = telemetry.StartSpan("agui.run");
        span?.SetTag(RunTagProcessor.RunId, context.RunId.Value)
            .SetTag("colorfly.thread_id", context.ThreadId)
            .SetTag(RunTagProcessor.TenantId, context.Caller.TenantId)
            .SetTag("colorfly.role", context.Caller.Role)
            .SetTag("colorfly.client", context.Caller.Client);

        // Disposed last: for the shutdown coordinator the run has then ended.
        using var run = new ActiveRun(context.RunId, context.Caller.TenantId, logger);
        runs.Add(run);
        telemetry.StreamOpened();
        try
        {
            shutdown.RegisterRun(context.RunId, run.Cancellation);
            using var disconnect = http.RequestAborted.Register(() => run.Cancel(CancelReason.Disconnected));
            var messageId = MessageId.NewAssistant();
            using var stream = new RunEventStream(
                http.Response, context, messageId, TimeSpan.FromSeconds(options.Value.HeartbeatSeconds), time, run, schemas);

            var result = await WorkAsync(http.RequestServices, context, turn, stream, run);
            var cancelled = run.Close();
            var (parts, leftOpen) = stream.Seal();
            if (cancelled is { } reason)
            {
                result = new(RunStatus.Cancelled, reason == CancelReason.Shutdown ? RunErrorCode.ServiceStopping : RunErrorCode.Cancelled) { Reason = reason };
                if (reason == CancelReason.Shutdown)
                {
                    LogCancelledOnShutdown(context.RunId.Value, context.Caller.TenantId, (long)(time.GetUtcNow() - context.StartedAt).TotalMilliseconds);
                }
            }
            else if (result.Status == RunStatus.Finished && leftOpen)
            {
                LogLeftOpen();
                result = new(RunStatus.Error, RunErrorCode.Internal);
            }

            // The core shows nothing before its tools have run, so the tool calls come first.
            var (toolParts, inputTokens, outputTokens) = context.Journal.Read();
            var ended = new EndedRun(context, result.Status, time.GetUtcNow(), messageId, [.. toolParts, .. parts])
            {
                Outcome = result.Outcome,
                Error = result.Error,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
            };
            var stages = stream.StagesMs;
            if (request is not null)
            {
                stages["auth"] = (int)Math.Max(0, (context.StartedAt.UtcDateTime - request.StartTimeUtc).TotalMilliseconds);
            }

            var (auditId, stored) = await StoreAsync(ended, turn, result.Reason, stages);
            if (!stored && result.Status == RunStatus.Finished)
            {
                // Without a record the answer does not count as given.
                result = new(RunStatus.Error, RunErrorCode.Internal);
            }

            if (result.Status == RunStatus.Finished)
            {
                summaries.RunFinished(context);
            }

            slot.Dispose(); // before the last event, after which the client may ask again at once
            LogEnded(result.Status, result.Error, auditId, (long)(ended.EndedAt - context.StartedAt).TotalMilliseconds);
            if (result.Error is { } code)
            {
                telemetry.CountError(RunErrorCodes.NameOf(code), context.Caller.TenantId);
                span?.SetTag("colorfly.error_code", RunErrorCodes.NameOf(code)).SetStatus(ActivityStatusCode.Error, RunErrorCodes.NameOf(code));
            }

            var shown = ended with { Status = result.Status, Outcome = result.Outcome };
            span?.SetTag("colorfly.outcome", RunRecorder.OutcomeOf(shown)).SetTag("colorfly.tier", result.Outcome?.Tier);
            telemetry.RunEnded(shown, stages, stream.FirstText);

            var stats = runStats.Emit && !stream.IsConnectionLost ? await RunStatsOfAsync(context) : null;
            await stream.FinishAsync(TerminalEventOf(context, result, auditId), stats);
        }
        finally
        {
            telemetry.StreamClosed();
            runs.Remove(run);
        }
    }

    /// <summary>Opens the stream and lets the agent core work until it is done, fails or is cancelled. Never throws.</summary>
    private async Task<RunResult> WorkAsync(IServiceProvider services, RunContext context, UserTurn turn, RunEventStream stream, ActiveRun run)
    {
        var ct = run.Cancellation.Token;
        try
        {
            await stream.StartAsync();
            if (turn.Resync)
            {
                await stream.SendMessagesAsync(await SnapshotAsync(services, context, ct), ct);
            }

            // On the thread pool, so that a core that blocks cannot hold up the cancellation.
            var core = Task.Run(() => AnswerAsync(services, context, turn, stream, ct), CancellationToken.None);
            await Task.WhenAny(core, Task.Delay(Timeout.InfiniteTimeSpan, ct));
            if (!core.IsCompleted)
            {
                try
                {
                    await core.WaitAsync(StopTime, time, CancellationToken.None);
                }
                catch (TimeoutException) when (!core.IsCompleted)
                {
                    LogDidNotStop();
                    _ = core.ContinueWith(
                        static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    return new(RunStatus.Error, RunErrorCode.Internal); // replaced by the cancellation
                }
            }

            var outcome = await core;
            if (outcome is not { Tier: null or 1 or 2 or 3 })
            {
                throw new InvalidOperationException("The agent core gave no valid outcome.");
            }

            return new(RunStatus.Finished, Error: null) { Outcome = outcome };
        }
        catch (Exception ex) when (RunFailure.Of(ex) is { } failure)
        {
            LogFailed(failure.Code, failure.Reason);
            return new(RunStatus.Error, failure.Code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || stream.IsConnectionLost)
        {
            run.Cancel(CancelReason.Disconnected); // without effect when it was cancelled for another reason
            return new(RunStatus.Error, RunErrorCode.Internal); // replaced by the cancellation
        }
        catch (Exception ex)
        {
            LogUnexpected(ex.GetType().FullName, ex.StackTrace);
            return new(RunStatus.Error, RunErrorCode.Internal);
        }
    }

    /// <summary>
    /// The last text messages of the thread before this run, oldest first, for <c>MESSAGES_SNAPSHOT</c> (E03 §3.4 3a). A new
    /// thread has none.
    /// </summary>
    private static async Task<IReadOnlyList<AGUIMessage>> SnapshotAsync(IServiceProvider services, RunContext context, CancellationToken ct)
    {
        const int Count = 20;
        var replay = services.GetRequiredService<ThreadReplay>();
        var found = new List<AGUIMessage>(Count);
        int? before = null;
        try
        {
            while (found.Count < Count)
            {
                var page = await replay.ReadAsync(context.Caller, context.ThreadId, before, 50, ct);
                foreach (var message in page.Messages.Where(m => m.RunId != context.RunId.Value))
                {
                    var text = string.Concat(message.Parts.Where(part => part.Name is null).Select(part => part.Text));
                    if (text.Length > 0 && found.Count < Count)
                    {
                        found.Add(message.Role == "user"
                            ? new AGUIUserMessage { Id = message.MessageId, Content = text }
                            : new AGUIAssistantMessage { Id = message.MessageId, Content = text });
                    }
                }

                if (page.NextBeforeSeq is not { } next)
                {
                    break;
                }

                before = next;
            }
        }
        catch (NotFoundException)
        {
            // A new thread.
        }

        found.Reverse();
        return found;
    }

    private static async Task<RunOutcome> AnswerAsync(IServiceProvider services, RunContext context, UserTurn turn, RunEventStream stream, CancellationToken ct)
    {
        foreach (var precondition in services.GetServices<IRunPrecondition>())
        {
            await precondition.CheckAsync(context, ct);
        }

        var core = services.GetService<IAgentRunner>() ?? throw new RunFailedException(RunErrorCode.LlmUnavailable, "no agent core is registered");
        var outcome = await core.RunAsync(context, turn, stream, ct);
        while (context.ClosingNotices.TryDequeue(out var notice))
        {
            await stream.SendAsync(notice, ct);
        }

        return outcome;
    }

    /// <summary>Writes the audit record, then the end of the run and the answer, and adds up the usage. Never throws.</summary>
    private async Task<(string? AuditId, bool Stored)> StoreAsync(
        EndedRun ended, UserTurn turn, CancelReason? reason, IReadOnlyDictionary<string, int> stages)
    {
        using var limit = new CancellationTokenSource(shutdown.DrainDeadline.IsCancellationRequested ? StoreTimeAtShutdown : StoreTime, time);
        string? auditId = null;
        try
        {
            auditId = await recorder.WriteAsync(ended, turn, EndReasonOf(reason), stages, limit.Token);
        }
        catch (Exception ex)
        {
            LogNotStored("audit record", ex.GetType().Name);
        }

        var stored = false;
        try
        {
            // Also without an audit record: a run that stays open would block its thread.
            var toStore = auditId is null && ended.Status == RunStatus.Finished
                ? ended with { Status = RunStatus.Error, Outcome = null, Error = RunErrorCode.Internal }
                : ended;
            stored = await store.EndAsync(toStore, limit.Token);
            if (!stored)
            {
                LogNotStored("end of the run", "it had already been ended");
            }
        }
        catch (Exception ex)
        {
            LogNotStored("end of the run", ex.GetType().Name);
        }

        // Before the place is given back: the budget check of the next run has to see what this one cost.
        await usage.RecordAsync(ended.Context.Caller.TenantId, ended.Context.StartedAt, limit.Token);
        return (auditId, stored && auditId is not null);
    }

    /// <summary><c>colorfly.runStats</c> (E03 §5.5.9); null when the figures cannot be read. Never throws.</summary>
    private async Task<CustomEvent?> RunStatsOfAsync(RunContext context)
    {
        try
        {
            using var limit = new CancellationTokenSource(StatsTime, time);
            var stats = await statsReader.ReadAsync(context.Caller.TenantId, context.RunId, limit.Token);
            var value = JsonSerializer.SerializeToElement(
                new RunStatsValue(
                    context.RunId.Value,
                    stats.LlmCalls,
                    stats.TokensIn,
                    stats.TokensCacheRead,
                    stats.TokensCacheWrite,
                    stats.TokensOut,
                    Math.Round(stats.CostUsd, 5),
                    stats.QueryMs,
                    (long)Math.Max(0, (time.GetUtcNow() - context.StartedAt).TotalMilliseconds)),
                Web);
            if (schemas?.Check(RunStatsName, value) is [_, ..] issues)
            {
                throw new InvalidOperationException(string.Join("; ", issues));
            }

            return new CustomEvent { Name = RunStatsName, Value = value };
        }
        catch (Exception ex)
        {
            LogNoStats(ex.GetType().Name);
            return null;
        }
    }

    private static string? EndReasonOf(CancelReason? reason) => reason switch
    {
        CancelReason.Requested => "requested",
        CancelReason.Disconnected => "disconnected",
        CancelReason.Shutdown => "shutdown",
        _ => null,
    };

    private static BaseEvent TerminalEventOf(RunContext context, RunResult result, string? auditId)
    {
        if (result.Error is { } code)
        {
            return new RunErrorEvent { Code = RunErrorCodes.NameOf(code), Message = RunErrorText.Of(code, auditId) };
        }

        var outcome = result.Outcome!;
        return new RunFinishedEvent
        {
            ThreadId = context.ThreadId,
            RunId = context.RunId.Value,
            Result = JsonSerializer.SerializeToElement(
                new FinishedResult(outcome.Tier, TierLabelOf(outcome.Tier), RunOutcomes.NameOf(outcome.Kind), auditId!), Web),
        };
    }

    // BR-AGT-002
    private static string? TierLabelOf(int? tier) => tier switch
    {
        1 => "Report",
        2 => "Defined metric",
        3 => "Generated, not verified",
        _ => null,
    };

    /// <param name="Status">A final state.</param>
    /// <param name="Error">Null when the run finished.</param>
    private sealed record RunResult(RunStatus Status, RunErrorCode? Error)
    {
        public RunOutcome? Outcome { get; init; }

        public CancelReason? Reason { get; init; }
    }

    private sealed record RunStatsValue(
        string RunId, int LlmCalls, long TokensIn, long TokensCacheRead, long TokensCacheWrite, long TokensOut, decimal CostUsd, long QueryMs, long ServerMs);

    private sealed record FinishedResult(int? Tier, string? TierLabel, string Outcome, string AuditId);

    /// <summary>E01 §8.3: one event for every run that the drain deadline of a shutdown cancelled.</summary>
    [LoggerMessage(EventId = 1007, EventName = "ops.run_cancelled_on_shutdown", Level = LogLevel.Warning, Message = "Run {RunId} of tenant {TenantId} was cancelled by the shutdown after {ElapsedMs} ms")]
    private partial void LogCancelledOnShutdown(string runId, Guid tenantId, long elapsedMs);

    [LoggerMessage(EventId = 3040, EventName = "api.run_ended", Level = LogLevel.Information, Message = "Run ended as {status} {code} after {durationMs} ms, audit record {auditId}")]
    private partial void LogEnded(RunStatus status, RunErrorCode? code, string? auditId, long durationMs);

    [LoggerMessage(EventId = 3041, EventName = "api.run_failed", Level = LogLevel.Warning, Message = "The run failed with {code}: {reason}")]
    private partial void LogFailed(RunErrorCode code, string reason);

    // Without the message of the exception, which can quote the question or a connection string.
    [LoggerMessage(EventId = 3042, EventName = "api.run_crashed", Level = LogLevel.Error, Message = "The run failed with {type}\n{stack}")]
    private partial void LogUnexpected(string? type, string? stack);

    [LoggerMessage(EventId = 3043, EventName = "api.run_did_not_stop", Level = LogLevel.Error, Message = "The agent core still works 2 s after the cancellation; the run ends without it")]
    private partial void LogDidNotStop();

    [LoggerMessage(EventId = 3044, EventName = "api.run_left_open", Level = LogLevel.Error, Message = "The agent core finished with an open step or text")]
    private partial void LogLeftOpen();

    [LoggerMessage(EventId = 3045, EventName = "api.run_not_stored", Level = LogLevel.Error, Message = "The {what} was not stored: {error}")]
    private partial void LogNotStored(string what, string error);

    [LoggerMessage(EventId = 3046, EventName = "api.run_stats_failed", Level = LogLevel.Warning, Message = "The run ends without colorfly.runStats: {error}")]
    private partial void LogNoStats(string error);
}
