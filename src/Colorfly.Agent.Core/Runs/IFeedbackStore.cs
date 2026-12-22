using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Core.Runs;

public enum FeedbackRating
{
    Up,
    Down,
}

/// <param name="RunId">The answer that is rated.</param>
/// <param name="Rating">Thumb up or down.</param>
/// <param name="Comment">1 to <see cref="MaxCommentLength"/> characters, or null. Can hold personal data: never log it.</param>
public sealed record Feedback(RunId RunId, FeedbackRating Rating, string? Comment)
{
    public const int MaxCommentLength = 1_000;
}

/// <summary>What users think of their answers (FR-ANS-008). The review of it belongs to E14.</summary>
public interface IFeedbackStore
{
    /// <summary>
    /// Stores the rating of a run, or replaces the one the caller gave before. A thumb down opens an item in the review
    /// queue; a thumb up closes one that nobody has looked at yet.
    /// </summary>
    /// <returns>The id of the feedback; null when the run is still running or was cancelled, and so has no answer to rate.</returns>
    /// <exception cref="NotFoundException">The run is not one of the caller.</exception>
    /// <exception cref="RunStoreException">The database cannot be used.</exception>
    Task<Guid?> SaveAsync(TenantUserContext caller, Feedback feedback, CancellationToken ct);
}
