using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>Everything the loop works with; the same for every run.</summary>
public sealed record LoopServices(
    IChatClient Model,
    IAgentDataSource Files,
    ToolRegistry Tools,
    IConversationStore Memory,
    ILastQuerySpecStore Queries,
    IResultStore Results,
    ITokenEstimator Tokens,
    OutputGuard Guard,
    IAnswerComposer Composer,
    IAuditLog Audit,
    LlmOptions Llm,
    LoopOptions Limits,
    InterpretationOptions Interpretation,
    TimeProvider Time)
{
    /// <summary>Entries a tenant has switched off, for the run context (E06 §3.5); null without overrides.</summary>
    public Catalogues.ITenantCatalogueNotes? CatalogueNotes { get; init; }

    /// <summary>Reads the days of the data while the model thinks; null: the first data tool reads them.</summary>
    public Catalogues.IDataDatesPrefetch? DataDates { get; init; }

    /// <summary>
    /// Turns the tokens in the texts of the model into values for the user (E15 FR-SEC-004 step 8). Without it every token
    /// is shown as <c>[masked]</c>.
    /// </summary>
    public Privacy.IPiiTokenizer? Pii { get; init; }

    /// <summary>Waits for the files of background exports before the run ends (E09 UC-EXP-02); null: no such files.</summary>
    public Exports.IPendingExports? PendingExports { get; init; }

    /// <summary>The model a run takes when it starts; null: <see cref="LlmOptions.ModelInUse"/>.</summary>
    public ModelSwitch? Models { get; init; }
}

/// <summary>
/// The agent core (E05 §3.2): answers one question with the model and the tools. The limits hold here, whatever the
/// model does.
/// </summary>
public sealed class AgentRunner(LoopServices services, ILogger<AgentRunner> logger) : IAgentRunner
{
    public async Task<RunOutcome> RunAsync(RunContext run, UserTurn turn, IRunEventSink events, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(events);

        // The time of the checks before the agent core counts as well.
        var left = run.StartedAt.AddSeconds(services.Limits.RunDeadlineSeconds) - services.Time.GetUtcNow();
        if (left <= TimeSpan.Zero)
        {
            throw new RunFailedException(RunErrorCode.LlmUnavailable, "the run deadline had passed before the first model call");
        }

        using var deadline = new CancellationTokenSource(left, services.Time);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        // Every text goes to the user de-tokenised and masked for the role (E15 FR-SEC-004 step 8, FR-SEC-005).
        var loop = new RunLoop(services, run, turn, new Privacy.PiiTextSink(events, services.Pii, run), logger, ct);
        string? error = null;
        try
        {
            return await loop.RunAsync(work.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            error = "deadline";
            throw new RunFailedException(
                loop.IsQuerying ? RunErrorCode.QueryTimeout : RunErrorCode.LlmUnavailable, "the run deadline has passed");
        }
        catch (LlmException ex)
        {
            error = ex.ErrorType;
            throw new RunFailedException(
                ex.Failure == LlmFailure.Rejected ? RunErrorCode.Internal : RunErrorCode.LlmUnavailable, ex.Message);
        }
        catch (Exception ex)
        {
            error = ex is RunFailedException failed ? RunErrorCodes.NameOf(failed.Code) : ex.GetType().Name;
            throw;
        }
        finally
        {
            // A cancelled run has to stop at once; its calls are in app.llm_call.
            if (!ct.IsCancellationRequested)
            {
                await loop.WriteSummaryAsync(error);
            }
        }
    }
}
