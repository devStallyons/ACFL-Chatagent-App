using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>
/// Reads the memory of a thread for the model (E04 §3.2). <see cref="IRunStore"/> writes the messages. Like it, every
/// method throws <see cref="RunStoreException"/> when the database cannot be used.
/// </summary>
public interface IConversationStore
{
    /// <summary>
    /// The summary, the last query and the newest complete turns of the thread. When they do not fit into the input
    /// budget, the oldest turns are left out and the thread is marked for a summary (BR-CONV-E04-08).
    /// </summary>
    /// <param name="caller">Owner of the thread.</param>
    /// <param name="threadId">The thread of the run.</param>
    /// <param name="newMessage">The new question. The result does not contain it.</param>
    /// <param name="otherTokens">
    /// Estimated tokens of everything the caller adds itself: tools, system prompt and run context, and the room it wants
    /// to keep for the tool results of the run.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="NotFoundException">The thread is not one of the caller.</exception>
    Task<ConversationContext> BuildContextAsync(
        TenantUserContext caller, string threadId, string newMessage, int otherTokens, CancellationToken ct);
}

/// <param name="SummaryText">What happened before <paramref name="Turns"/>; null when there is no summary.</param>
/// <param name="LastQuery">The last query that gave an answer; null when there is none.</param>
/// <param name="Turns">Oldest first. Cancelled and failed runs are not among them, and neither are tool calls.</param>
/// <param name="EstimatedTokens">Everything together: the parts above, the new question and the other tokens.</param>
/// <param name="BudgetTokens">Input tokens one model call may have (<c>Memory:InputBudgetTokens</c>).</param>
/// <param name="DroppedTurns">Turns left out because of the budget.</param>
public sealed record ConversationContext(
    string? SummaryText,
    LastQuerySpec? LastQuery,
    IReadOnlyList<ConversationTurn> Turns,
    int EstimatedTokens,
    int BudgetTokens,
    int DroppedTurns)
{
    /// <summary>
    /// True when it is too much even without any turn. The run must then end as <c>INTERNAL</c> with the audit event
    /// <c>context_overflow</c>.
    /// </summary>
    public bool IsOverBudget => EstimatedTokens > BudgetTokens;
}

/// <summary>One finished run as the model sees it later (BR-CONV-E04-04).</summary>
/// <param name="Seq">Number of the answer in the thread.</param>
/// <param name="UserText">The question.</param>
/// <param name="AssistantText">
/// The answer as the model wrote it. Empty when only figures were shown; then there is an interpretation.
/// </param>
/// <param name="InterpretationText">The line that says how the question was understood; null when no data was read.</param>
public sealed record ConversationTurn(int Seq, string UserText, string AssistantText, string? InterpretationText);

/// <summary>Estimates tokens without a model call, rather too many than too few (BR-CONV-E04-06).</summary>
public interface ITokenEstimator
{
    int Estimate(string? text);
}
