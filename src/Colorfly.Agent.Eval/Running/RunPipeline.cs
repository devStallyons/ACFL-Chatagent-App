using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Eval.Running;

/// <summary>Name of this process in the tables of the runs.</summary>
internal sealed record EvalInstance(string Name);

/// <param name="Context">The run.</param>
/// <param name="Outcome">Null when it failed.</param>
/// <param name="Error">Null when it finished.</param>
/// <param name="Reason">For people: why it failed. Never has data.</param>
/// <param name="Parts">What the user would have seen.</param>
/// <param name="FirstText">Time to the first text.</param>
/// <param name="Total">Duration.</param>
internal sealed record PipelineResult(
    RunContext Context, RunOutcome? Outcome, RunErrorCode? Error, string? Reason, IReadOnlyList<MessagePart> Parts, TimeSpan? FirstText, TimeSpan Total)
{
    public bool IsStoreError { get; init; }
}

/// <summary>
/// Takes a run through the same stations as the API does, without HTTP: stored with its question, preconditions with the
/// row scope, work, audit record, end and answer stored, usage added up. Only the rate limits are left out
/// (BR-ADM-E14-13).
/// </summary>
internal sealed class RunPipeline(
    IRunStore store, IEnumerable<IRunPrecondition> preconditions, RunRecorder recorder, IUsageRecorder usage, EvalInstance instance, TimeProvider time)
{
    private static readonly TimeSpan StoreTime = TimeSpan.FromSeconds(10);

    /// <exception cref="OperationCanceledException">The evaluation was cancelled; the run is stored as cancelled.</exception>
    public async Task<PipelineResult> RunAsync(
        RunContext context, UserTurn turn, Func<RecordingSink, CancellationToken, Task<RunOutcome>> work, CancellationToken ct)
    {
        var sink = new RecordingSink(time);
        try
        {
            var started = await store.StartAsync(new(context, turn, $"msg_{context.RunId.Value}", instance.Name), ct);
            if (started != RunStartResult.Started)
            {
                return Failed($"the run was not stored: {started}") with { IsStoreError = true };
            }
        }
        catch (RunStoreException ex)
        {
            return Failed(ex.Message) with { IsStoreError = true };
        }

        RunOutcome? outcome = null;
        RunErrorCode? error = null;
        string? reason = null;
        try
        {
            foreach (var precondition in preconditions)
            {
                await precondition.CheckAsync(context, ct);
            }

            outcome = await work(sink, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error = RunErrorCode.Cancelled;
        }
        catch (Exception ex)
        {
            var failure = RunFailure.Of(ex);
            (error, reason) = (failure?.Code ?? RunErrorCode.Internal, failure?.Reason ?? ex.GetType().Name); // another message can quote data
        }

        var total = sink.Elapsed;
        var (toolParts, inputTokens, outputTokens) = context.Journal.Read();
        var status = error switch { null => RunStatus.Finished, RunErrorCode.Cancelled => RunStatus.Cancelled, _ => RunStatus.Error };
        var ended = new EndedRun(context, status, time.GetUtcNow(), MessageId.NewAssistant(), [.. toolParts, .. sink.Parts])
        {
            Outcome = outcome,
            Error = error,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
        };
        var storeError = await StoreAsync(ended, turn, sink.StagesMs);
        ct.ThrowIfCancellationRequested();
        return storeError is null
            ? new(context, outcome, error, reason, sink.Parts, sink.FirstText, total)
            : Failed(storeError) with { IsStoreError = true };

        PipelineResult Failed(string why) => new(context, null, RunErrorCode.Internal, why, [], null, sink.Elapsed);
    }

    /// <summary>Also after a cancellation. Without an audit record or a stored answer the question does not count as answered.</summary>
    private async Task<string?> StoreAsync(EndedRun ended, UserTurn turn, IReadOnlyDictionary<string, int> stages)
    {
        using var limit = new CancellationTokenSource(StoreTime, time);
        string? problem = null;
        try
        {
            await recorder.WriteAsync(ended, turn, ended.Status == RunStatus.Cancelled ? "requested" : null, stages, limit.Token);
        }
        catch (Exception ex) when (ex is AuditWriteException or OperationCanceledException)
        {
            problem = "the audit record was not stored";
            if (ended.Status == RunStatus.Finished)
            {
                ended = ended with { Status = RunStatus.Error, Outcome = null, Error = RunErrorCode.Internal };
            }
        }

        try
        {
            if (!await store.EndAsync(ended, limit.Token))
            {
                problem ??= "the run had been ended by another process";
            }
        }
        catch (Exception ex) when (ex is RunStoreException or OperationCanceledException)
        {
            problem ??= "the end of the run was not stored";
        }

        await usage.RecordAsync(ended.Context.Caller.TenantId, ended.Context.StartedAt, limit.Token);
        return problem;
    }
}
