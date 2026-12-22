namespace Colorfly.Agent.Core.Runs;

/// <summary>
/// Threads, runs and messages in the agent database (E03 §6, E04 §6). All methods throw <see cref="RunStoreException"/>
/// when the database cannot be used.
/// </summary>
public interface IRunStore
{
    /// <summary>
    /// Stores the run as <c>Running</c> together with the question, and creates the thread when its id is unused. All or
    /// nothing. The database guarantees one running run per thread and the unique run id.
    /// </summary>
    Task<RunStartResult> StartAsync(NewRun run, CancellationToken ct);

    /// <summary>
    /// Stores the end of a run and the assistant message. False when the run had already been ended, for example by the
    /// orphan sweep of another instance; nothing is changed then.
    /// </summary>
    Task<bool> EndAsync(EndedRun run, CancellationToken ct);

    /// <summary>Notes that the user wants to stop the run. The instance that works on it finds the note.</summary>
    Task<CancelRequestResult> RequestCancelAsync(TenantUserContext caller, RunId runId, CancellationToken ct);

    /// <summary>The running runs of an instance and a tenant that the user wants to stop.</summary>
    Task<IReadOnlyList<RunId>> GetCancelRequestsAsync(Guid tenantId, string instanceId, CancellationToken ct);

    /// <summary>Notes that the instance is alive.</summary>
    Task BeatAsync(string instanceId, CancellationToken ct);

    /// <summary>
    /// Runs still <c>Running</c> that were started before <paramref name="before"/> and belong to this instance or to one
    /// that has not been alive since then.
    /// </summary>
    /// <param name="job">The job that asks, on whose audited system connection all tenants are read.</param>
    Task<IReadOnlyList<OrphanedRun>> GetOrphanCandidatesAsync(Jobs.SystemJob job, string instanceId, DateTimeOffset before, CancellationToken ct);

    /// <summary>Ends an orphaned run as <c>Error</c> with code <c>INTERNAL</c>. False when it has ended meanwhile.</summary>
    Task<bool> EndOrphanAsync(Jobs.SystemJob job, RunId runId, DateTimeOffset endedAt, CancellationToken ct);
}

/// <param name="Context">The run.</param>
/// <param name="Turn">The question.</param>
/// <param name="ClientMessageId">Id of the user message as the client sent it.</param>
/// <param name="InstanceId">The instance that works on the run.</param>
public sealed record NewRun(RunContext Context, UserTurn Turn, string ClientMessageId, string InstanceId);

public enum RunStartResult
{
    Started,

    /// <summary>The thread belongs to another user or tenant.</summary>
    ThreadNotFound,

    /// <summary>The run id belongs to another user or tenant.</summary>
    RunIdNotFound,

    /// <summary>The caller has used the run id before.</summary>
    RunIdUsed,

    /// <summary>Another run works on the thread.</summary>
    ThreadBusy,

    /// <summary>The caller has deleted the thread (FR-API-015). The client gets the same 404 as for a thread of somebody else.</summary>
    ThreadDeleted,
}

/// <summary>State of a run (E03 §8.1). All but <see cref="Running"/> are final.</summary>
public enum RunStatus
{
    Running,
    Finished,
    Error,
    Cancelled,
}

/// <param name="Context">The run.</param>
/// <param name="Status">A final state.</param>
/// <param name="EndedAt">End of the run.</param>
/// <param name="AssistantMessageId">Id of the assistant message.</param>
/// <param name="Parts">The tool calls, then what the user has seen, in this order; may be empty.</param>
public sealed record EndedRun(
    RunContext Context, RunStatus Status, DateTimeOffset EndedAt, string AssistantMessageId, IReadOnlyList<MessagePart> Parts)
{
    /// <summary>Set for <see cref="RunStatus.Finished"/>.</summary>
    public RunOutcome? Outcome { get; init; }

    /// <summary>Set for every other status.</summary>
    public RunErrorCode? Error { get; init; }

    /// <summary>Input tokens of all model calls of the run; null when there was none.</summary>
    public int? InputTokens { get; init; }

    /// <summary>Output tokens of all model calls of the run; null when there was none.</summary>
    public int? OutputTokens { get; init; }
}

/// <summary>A part of a stored message: a text, or a product part, tool call or tool result with its name and JSON value.</summary>
/// <param name="Text">The text; null for every other part.</param>
/// <param name="Name">Name of the <c>colorfly.*</c> event or of the tool; null for a text.</param>
/// <param name="Json">Value of the event, arguments of the call or its result, as a JSON object; null for a text.</param>
/// <param name="Text">The text as the user sees it; null for every other part.</param>
public sealed record MessagePart(string? Text, string? Name = null, string? Json = null)
{
    /// <summary>
    /// The text as the model wrote it, with PII tokens (<c>llm_text</c>, BR-CONV-E04-18); null when it is
    /// <see cref="Text"/>.
    /// </summary>
    public string? LlmText { get; init; }

    public MessagePartType Type { get; init; } = Name is null ? MessagePartType.Text : MessagePartType.Custom;
}

public enum MessagePartType
{
    Text,
    ToolCall,
    ToolResult,

    /// <summary>A <c>colorfly.*</c> event.</summary>
    Custom,
}

public enum CancelRequestResult
{
    /// <summary>There is no such run.</summary>
    NotFound,

    /// <summary>The run belongs to another user or tenant. For the audit trail only: the caller must not see a difference.</summary>
    Foreign,

    Requested,

    // The run had ended before.
    Finished,
    Error,
    Cancelled,
}

public sealed record OrphanedRun(RunId RunId, Guid TenantId, string InstanceId, DateTimeOffset StartedAt);

/// <summary>
/// The agent database could not be used. Never has an inner exception: the text of a SQL error can name the server or the
/// login, or quote the question of the user.
/// </summary>
public sealed class RunStoreException(string message) : Exception(message);
