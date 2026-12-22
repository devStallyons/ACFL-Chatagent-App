using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>Keeps the rolling summary of every thread up to date, in the background (E04 §3.3).</summary>
public interface ISummaryService
{
    /// <summary>
    /// The API calls it after a run has been stored as finished. Returns at once: whether a summary is due is checked in
    /// the background. Never throws.
    /// </summary>
    void RunFinished(RunContext run);
}

/// <summary>
/// Writes a summary with the model. E05 implements it; while none is registered, no summary is written and the oldest
/// turns are left out instead.
/// </summary>
public interface ISummaryWriter
{
    /// <summary>
    /// Any exception means no summary: the old one stays, and the next run of the thread tries again. The implementation
    /// passes its text through the output guard and throws when that finds something (FR-AGT-009), and it records the
    /// model call with purpose <c>summary</c>.
    /// </summary>
    Task<SummaryDraft> WriteAsync(SummaryRequest request, CancellationToken ct);
}

/// <param name="Run">The run that made the summary due; it has ended.</param>
/// <param name="PreviousSummary">The summary to continue, or null.</param>
/// <param name="Turns">The turns to add to it, oldest first.</param>
/// <param name="MaxTokens">
/// Longest summary, measured with <see cref="ITokenEstimator"/>; a longer one is refused. Ask the model for less.
/// </param>
public sealed record SummaryRequest(RunContext Run, string? PreviousSummary, IReadOnlyList<ConversationTurn> Turns, int MaxTokens);

/// <param name="Text">The whole new summary, which replaces the previous one.</param>
/// <param name="PromptVersion">At most 32 characters.</param>
/// <param name="InputTokens">Tokens of the model call.</param>
/// <param name="OutputTokens">Tokens of the model call.</param>
public sealed record SummaryDraft(string Text, string PromptVersion, int InputTokens, int OutputTokens);
