using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Catalogues;

/// <summary>A question with SQL that the guard accepts, approved by an admin, for the Tier 3 context (FR-CAT-011, E06 §3.7).</summary>
/// <param name="ExampleId">Id in <c>approved_example</c>.</param>
/// <param name="Key">Id in <c>examples/*.yaml</c> of the catalogue; null for an example added through the admin API.</param>
/// <param name="Question">At most 500 characters.</param>
/// <param name="Language"><c>en</c>, <c>hi</c> or <c>hinglish</c>.</param>
/// <param name="Sql">The SQL as it was approved.</param>
/// <param name="Tags">Words that help to find it.</param>
/// <param name="Views">The views it reads, as the guard found them.</param>
/// <param name="StoreVersion">The version of the example store in which it got this content.</param>
/// <param name="Status"><c>active</c> or <c>retired</c>.</param>
/// <param name="Source"><c>seed</c> (from the catalogue) or <c>review</c> (promoted or added by an admin).</param>
public sealed record ApprovedExample(
    Guid ExampleId,
    string? Key,
    string Question,
    string Language,
    string Sql,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Views,
    int StoreVersion,
    string Status,
    string Source,
    string ApprovedBy,
    DateTimeOffset ApprovedAt)
{
    public const string Active = "active";
    public const string Retired = "retired";

    public string? SourceRunId { get; init; }

    public Guid? PromotionId { get; init; }

    /// <summary>Why it was retired: the rule of the guard, the error of the describe check, or the admin.</summary>
    public string? RetiredReason { get; init; }

    /// <summary>Of <see cref="IExampleStore.Nearest"/>: 0-1, the best possible match being 1. 0 elsewhere.</summary>
    public double Score { get; init; }
}

/// <summary>The approved examples that the Tier 3 context shows (FR-CAT-011, E06 §5.5).</summary>
public interface IExampleStore
{
    /// <summary>
    /// The active examples nearest to the question by BM25 over question and tags, at most <paramref name="k"/> and at most
    /// <c>Catalogue:Examples:K</c>, each with a score of at least <c>Catalogue:Examples:MinScore</c>, the best first. Never a
    /// retired one.
    /// </summary>
    IReadOnlyList<ApprovedExample> Nearest(string question, int k = 5);
}

/// <summary>A new example: <c>POST /admin/v1/examples</c> <c>{question, language, sql, tags[]}</c> (E06 §5.6).</summary>
public sealed record ExampleInput(string Question, string Language, string Sql, IReadOnlyList<string> Tags);

/// <summary>An example of a bundle that was not taken, or one of the store that was retired.</summary>
/// <param name="Example">Id in <c>examples/*.yaml</c>, or the example id.</param>
/// <param name="Reason">The rule of the guard (for example <c>SELECT_INTO</c>) or <c>DESCRIBE_FAILED: ...</c>.</param>
public sealed record ExampleProblem(string Example, string Reason);

/// <summary>What a publish did to the example store (E06 §3.7 step 1, §8 example re-validation, E14 §8.3 promotion-apply-check).</summary>
/// <param name="StoreVersion">The version of the store after the publish.</param>
/// <param name="Active">Active examples after the publish.</param>
/// <param name="Added">Ids of examples of the bundle that are new or changed.</param>
/// <param name="Rejected">Examples of the bundle that failed the checks; they were not stored.</param>
/// <param name="Retired">Examples of the store that failed the checks again and were retired.</param>
/// <param name="AppliedPromotions">Promotions that the bundle holds; they are Applied now.</param>
public sealed record ExampleSyncReport(
    int StoreVersion,
    int Active,
    IReadOnlyList<string> Added,
    IReadOnlyList<ExampleProblem> Rejected,
    IReadOnlyList<ExampleProblem> Retired,
    IReadOnlyList<Guid> AppliedPromotions);

/// <summary>
/// The example store for admins: <c>GET/POST /admin/v1/examples</c>, <c>PATCH /admin/v1/examples/{id}</c> (E06 §5.6). Errors are
/// <see cref="TenantAdminException"/>: 400 with the field <c>sql</c> and the reason of the guard or the describe check, 404.
/// </summary>
public interface IExampleAdmin
{
    /// <param name="status"><c>active</c>, <c>retired</c> or null for both.</param>
    Task<Admin.AdminPage<ApprovedExample>> ListAsync(string? status, int page, int pageSize, CancellationToken ct);

    /// <summary>Checks the SQL with the guard (and with the describe check on the tenant, if one is given) and stores it active with the next store version.</summary>
    Task<ApprovedExample> AddAsync(ExampleInput input, TenantContext? validateTenant, Actor actor, CancellationToken ct);

    /// <summary>Sets <c>active</c> or <c>retired</c>; a retired example is never shown again until it is active.</summary>
    Task<ApprovedExample> SetStatusAsync(Guid exampleId, string status, Actor actor, CancellationToken ct);
}
