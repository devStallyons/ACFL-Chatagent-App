using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Admin;

/// <summary>A feedback row as the review queue shows it (E14 §3.7). The comment is masked.</summary>
/// <param name="TenantId">Public identifier of the tenant (tn_...); the internal id when the tenant is gone.</param>
/// <param name="Rating"><c>up</c> or <c>down</c>.</param>
/// <param name="Status"><c>Open</c>, <c>Reviewed</c>, <c>Promoted</c>, <c>Dismissed</c>, <c>Closed</c> (the user took the thumb down back), or null for a thumb up.</param>
public sealed record FeedbackItem(
    Guid FeedbackId,
    string TenantId,
    string RunId,
    string UserId,
    string Rating,
    string? Status,
    string? Cause,
    string? ReviewNote,
    string? Comment,
    DateTimeOffset CreatedAt,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAt);

/// <summary>What the run did, from its audit record (E13 <c>audit_run</c>): never result rows, the question masked.</summary>
/// <param name="Question">Masked: mail addresses, mobile numbers and ids are hidden.</param>
/// <param name="Interpretation">The interpretation line of the answer, masked; null when no data was read.</param>
/// <param name="MetricSpecJson">The Tier 2 spec as JSON.</param>
/// <param name="ParametersJson">The parameters of the Tier 1 report or of the query, as JSON.</param>
/// <param name="Sql">The final SQL of Tier 2 or 3.</param>
/// <param name="GuardOutcome"><c>accepted</c> or <c>rejected</c>.</param>
/// <param name="GuardReasonsJson">The rules of the guard that rejected attempts, as JSON.</param>
public sealed record FeedbackRunSummary(
    string Question,
    string? Interpretation,
    string Role,
    string Outcome,
    int? Tier,
    string? ReportId,
    string? MetricSpecJson,
    string? ParametersJson,
    string? Sql,
    string? GuardOutcome,
    string? GuardReasonsJson,
    int SqlAttempts,
    int? RowCount,
    bool? Truncated,
    string? ErrorCode,
    string CatalogueVersion,
    string PromptVersion,
    string ToolSchemaVersion,
    string BuildSha,
    DateTimeOffset StartedAt);

/// <summary><c>GET /admin/v1/feedback/{id}</c>: the feedback and the summary of its run (null while the run has no audit record).</summary>
public sealed record FeedbackDetail(FeedbackItem Feedback, FeedbackRunSummary? Run);

/// <summary>Filters of <c>GET /admin/v1/feedback</c>.</summary>
/// <param name="Status">An API status, case ignored.</param>
/// <param name="Rating"><c>up</c> or <c>down</c>.</param>
/// <param name="TenantId">Internal id of the tenant.</param>
/// <param name="From">Created at or after.</param>
/// <param name="To">Created before.</param>
public sealed record FeedbackFilter(string? Status, string? Rating, Guid? TenantId, DateTimeOffset? From, DateTimeOffset? To);

/// <summary><c>POST /admin/v1/feedback/{id}/promote</c> (E14 §5.2).</summary>
/// <param name="Target"><c>example</c> or <c>golden</c>.</param>
/// <param name="Sql">The corrected SQL; required for <c>example</c>.</param>
/// <param name="SpecJson">A Tier 1 report call or Tier 2 spec as JSON, for <c>golden</c> instead of SQL.</param>
/// <param name="ExpectedTier">1-3; required for <c>golden</c>, 3 or none for <c>example</c>.</param>
public sealed record PromotionInput(string Target, string Question, string? Sql, string? SpecJson, int? ExpectedTier, string Language, IReadOnlyList<string> Tags);

/// <summary>A promotion (E14 §6 <c>promotion</c>): Pending, Exported, Applied.</summary>
/// <param name="AppliedVersion">The catalogue version that holds it, once Applied.</param>
public sealed record Promotion(
    Guid PromotionId,
    Guid FeedbackId,
    string Target,
    string Status,
    string Question,
    string? Sql,
    string? SpecJson,
    int? ExpectedTier,
    string Language,
    IReadOnlyList<string> Tags,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExportedAt,
    string? AppliedVersion,
    DateTimeOffset? AppliedAt)
{
    public const string Pending = "Pending";
    public const string Exported = "Exported";
    public const string Applied = "Applied";
}

/// <summary>A file written by <c>promotions export</c>.</summary>
public sealed record ExportedPromotion(Guid PromotionId, string File);

/// <summary>
/// The thumbs-down review queue and its promotions (FR-ADM-007, E14 §3.7): the routes of <c>/admin/v1/feedback</c> and
/// <c>/admin/v1/promotions</c> and <c>colorfly-admin promotions</c>. Errors are <see cref="TenantAdminException"/>: 400 with
/// fields, 404, 409 for a state that does not allow the change.
/// </summary>
public interface IFeedbackReview
{
    /// <summary>Review causes of BR-ADM-E14-19.</summary>
    public static readonly IReadOnlyList<string> Causes =
        ["wrong_data", "wrong_interpretation", "should_have_clarified", "wrong_refusal", "slow", "format_or_display", "missing_report", "no_issue", "other"];

    public const int MaxNoteLength = 2_000;

    /// <summary>Newest first.</summary>
    Task<AdminPage<FeedbackItem>> ListAsync(FeedbackFilter filter, int page, int pageSize, CancellationToken ct);

    Task<FeedbackDetail> GetAsync(Guid feedbackId, CancellationToken ct);

    /// <summary>Records the cause: status Reviewed, or Dismissed for <c>no_issue</c>.</summary>
    Task<FeedbackItem> ReviewAsync(Guid feedbackId, string cause, string? note, Actor actor, CancellationToken ct);

    /// <summary>Checks the SQL with the guard and stores a Pending promotion; the feedback becomes Promoted.</summary>
    Task<Promotion> PromoteAsync(Guid feedbackId, PromotionInput input, Actor actor, CancellationToken ct);

    /// <summary>Oldest first, so that exports keep their order.</summary>
    Task<AdminPage<Promotion>> ListPromotionsAsync(string? status, string? target, int page, int pageSize, CancellationToken ct);

    Task<Promotion> GetPromotionAsync(Guid promotionId, CancellationToken ct);

    /// <summary>Writes every Pending promotion of the target as a YAML file in the repo format and marks it Exported.</summary>
    Task<IReadOnlyList<ExportedPromotion>> ExportAsync(string target, string folder, Actor actor, CancellationToken ct);
}
