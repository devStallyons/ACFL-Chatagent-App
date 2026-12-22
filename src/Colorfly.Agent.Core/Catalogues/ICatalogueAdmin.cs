using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Catalogues;

/// <summary>
/// Versions of the catalogue (E14 §3.3, E06 §3.4): publish, list, activate and validate. The CLI and the routes of
/// <c>/admin/v1/catalogue</c> call the same methods. Errors are <see cref="TenantAdminException"/> (400 VALIDATION_FAILED with
/// <see cref="TenantAdminException.Fields"/>, 404 NOT_FOUND) and <see cref="TenantDbUnavailableException"/> (503); after any of
/// them nothing was stored and nothing activated.
/// </summary>
public interface ICatalogueAdmin
{
    /// <summary><c>POST /admin/v1/catalogue/versions</c>, <c>colorfly-admin catalogue publish</c>.</summary>
    /// <param name="bundle">The zip: at most <c>Catalogue:MaxBundleBytes</c>, read once.</param>
    /// <param name="options">Where to validate it, and whether to activate it.</param>
    /// <param name="actor">Who publishes.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The stored version: Active, or Validated after a dry run or tenant issues.</returns>
    Task<CataloguePublishResult> PublishAsync(Stream bundle, CataloguePublishOptions options, Actor actor, CancellationToken ct);

    /// <summary><c>GET /admin/v1/catalogue/versions</c>, <c>catalogue list</c>: newest first.</summary>
    Task<CataloguePage<CatalogueVersionInfo>> ListVersionsAsync(int page, int pageSize, CancellationToken ct);

    /// <summary>Every publish, also the rejected ones (E06 <c>catalogue_publication</c>): newest first.</summary>
    Task<CataloguePage<CataloguePublication>> ListPublicationsAsync(int page, int pageSize, CancellationToken ct);

    /// <summary><c>GET /admin/v1/catalogue</c>: the Active version, or the files of the image when none is.</summary>
    Task<ActiveCatalogue> GetActiveAsync(CancellationToken ct);

    /// <summary><c>POST /admin/v1/catalogue/versions/{version}/activate</c>, <c>catalogue activate</c> (also rollback).</summary>
    /// <exception cref="TenantAdminException">404 when there is no such version.</exception>
    Task<CatalogueVersionInfo> ActivateAsync(string version, Actor actor, CancellationToken ct);

    /// <summary><c>POST /admin/v1/catalogue/validate</c>: a stored version (default: the active one) against a tenant DB.</summary>
    /// <exception cref="TenantAdminException">404 when there is no such version.</exception>
    /// <exception cref="TenantDbUnavailableException">The tenant DB cannot be reached.</exception>
    Task<CatalogueValidation> ValidateAsync(TenantContext tenant, string? version, Actor actor, CancellationToken ct);
}

/// <param name="ValidateTenant">Tenant DB to check the bundle against (FR-CAT-009); null checks the files only.</param>
/// <param name="DryRun">Store as Validated, do not activate.</param>
/// <param name="Force">Activate even when the tenant check found issues.</param>
public sealed record CataloguePublishOptions(TenantContext? ValidateTenant = null, bool DryRun = false, bool Force = false);

/// <summary>Response of a publish: <c>201 {version, gitSha, status, entries, validation}</c>.</summary>
/// <param name="Version">For example <c>1.5.0+abc1234.0123456789ab</c>: semver, git SHA (7) and the bundle SHA-256 (12).</param>
/// <param name="Semver">Version of the content, from the manifest.</param>
/// <param name="GitSha">Commit the bundle was built from.</param>
/// <param name="Status"><c>Active</c> or <c>Validated</c>.</param>
/// <param name="Entries">Counts of the bundle.</param>
/// <param name="Validation">The tenant check; null without one.</param>
/// <param name="Warnings">Findings that do not stop the bundle.</param>
/// <param name="AlreadyStored">The same bundle was published before; nothing new was stored.</param>
public sealed record CataloguePublishResult(
    string Version,
    string Semver,
    string GitSha,
    string Status,
    CatalogueEntryCounts Entries,
    CatalogueValidation? Validation,
    IReadOnlyList<string> Warnings,
    bool AlreadyStored)
{
    /// <summary>What the publish did to the example store; null when the version was not activated.</summary>
    public ExampleSyncReport? Examples { get; init; }
}

public sealed record CatalogueEntryCounts(int Reports, int Metrics, int Dimensions);

/// <param name="Tenant">Identifier of the tenant checked.</param>
/// <param name="Passed">No error.</param>
/// <param name="Issues">One per problem, with the entry and column where known.</param>
public sealed record CatalogueValidation(string Tenant, bool Passed, IReadOnlyList<CatalogueIssue> Issues);

/// <param name="EntryId">Catalogue entry, or null for a problem of a database object alone.</param>
/// <param name="DbObject">Database object such as <c>ai.v_kpi_daily</c>, where known; <c>object</c> in JSON (E14 §5.2).</param>
/// <param name="Column">Column or field, where known.</param>
/// <param name="Problem">What is wrong.</param>
/// <param name="Level"><c>error</c> or <c>warning</c>.</param>
public sealed record CatalogueIssue(
    string? EntryId, [property: JsonPropertyName("object")] string? DbObject, string? Column, string Problem, string Level = "error");

/// <summary>A row of <c>catalogue_version</c> without the bundle.</summary>
/// <param name="Status"><c>Validated</c>, <c>Active</c> or <c>Retired</c> (E06 "superseded").</param>
public sealed record CatalogueVersionInfo(
    string Version,
    string Semver,
    string GitSha,
    string Status,
    string Sha256,
    CatalogueEntryCounts Entries,
    CatalogueValidation? Validation,
    string PublishedBy,
    DateTimeOffset PublishedAt,
    DateTimeOffset? ActivatedAt);

/// <summary>One publish attempt.</summary>
/// <param name="Version">Null when the bundle could not be read.</param>
/// <param name="Outcome"><c>active</c>, <c>validated</c> or <c>rejected</c>.</param>
/// <param name="Errors">Why it was rejected.</param>
public sealed record CataloguePublication(
    Guid PublicationId, string? Version, string BundleSha256, string Outcome, IReadOnlyList<string> Errors, string PublishedBy, DateTimeOffset PublishedAt);

/// <summary>What <c>GET /admin/v1/catalogue</c> shows.</summary>
/// <param name="Version">The Active version, or the version of the files when none is published.</param>
/// <param name="Source"><c>published</c> or <c>files</c>.</param>
/// <param name="EntryIds">Reports, metrics and dimensions, sorted.</param>
/// <param name="LoadedVersion">What this instance has loaded now; differs from <paramref name="Version"/> until its next poll.</param>
/// <param name="LoadedAt">When this instance loaded it.</param>
public sealed record ActiveCatalogue(
    string Version, string Source, DateTimeOffset? PublishedAt, IReadOnlyList<string> EntryIds, string LoadedVersion, DateTimeOffset? LoadedAt);

public sealed record CataloguePage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);
