using System.Threading.Channels;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>
/// Summarises the older turns of a thread after a run (E04 §3.3), one thread after the other. What is lost, because the
/// queue is full or the process ends, is found again after the next run of the thread.
/// </summary>
internal sealed partial class SummaryService(
    SqlConversationStore store,
    ITokenEstimator tokens,
    IAuditLog audit,
    MemoryMetrics metrics,
    IOptions<MemoryOptions> options,
    ILogger<SummaryService> logger,
    ISummaryWriter? writer = null) : BackgroundService, ISummaryService
{
    private const int MaxQueued = 1_000;
    private const int MaxTurns = 100;
    private const int MaxPromptVersionLength = 32;

    private readonly Channel<RunContext> queue = Channel.CreateBounded<RunContext>(
        new BoundedChannelOptions(MaxQueued) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    private readonly MemoryOptions options = options.Value;

    public void RunFinished(RunContext run)
    {
        if (writer is not null)
        {
            queue.Writer.TryWrite(run);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (writer is null)
        {
            LogNoWriter();
            return;
        }

        try
        {
            await foreach (var run in queue.Reader.ReadAllAsync(stoppingToken))
            {
                await SummariseAsync(writer, run, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    /// <summary>Throws only when the host stops: any other exception would end the whole process.</summary>
    private async Task SummariseAsync(ISummaryWriter writer, RunContext run, CancellationToken ct)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["RunId"] = run.RunId.Value });
        try
        {
            var memory = await store.ReadForSummaryAsync(run.Caller, run.ThreadId, MaxTurns, ct);
            if (!IsDue(memory))
            {
                return;
            }

            var candidates = memory.Turns.SkipLast(options.SummaryKeepVerbatimTurns).ToList();
            var turns = TakeWhatFits(candidates, tokens.Estimate(memory.SummaryText));
            if (turns.Count == 0)
            {
                return;
            }

            var summary = await writer.WriteAsync(new(run, memory.SummaryText, turns, options.SummaryMaxTokens), ct);
            if (IsTooLong(summary))
            {
                // The model writes a little past the words it is asked for, and a summary grows with its thread: once it was
                // near its limit, most drafts went over it and were lost, and the thread forgot its middle (Hindi long-chat
                // run 2026-12-18: 44 of 52). The draft is written shorter once instead, as the summary so far.
                var shorter = await writer.WriteAsync(new(run, summary.Text, [], options.SummaryMaxTokens * 2 / 3), ct);
                summary = shorter with { InputTokens = summary.InputTokens + shorter.InputTokens, OutputTokens = summary.OutputTokens + shorter.OutputTokens };
            }

            if (ProblemOf(summary) is { } problem)
            {
                throw new InvalidOperationException(problem);
            }

            var version = memory.SummaryVersion + 1;
            if (await store.AddSummaryAsync(run, version, summary, turns[^1].Seq, stillDue: turns.Count < candidates.Count, ct))
            {
                metrics.SummaryWritten(run.Caller.TenantId);
                await AuditAsync(run, version, summary, turns[^1].Seq, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Without the message, which can quote the conversation.
            LogFailed(run.RunId, ex.GetType().Name);
            await MarkDueAsync(run, ct);
        }
    }

    /// <summary>
    /// BR-CONV-E04-07: a summary is due when the thread is marked for one, when 10 turns have come since the last one, or
    /// when summary, last query and history (blocks 3-5) take more than 60% of the budget.
    /// </summary>
    internal static bool IsDue(MemoryOptions options, bool marked, int turnsSinceSummary, int historyTokens) =>
        marked
        || turnsSinceSummary >= Math.Min(options.SummaryEveryTurns, options.HistoryTurns)
        || historyTokens > options.SummaryTriggerRatio * options.InputBudgetTokens;

    private bool IsDue(ThreadMemory memory) => IsDue(
        options,
        memory.SummaryDue,
        memory.Turns.Count,
        memory.FixedTokens + memory.Turns.TakeLast(options.HistoryTurns).Sum(store.TokensOf));

    /// <summary>The oldest turns up to half of the budget of a model call, and at least one. The rest follows after the next run.</summary>
    private List<ConversationTurn> TakeWhatFits(List<ConversationTurn> turns, int used)
    {
        var count = 0;
        while (count < turns.Count && (count == 0 || used + store.TokensOf(turns[count]) <= options.InputBudgetTokens / 2))
        {
            used += store.TokensOf(turns[count++]);
        }

        return turns.GetRange(0, count);
    }

    private bool IsTooLong(SummaryDraft summary) => tokens.Estimate(summary.Text) > options.SummaryMaxTokens;

    private string? ProblemOf(SummaryDraft summary) =>
        string.IsNullOrWhiteSpace(summary.Text) ? "The summary is empty."
        : IsTooLong(summary) ? "The summary is too long."
        : summary.PromptVersion is not { Length: > 0 and <= MaxPromptVersionLength } ? "The summary has no valid prompt version."
        : null;

    private async Task MarkDueAsync(RunContext run, CancellationToken ct)
    {
        try
        {
            await store.MarkSummaryDueAsync(run.Caller, run.ThreadId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogFailed(run.RunId, ex.GetType().Name);
        }
    }

    private async Task AuditAsync(RunContext run, int version, SummaryDraft summary, int coversUntilSeq, CancellationToken ct)
    {
        try
        {
            await audit.WriteEventAsync(
                new AuditEvent("summary_created", "system", AuditOutcome.Succeeded)
                {
                    TenantId = run.Caller.TenantId,
                    RunId = run.RunId.Value,
                    Payload = new Dictionary<string, object?>
                    {
                        ["threadId"] = run.ThreadId,
                        ["userCode"] = run.Caller.UserId,
                        ["version"] = version,
                        ["coversUntilSeq"] = coversUntilSeq,
                        ["promptVersion"] = summary.PromptVersion,
                        ["inputTokens"] = summary.InputTokens,
                        ["outputTokens"] = summary.OutputTokens,
                    },
                },
                ct);
        }
        catch (AuditWriteException)
        {
            LogNotAudited(run.RunId); // the summary itself is stored
        }
    }

    [LoggerMessage(EventId = 4001, EventName = "conv.no_summary_writer", Level = LogLevel.Information, Message = "No summary writer is registered: long threads lose their oldest turns")]
    private partial void LogNoWriter();

    [LoggerMessage(EventId = 4002, EventName = "conv.summary_failed", Level = LogLevel.Warning, Message = "No summary was written after run {runId}: {error}")]
    private partial void LogFailed(RunId runId, string error);

    [LoggerMessage(EventId = 4003, EventName = "conv.summary_not_audited", Level = LogLevel.Error, Message = "The audit event for the summary after run {runId} was not stored")]
    private partial void LogNotAudited(RunId runId);
}
