using System.Collections.Concurrent;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.Core.Runs;

/// <summary>The agent core:answers one question. E05 implements it.</summary>
public interface IAgentRunner
{
    /// <summary>
    /// Works on the turn and sends what the user sees to <paramref name="events"/>. The API sends the first and the last
    /// event of the run itself.
    /// </summary>
    /// <param name="run">The run, with the tenant and the user it works for.</param>
    /// <param name="turn">The new question. Earlier turns come from the server's own store, never from the client.</param>
    /// <param name="events">Where the answer goes.</param>
    /// <param name="ct">
    /// Cancelled when the user stops the run, the client disconnects or the service stops. All work must have ended
    /// within 2 s (NFR-PERF-007).
    /// </param>
    /// <exception cref="RunFailedException">The run ends with this error code; any other exception ends it as <c>INTERNAL</c>.</exception>
    Task<RunOutcome> RunAsync(RunContext run, UserTurn turn, IRunEventSink events, CancellationToken ct);
}

/// <summary>
/// A condition checked after the run has started and before the agent core is called. They run in the order of their
/// registration: first the monthly budget (E13, <see cref="RunErrorCode.BudgetExceeded"/>), then the row scope of the
/// user (E15, <see cref="RunErrorCode.ScopeUnresolved"/>).
/// </summary>
public interface IRunPrecondition
{
    /// <exception cref="RunFailedException">The run may not go on.</exception>
    Task CheckAsync(RunContext run, CancellationToken ct);
}

public sealed record RunContext(RunId RunId, string ThreadId, TenantUserContext Caller, DateTimeOffset StartedAt)
{
    /// <summary>A question of an evaluation (E14): counted on its own, and not against the budget of the tenant.</summary>
    public bool IsEval { get; init; }

    /// <summary>For an evaluation: the time that "today" and "this month" mean. The run is still stored with the real time.</summary>
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>
    /// The data files and the catalogue the run started with (BR-CAT-E06-13): a catalogue published while it runs does not
    /// change it. Null until the agent core has started.
    /// </summary>
    public AgentLoop.AgentData? Data => pinned;

    /// <summary>Keeps the first data files the run is given, and returns them.</summary>
    public AgentLoop.AgentData PinData(AgentLoop.AgentData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Interlocked.CompareExchange(ref pinned, data, null) ?? data;
    }

    private AgentLoop.AgentData? pinned;

    /// <summary>Where the agent core notes its tool calls and tokens.</summary>
    public RunJournal Journal { get; } = new();

    /// <summary>
    /// Notices that a check before the agent core leaves for the end of the answer, such as <c>BUDGET_WARNING</c>
    /// (E13 §3.3, 2a). They are sent after the content of an answer that did not fail.
    /// </summary>
    public ConcurrentQueue<NoticePart> ClosingNotices { get; } = new();

    /// <summary>The rows the user may see; null until the run precondition of E15 has resolved them.</summary>
    public HierarchyScope? Scope { get; private set; }

    /// <summary>For everything that reads data: no scope, no query.</summary>
    /// <exception cref="RunFailedException">There is no scope.</exception>
    public HierarchyScope RequireScope() =>
        Scope ?? throw new RunFailedException(RunErrorCode.ScopeUnresolved, "The run has no row scope.");

    /// <exception cref="InvalidOperationException">The run already has one, or it belongs to somebody else.</exception>
    public void SetScope(HierarchyScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (Scope is not null || scope.UserCode != Caller.UserId || scope.Role != Caller.Role)
        {
            throw new InvalidOperationException("The scope does not fit the run.");
        }

        Scope = scope;
    }
}

public enum InputMode
{
    Text,
    Voice,
}

/// <summary>The new question of the user, and the only text of the request that may reach the model (BR-API-E03-08).</summary>
/// <param name="Text">1-2,000 code points, trimmed, NFC.</param>
public sealed record UserTurn(string Text)
{
    public InputMode InputMode { get; init; }

    /// <summary>For the audit trail: the transcription the text came from (E12).</summary>
    public string? TranscriptionId { get; init; }

    /// <summary>Set when the text answers a clarification question.</summary>
    public ClarificationReply? Clarification { get; init; }

    /// <summary>The app lost its copy of the thread: the stream begins with <c>MESSAGES_SNAPSHOT</c> (E03 §3.4 3a, MVP).</summary>
    public bool Resync { get; init; }
}

/// <param name="ClarificationId">Id of the question, as the client sent it.</param>
/// <param name="OptionId">The chosen option; null for free text.</param>
public sealed record ClarificationReply(string ClarificationId, string? OptionId);

/// <summary>How a run ended that did not fail (DR-0097).</summary>
public enum RunOutcomeKind
{
    Answered,
    Clarified,
    Refused,

    /// <summary>A confirmation card was sent.</summary>
    Proposed,
}

/// <param name="Kind">What the user got.</param>
/// <param name="Tier">1, 2 or 3; null when no data was queried.</param>
public sealed record RunOutcome(RunOutcomeKind Kind, int? Tier);

/// <summary>Wire and database spelling of the outcomes.</summary>
public static class RunOutcomes
{
    public static string NameOf(RunOutcomeKind kind) => kind switch
    {
        RunOutcomeKind.Answered => "answered",
        RunOutcomeKind.Clarified => "clarified",
        RunOutcomeKind.Refused => "refused",
        RunOutcomeKind.Proposed => "proposed",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
